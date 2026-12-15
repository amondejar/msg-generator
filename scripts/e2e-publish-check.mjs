// Checks what "aspire publish" wrote for the e2e system on its server ("stratum deploy add docker --public-url"),
// without Docker: only Caddy is public (80 and 443), every other port only on the server (127.0.0.1), Keycloak at
// /auth of the public address with the server's realm, the gateway behind Caddy with its tokens from there, and the
// backoffice's build in the gateway.
//
//   node scripts/e2e-publish-check.mjs <output folder> <public url> <AppHost folder> <gateway folder> <realm> [monitoring]
//
// Prints each check; exit code 1 if one fails.
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";

const [output, publicUrl, appHost, gateway, realmName, monitoring] = process.argv.slice(2);
let failed = 0;
const check = (ok, what) => {
  console.log(`${ok ? "ok" : "FAIL"}: ${what}`);
  if (!ok) failed++;
};

// docker-compose.yaml, line by line: each service's ports and environment (no YAML library needed for what Aspire writes).
const compose = readFileSync(join(output, "docker-compose.yaml"), "utf8").replace(/\r\n/g, "\n");
const services = {};
let section = "";
let service = null;
let block = null;
for (const line of compose.split("\n")) {
  const indent = line.length - line.trimStart().length;
  const text = line.trim();
  if (!text || text.startsWith("#")) continue;
  if (indent === 0) {
    section = text.replace(/:$/, "");
    service = null;
    continue;
  }
  if (section !== "services") continue;
  if (indent === 2 && text.endsWith(":")) {
    service = services[text.slice(0, -1)] = { ports: [], environment: {}, volumes: [], text: "" };
    block = null;
    continue;
  }
  if (!service) continue;
  service.text += text + "\n";
  if (indent === 4) {
    block = text.replace(/:.*$/, "");
    continue;
  }
  const unquote = (value) => value.trim().replace(/^"(.*)"$/, "$1").replace(/^'(.*)'$/, "$1");
  if (block === "ports" && text.startsWith("- ")) service.ports.push(unquote(text.slice(2)));
  if (block === "volumes" && text.startsWith("- ")) service.volumes.push(unquote(text.slice(2)));
  if (block === "volumes" && /^(source|target):/.test(text)) service.volumes.push(unquote(text.replace(/^\w+:/, "")));
  if (block === "environment" && /^[A-Za-z_][\w]*:/.test(text)) {
    const at = text.indexOf(":");
    service.environment[text.slice(0, at)] = unquote(text.slice(at + 1));
  }
}

const names = Object.keys(services);
console.log(`services: ${names.join(", ")}`);
const caddy = services.caddy;
check(caddy && caddy.ports.includes("80:80") && caddy.ports.includes("443:443"), "Caddy is public on 80 and 443");
check(caddy && caddy.volumes.some((v) => v.includes("Caddyfile")) && caddy.environment.STRATUM_PUBLIC_HOST === new URL(publicUrl).host,
  "Caddy has the Caddyfile and the public host");
const open = names.filter((n) => n !== "caddy").flatMap((n) => services[n].ports.filter((p) => !p.startsWith("127.0.0.1:")).map((p) => `${n} ${p}`));
check(open.length === 0, `every other port only on the server (127.0.0.1)${open.length ? ": " + open.join(", ") : ""}`);
check(Object.values(services).some((s) => s.ports.includes("127.0.0.1:18888:18888")), "the dashboard on the server only (ssh -L 18888:localhost:18888)");
check(names.every((n) => /restart: "?(unless-stopped|always)/.test(services[n].text)), "every container comes back after a restart");

const keycloak = services.keycloak;
check(keycloak && keycloak.environment.KC_HOSTNAME === `${publicUrl}/auth` && keycloak.environment.KC_HTTP_RELATIVE_PATH === "/auth"
  && keycloak.environment.KC_PROXY_HEADERS === "xforwarded", "Keycloak at /auth of the public address, behind Caddy");
// Its import folder is a bind mount of AppHost/.deploy/realm (Aspire puts its path in .env: KEYCLOAK_BINDMOUNT_0).
check(keycloak && /--import-realm/.test(keycloak.text) && keycloak.volumes.includes("/opt/keycloak/data/import")
  && existsSync(join(appHost, ".deploy", "realm", `${realmName}.json`)), "Keycloak imports the server's realm (.deploy/realm)");

const gatewayService = Object.entries(services).find(([, s]) => s.environment.Gateway__Oidc__Authority)?.[1];
check(gatewayService && gatewayService.environment.Gateway__Oidc__Authority === `${publicUrl}/auth/realms/${realmName}`
  && gatewayService.environment.ASPNETCORE_FORWARDEDHEADERS_ENABLED === "true", "the gateway signs in at the public Keycloak, behind Caddy");

const realm = JSON.parse(readFileSync(join(appHost, ".deploy", "realm", `${realmName}.json`), "utf8"));
const gatewayClient = realm.clients.find((c) => c.clientId === `${realmName}-gateway`);
const secrets = JSON.parse(readFileSync(join(appHost, ".deploy", "secrets.json"), "utf8"));
check(JSON.stringify(gatewayClient?.redirectUris) === JSON.stringify([`${publicUrl}/*`]) && gatewayClient?.secret === secrets["gateway-client"]
  && gatewayService?.environment.Gateway__Oidc__ClientSecret === secrets["gateway-client"], "the realm and the gateway share the server's secret and address");
check(realm.users.every((u) => (u.credentials ?? []).every((c) => c.value === secrets[`user-${u.username}`])), "the realm's users have the server's passwords");

check(existsSync(join(gateway, "wwwroot", "backoffice", "index.html")), "the backoffice's build is in the gateway (wwwroot/backoffice)");

// The monitoring ("stratum deploy monitoring on"): Grafana behind Caddy at /grafana, every service's telemetry to its collector.
if (monitoring === "monitoring") {
  const grafana = services.grafana;
  check(grafana && grafana.environment.GF_AUTH_ANONYMOUS_ENABLED === "false" && grafana.environment.GF_SERVER_ROOT_URL === `${publicUrl}/grafana/`
    && grafana.environment.GF_SECURITY_ADMIN_PASSWORD === secrets["grafana-admin"], "Grafana at /grafana of the public address, with the server's password and no anonymous access");
  check(grafana && grafana.volumes.includes("/data") && grafana.volumes.includes("/otel-lgtm/grafana/conf/provisioning/dashboards/stratum"),
    "Grafana keeps its data (volume) and has the system's dashboards");
  const senders = names.filter((n) => n !== "grafana" && services[n].environment.OTEL_EXPORTER_OTLP_ENDPOINT);
  check(senders.length > 0 && senders.every((n) => services[n].environment.OTEL_EXPORTER_OTLP_ENDPOINT === "http://grafana:4317"),
    `every service sends its telemetry to Grafana's collector (${senders.join(", ")})`);
  check(grafana?.environment.OTEL_EXPORTER_OTLP_ENDPOINT === "http://compose-dashboard:18890", "Grafana's collector passes it on to the Aspire dashboard");
  check(/^http:\/\/grafana:/.test(caddy?.environment.GRAFANA_URL ?? ""), "Caddy sends /grafana to Grafana");
}
process.exit(failed ? 1 : 0);
