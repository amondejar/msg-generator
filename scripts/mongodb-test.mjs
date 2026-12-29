// A service with MongoDB, for real: generates two (clean-ddd and vertical slice), builds them, runs their tests, starts the
// MongoDB of their compose.yaml and calls the API: what is saved, how it's listed, versions, unique values and the outbox.
// It goes on after a failure: at the end there is a list of SI / NO, and it exits with 1 when there is any NO.
// It needs nuget.org, Docker (Linux containers) and Node.js 22+. Nothing of it stays: folder, container and volume are removed.
//   node scripts/mongodb-test.mjs                                          builds and packs Stratum first
//   node scripts/mongodb-test.mjs --stratum <stratum.dll> --packages <folder>     (what the smoke tests pass)
import { spawn, spawnSync } from "node:child_process";
import { generateKeyPairSync, sign } from "node:crypto";
import { createServer } from "node:http";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync, openSync, closeSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
const option = (name) => { const at = process.argv.indexOf(name); return at > 0 ? process.argv[at + 1] : undefined; };
let stratum = option("--stratum");
let packages = option("--packages");
const work = mkdtempSync(join(tmpdir(), "stratum-mongodb-"));
const system = join(work, "shop");
const project = "stratum-mongodb-test";
const mongoPort = 27118;
const running = [];
const results = [];

const run = (command, args, cwd = work) => {
  const done = spawnSync(command, args, { cwd, encoding: "utf8", maxBuffer: 1 << 28 });
  return { ok: done.status === 0, out: `${done.stdout ?? ""}${done.stderr ?? ""}${done.error ?? ""}` };
};
const errors = (text) => {
  const lines = text.split(/\r?\n/);
  const wrong = [...new Set(lines.filter((l) => / error |: error|Exception|Error Message|\bAssert\b/.test(l)).map((l) => l.trim().slice(0, 400)))];
  return (wrong.length ? wrong.slice(0, 12) : lines.filter(Boolean).slice(-15)).join("\n");
};
// Why each test failed, from the report (what the console says depends on its language and verbosity).
const whyTests = (folder) => {
  const report = existsSync(folder) ? readdirSync(folder).find((f) => f.endsWith(".trx")) : undefined;
  if (!report) return "";
  const text = readFileSync(join(folder, report), "utf8").replace(/&#x[dD];|&#xA;/g, "\n").replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/&quot;/g, '"').replace(/&amp;/g, "&");
  const failed = text.split("<UnitTestResult ").slice(1).filter((t) => /outcome="Failed"/.test(t));
  const causes = [...new Set(text.split(/\r?\n/).filter((l) => /Exception: |SQLite Error/.test(l)).map((l) => l.trim().slice(0, 400)))].slice(0, 8);
  return [`${failed.length} tests fallan:`, ...failed.slice(0, 8).map((t) => `${/testName="([^"]*)"/.exec(t)?.[1]}: ${(/<Message>([\s\S]*?)<\/Message>/.exec(t)?.[1] ?? "").replace(/\s+/g, " ").slice(0, 300)}`),
    ...(causes.length ? ["Causas:", ...causes] : [])].join("\n");
};
const must = (command, args, cwd) => {
  const done = run(command, args, cwd);
  if (!done.ok) throw new Error(`${command} ${args.join(" ")}\n${errors(done.out)}`);
  return done.out;
};
const check = async (name, test) => {
  try { await test(); results.push([name]); console.log(`SI  ${name}`); }
  catch (error) { results.push([name, error.message]); console.log(`NO  ${name}\n      ${error.message.replace(/\n/g, "\n      ")}`); }
};
const equal = (expected, got, what) => { if (JSON.stringify(expected) !== JSON.stringify(got)) throw new Error(`${what}: esperaba ${JSON.stringify(expected)} y hay ${JSON.stringify(got)}`); };

async function call(base, method, path, body, headers = {}) {
  const response = await fetch(base + path, { method, headers: { ...(body ? { "Content-Type": "application/json" } : {}), ...headers }, body: body ? JSON.stringify(body) : undefined, signal: AbortSignal.timeout(60000) });
  const text = await response.text();
  let json = null;
  try { json = JSON.parse(text); } catch { /* no body, or not JSON */ }
  return { status: response.status, json, text: text.slice(0, 500) };
}
const expect = (answer, status, what) => { if (![status].flat().includes(answer.status)) throw new Error(`${what}: esperaba ${[status].flat().join(" o ")} y da ${answer.status} ${answer.text}`); return answer.json; };

function start(service, database, port, settings = {}) {
  const folder = join(system, service, "src", `${service[0].toUpperCase()}${service.slice(1)}.Api`);
  const log = join(work, `${service}-${running.length}.log`);
  const file = openSync(log, "w");
  const app = spawn("dotnet", [join(folder, "bin", "Release", "net10.0", `${service[0].toUpperCase()}${service.slice(1)}.Api.dll`)], {
    cwd: folder, stdio: ["ignore", file, file],
    env: { ...process.env, ASPNETCORE_ENVIRONMENT: "Development", ASPNETCORE_URLS: `http://127.0.0.1:${port}`, ConnectionStrings__Database: `mongodb://localhost:${mongoPort}/${database}?directConnection=true`, ...settings },
  });
  closeSync(file);
  const started = { app, log, base: `http://127.0.0.1:${port}`, ended: false };
  app.on("exit", () => { started.ended = true; });
  running.push(started);
  return started;
}
async function ready(service) {
  for (let i = 0; i < 180 && !service.ended; i++) {
    try { if ((await fetch(`${service.base}/health/live`, { signal: AbortSignal.timeout(2000) })).ok) return; } catch { /* not yet */ }
    await new Promise((r) => setTimeout(r, 500));
  }
  throw new Error(`el servicio no arranca:\n${errors(readFileSync(service.log, "utf8"))}`);
}
async function stop(service) {
  if (service.ended) return;
  service.app.kill();
  for (let i = 0; i < 50 && !service.ended; i++) await new Promise((r) => setTimeout(r, 200));
  if (!service.ended) service.app.kill("SIGKILL");
}
// An identity provider for the test: its public key, and tokens for whoever is asked, signed with the other half.
function provider(port, audience) {
  const { publicKey, privateKey } = generateKeyPairSync("rsa", { modulusLength: 2048 });
  const issuer = `http://127.0.0.1:${port}/realms/test`;
  const encode = (value) => Buffer.from(JSON.stringify(value)).toString("base64url");
  const server = createServer((request, response) => {
    response.setHeader("Content-Type", "application/json");
    response.end(JSON.stringify(request.url.endsWith("/openid-configuration") ? { issuer, jwks_uri: `${issuer}/certs`, id_token_signing_alg_values_supported: ["RS256"] }
      : { keys: [{ ...publicKey.export({ format: "jwk" }), kid: "test", use: "sig", alg: "RS256" }] }));
  });
  server.listen(port, "127.0.0.1");
  server.unref();
  return {
    settings: { Auth__Authority: issuer, Auth__Audience: audience, Auth__RequireHttpsMetadata: "false" },
    as: (email, ...roles) => {
      const now = Math.floor(Date.now() / 1000);
      const token = `${encode({ alg: "RS256", kid: "test", typ: "JWT" })}.${encode({ iss: issuer, aud: audience, sub: email, email, email_verified: true, realm_access: { roles }, iat: now, nbf: now - 5, exp: now + 600 })}`;
      return { Authorization: `Bearer ${token}.${sign("sha256", Buffer.from(token), privateKey).toString("base64url")}` };
    },
  };
}
const compose = (...args) => run("docker", ["compose", "-p", project, "-f", join(system, "orders", "compose.yaml"), ...args]);
const mongo = (database, script) => {
  const done = compose("exec", "-T", "db", "mongosh", "--quiet", database, "--eval", script);
  if (!done.ok) throw new Error(`mongosh: ${done.out.slice(0, 400)}`);
  return done.out.trim();
};

console.log("> MongoDB (a service with it, running for real)");
if (!run("docker", ["info"]).ok || run("docker", ["info", "--format", "{{.OSType}}"]).out.trim() !== "linux") {
  console.log("  - Docker with Linux containers isn't running: skipped (start it and run: node scripts/mongodb-test.mjs)");
  rmSync(work, { recursive: true, force: true });
  process.exit(0);
}

let failed = false;
try {
  if (!stratum || !packages) {
    console.log("  building and packing Stratum...");
    packages = join(work, "packages");
    must("dotnet", ["build", join(root, "Stratum.slnx"), "-c", "Release", "-v", "q", "-nologo"], root);
    must("dotnet", ["pack", join(root, "Stratum.slnx"), "-c", "Release", "--no-build", "-o", packages, "-v", "q", "-nologo"], root);
    stratum = join(root, "src", "Stratum.Cli", "bin", "Release", "net10.0", "stratum.dll");
    // The global cache keeps packages by id and version: this version out, so these are the ones used (other services may use the others).
    const version = must("dotnet", [stratum, "--version"]).trim();
    const cache = must("dotnet", ["nuget", "locals", "global-packages", "--list"]).split("global-packages:")[1].trim();
    for (const name of existsSync(cache) ? readdirSync(cache) : []) if (name.toLowerCase().startsWith("stratumkit.")) rmSync(join(cache, name, version), { recursive: true, force: true });
  }

  mkdirSync(system);
  const s = (...args) => must("dotnet", [stratum, ...args], system);
  s("new", "Orders", "-o", "orders", "--architecture", "clean-ddd", "--package-source", packages);
  s("enum", "add", "OrderStatus", "--values", "Placed, Confirmed, Cancelled", "--path", "orders");
  s("valueobject", "add", "Money", "--props", "Currency:string, Amount:decimal", "--path", "orders");
  s("valueobject", "add", "Email", "--props", "Value:string", "--path", "orders");
  s("type", "add", "OrderLine", "--props", "Sku:string, Quantity:int, UnitPrice:Money", "--path", "orders");
  s("add", "entity", "Customer", "--props", "Name:string, Email:Email, Code:string?", "--db", "mongodb", "--path", "orders");
  s("rule", "set", "Customer.Code", "--unique", "--path", "orders");
  s("add", "entity", "Order", "--props", "Number:string, Total:Money, Discount:Money?, Extras:Money[], Status:OrderStatus, Lines:OrderLine[], Tags:string[], Due:date, CustomerId:Customer", "--path", "orders");
  s("entity", "operation", "add", "Order", "Confirm", "--path", "orders");
  s("entity", "operation", "add", "Order", "Cancel", "--params", "Reason:string", "--path", "orders");
  s("entity", "lifecycle", "Order", "--state", "Status", "--transition", "Confirm: Placed -> Confirmed", "--transition", "Cancel: Placed -> Cancelled", "--path", "orders");
  s("entity", "audit", "Order", "--path", "orders");
  s("messaging", "on", "--broker", "kafka", "--path", "orders");
  s("entity", "operation", "publish", "Order", "Confirm", "--path", "orders");
  s("process", "set", "OrderPayment", "--entity", "Order", "--step", "Payment: 1h -> Cancel(Reason=Late)", "--on", "Payment: Confirm -> completed", "--path", "orders");
  s("events", "on", "Customer", "--path", "orders");
  s("new", "Shipping", "-o", "shipping", "--package-source", packages);
  s("add", "entity", "Shipment", "--props", "OrderId:guid, Label:string?", "--db", "mongodb", "--path", "shipping");
  s("messaging", "on", "--broker", "kafka", "--path", "shipping");
  s("subscribe", "orders", "Order.Confirmed", "--path", "shipping");
  s("replica", "add", "orders", "Customer", "--fields", "Name", "--path", "shipping");
  s("new", "Reviews", "-o", "reviews", "--architecture", "clean-ddd", "--auth", "--package-source", packages);
  s("add", "entity", "Person", "--props", "Name:string, Mail:string", "--db", "mongodb", "--path", "reviews");
  s("add", "entity", "Note", "--props", "Text:string, Mail:string", "--path", "reviews");
  s("add", "entity", "Review", "--props", "Text:string, PersonId:Person", "--path", "reviews");
  s("access", "set", "Note", "all", "--roles", "staff", "--own", "customer", "--owner", "Mail", "--path", "reviews");
  s("access", "set", "Review", "all", "--roles", "staff", "--own", "customer", "--owner", "PersonId.Mail", "--path", "reviews");
  s("aspire", "--name", "Shop");

  for (const [what, folder] of [["Orders (Clean + DDD)", "orders"], ["Shipping (vertical, con réplica)", "shipping"], ["Reviews (con permisos)", "reviews"], ["El AppHost de Aspire", "Shop.AppHost"]]) {
    await check(`${what}: compila`, () => { must("dotnet", ["build", join(system, folder), "-c", "Release", "-v", "q", "-nologo"]); });
  }
  for (const folder of ["orders", "shipping", "reviews"]) {
    await check(`Los tests de ${folder} pasan`, () => {
      const reports = join(work, `tests-${folder}`);
      const done = run("dotnet", ["test", join(system, folder), "-c", "Release", "--no-build", "-v", "q", "-nologo", "--logger", "trx", "--results-directory", reports]);
      if (!done.ok) throw new Error(whyTests(reports) || errors(done.out));
    });
  }

  const composeFile = join(system, "orders", "compose.yaml");
  writeFileSync(composeFile, readFileSync(composeFile, "utf8").replace("127.0.0.1:27017:27017", `127.0.0.1:${mongoPort}:27017`));
  compose("down", "-v");
  await check("El MongoDB del compose.yaml arranca", () => { const up = compose("up", "-d"); if (!up.ok) throw new Error(up.out.slice(-800)); });

  let orders = start("orders", "orders-db", 5461);
  await check("Orders arranca y crea sus colecciones", () => ready(orders));
  const api = (method, path, body, headers) => call(orders.base, method, `/api/v1${path}`, body, headers);

  let customer;
  await check("Varios clientes sin código, y el código no se repite", async () => {
    customer = expect(await api("POST", "/customers", { name: "Ana", email: "ana@example.com", code: null }), 201, "cliente").id;
    expect(await api("POST", "/customers", { name: "Luis", email: "luis@example.com", code: null }), 201, "otro sin código");
    expect(await api("POST", "/customers", { name: "Eva", email: "eva@example.com", code: "C-1" }), 201, "con código");
    expect(await api("POST", "/customers", { name: "Leo", email: "leo@example.com", code: "C-1" }), 422, "código repetido");
  });
  await check("Diez a la vez con el mismo código: solo entra uno, y ninguno da un 500", async () => {
    const answers = await Promise.all(Array.from({ length: 10 }, (_, i) => api("POST", "/customers", { name: `R${i}`, email: `r${i}@example.com`, code: "RACE" })));
    const status = answers.map((a) => a.status).sort();
    equal(1, status.filter((x) => x === 201).length, `creados (${status})`);
    const odd = answers.find((a) => ![201, 409, 422].includes(a.status));
    if (odd) throw new Error(`${status}: ${odd.text}`);
  });

  const order = (number, amount = 25.5) => ({
    number, total: { currency: "EUR", amount }, discount: null, extras: [{ currency: "EUR", amount: 1.25 }, { currency: "USD", amount: 2 }], status: "Placed",
    lines: [{ sku: "A", quantity: 2, unitPrice: { currency: "EUR", amount: 12.75 } }], tags: ["uno", "dos"], due: "2027-01-31", customerId: customer,
  });
  let id;
  await check("Un pedido con value objects, listas y fecha se lee como se guardó", async () => {
    id = expect(await api("POST", "/orders", order("O-1")), 201, "crear").id;
    const read = expect(await api("GET", `/orders/${id}`), 200, "leer");
    for (const [field, value] of Object.entries(order("O-1"))) equal(value, read[field], field);
  });
  await check("Listar: ordenar por texto, fecha y enumerado; buscar; y filtrar por cliente", async () => {
    expect(await api("POST", "/orders", order("O-2")), 201, "otro");
    expect(await api("POST", "/orders", order("Z-3")), 201, "otro más");
    const list = async (query) => expect(await api("GET", `/orders?${query}`), 200, query);
    equal(["Z-3", "O-2", "O-1"], (await list("sort=-number")).items.map((o) => o.number), "-number");
    equal(["Z-3", "O-2", "O-1"], (await list("sort=-createdAt")).items.map((o) => o.number), "-createdAt");
    equal(3, (await list("sort=status")).items.length, "status");
    equal(3, (await list("sort=due")).items.length, "due");
    equal(["O-1", "O-2"], (await list("search=o-&sort=number")).items.map((o) => o.number), "buscar");
    equal(3, (await list(`customerId=${customer}`)).total, "del cliente");
    equal(0, (await list("customerId=00000000-0000-0000-0000-000000000001")).total, "de otro cliente");
    equal(["O-2"], (await list("sort=number&page=2&pageSize=1")).items.map((o) => o.number), "página 2");
  });
  await check("Cambiarlo con su versión (If-Match), y rechazar una antigua (412)", async () => {
    const before = expect(await api("GET", `/orders/${id}`), 200, "leer").rowVersion;
    expect(await api("PUT", `/orders/${id}`, { ...order("O-1b", 30), discount: { currency: "EUR", amount: 3 }, extras: [] }, { "If-Match": `"${before}"` }), 204, "con la última");
    expect(await api("PUT", `/orders/${id}`, order("perdido"), { "If-Match": `"${before}"` }), 412, "con la antigua");
    const read = expect(await api("GET", `/orders/${id}`), 200, "leer otra vez");
    equal(["O-1b", 30, 3, 0], [read.number, read.total.amount, read.discount?.amount, read.extras.length], "guardado");
  });
  await check("Ocho cambios a la vez con la misma versión: solo entra uno, y ninguno da un 500", async () => {
    const version = expect(await api("GET", `/orders/${id}`), 200, "leer").rowVersion;
    const answers = await Promise.all(Array.from({ length: 8 }, (_, i) => api("PUT", `/orders/${id}`, order(`P-${i}`), { "If-Match": `"${version}"` })));
    const status = answers.map((a) => a.status).sort();
    equal(1, status.filter((x) => x === 204).length, `guardados (${status})`);
    const odd = answers.find((a) => ![204, 409, 412].includes(a.status));
    if (odd) throw new Error(`${status}: ${odd.text}`);
  });
  await check("La operación Confirm cambia el estado y deja su evento en el outbox; repetirla da 422", async () => {
    expect(await api("POST", `/orders/${id}/confirm`), 204, "confirmar");
    equal("Confirmed", expect(await api("GET", `/orders/${id}`), 200, "leer").status, "estado");
    expect(await api("POST", `/orders/${id}/confirm`), 422, "otra vez");
    equal("1", mongo("orders-db", `db.msg_outbox.countDocuments({ Topic: "orders.order-confirmed" })`), "eventos en msg_outbox");
    const flow = expect(await call(orders.base, "GET", "/_stratum/processes"), 200, "procesos").instances.find((p) => p.entityId === id);
    equal(["completed", null], [flow?.status, flow?.dueAt], "su proceso");
  });
  await check("No se borra un cliente con pedidos, y un pedido sí", async () => {
    expect(await api("DELETE", `/customers/${customer}`), [400, 409, 422], "cliente en uso");
    expect(await api("DELETE", `/orders/${id}`), 204, "pedido");
    expect(await api("GET", `/orders/${id}`), 404, "ya no está");
  });
  await check("En la base de datos: documentos con sus objetos dentro, e índices únicos", () => {
    equal('{"Currency":"EUR","Amount":"25.5"}', mongo("orders-db", `const o = db.orders.findOne({ Number: "O-2" }); print(JSON.stringify({ Currency: o.Total.Currency, Amount: o.Total.Amount.toString() }))`), "Total");
    equal("12.75", mongo("orders-db", `print(db.orders.findOne({ Number: "O-2" }).Lines[0].UnitPrice.Amount.toString())`), "Lines[0].UnitPrice");
    equal("true", mongo("orders-db", `print(db.customers.getIndexes().some(i => i.unique && i.partialFilterExpression))`), "índice de Code");
    equal("true", mongo("orders-db", `print(["orders", "customers", "msg_outbox", "msg_inbox", "msg_received", "msg_processes", "audit_entries"].every(c => db.getCollectionNames().includes(c)))`), `colecciones (${mongo("orders-db", "print(db.getCollectionNames().join(', '))")})`);
  });
  await check("Arranca otra vez con los datos que ya había", async () => {
    await stop(orders);
    orders = start("orders", "orders-db", 5462, { Processes__OrderPayment__Payment: "3s", Messaging__ProcessPollInterval: "00:00:01" });
    await ready(orders);
    equal(2, expect(await api("GET", "/orders"), 200, "listar").total, "pedidos");
  });
  await check("Un proceso con tiempo límite: sin confirmar en 3 segundos, el pedido se cancela solo", async () => {
    const late = expect(await api("POST", "/orders", order("L-1")), 201, "crear").id;
    let status = "Placed";
    for (let i = 0; i < 60 && status === "Placed"; i++) {
      await new Promise((r) => setTimeout(r, 500));
      status = expect(await api("GET", `/orders/${late}`), 200, "leer").status;
    }
    const flow = expect(await call(orders.base, "GET", "/_stratum/processes"), 200, "procesos").instances.find((p) => p.entityId === late);
    equal(["Cancelled", "cancelled", null], [status, flow?.status, flow?.lastError], "pedido y proceso");
  });
  await check("Shipping (vertical): crear, cambiar, leer y borrar", async () => {
    const shipping = start("shipping", "shipping-db", 5463);
    await ready(shipping);
    const ship = (method, path, body, headers) => call(shipping.base, method, `/api/v1/shipments${path}`, body, headers);
    const created = expect(await ship("POST", "", { orderId: "00000000-0000-0000-0000-000000000009", label: null }), 201, "crear");
    expect(await ship("PUT", `/${created.id}`, { orderId: created.orderId, label: "x" }, { "If-Match": `"${created.rowVersion}"` }), [200, 204], "cambiar");
    expect(await ship("PUT", `/${created.id}`, { orderId: created.orderId, label: "y" }, { "If-Match": `"${created.rowVersion}"` }), 412, "con la versión antigua");
    equal("x", expect(await ship("GET", `/${created.id}`), 200, "leer").label, "label");
    expect(await ship("DELETE", `/${created.id}`), 204, "borrar");
  });
  await check("Permisos: cada cliente ve y cambia solo lo suyo; un empleado, todo", async () => {
    const identity = provider(5465, "reviews");
    const reviews = start("reviews", "reviews-db", 5464, identity.settings);
    await ready(reviews);
    const [staff, ana, luis] = [identity.as("jefa@example.com", "staff"), identity.as("Ana@example.com", "customer"), identity.as("luis@example.com", "customer")];
    const as = (who, method, path, body) => call(reviews.base, method, `/api/v1${path}`, body, who);
    expect(await as({}, "GET", "/notes"), 401, "sin sesión");
    expect(await as(identity.as("x@example.com", "otro"), "GET", "/notes"), 403, "sin el rol");
    const mine = expect(await as(ana, "POST", "/notes", { text: "de Ana" }), 201, "Ana crea sin decir de quién");
    equal("ana@example.com", mine.mail, "de quién es");
    expect(await as(staff, "POST", "/notes", { text: "de Ana, en mayúsculas", mail: "ANA@example.com" }), 201, "una empleada, para Ana");
    expect(await as(luis, "POST", "/notes", { text: "de Luis" }), 201, "Luis");
    expect(await as(luis, "POST", "/notes", { text: "para Ana", mail: "ana@example.com" }), 403, "Luis, para Ana");
    const texts = async (who, path) => expect(await as(who, "GET", `${path}?sort=text`), 200, path).items.map((x) => x.text);
    equal(["de Ana", "de Ana, en mayúsculas"], await texts(ana, "/notes"), "las de Ana");
    equal(["de Luis"], await texts(luis, "/notes"), "las de Luis");
    equal(3, (await texts(staff, "/notes")).length, "las que ve una empleada");
    expect(await as(luis, "GET", `/notes/${mine.id}`), 404, "la de otro");
    expect(await as(luis, "DELETE", `/notes/${mine.id}`), 404, "borrar la de otro");
    const [person, other] = [expect(await as(staff, "POST", "/persons", { name: "Ana", mail: "Ana@Example.com" }), 201, "Ana").id, expect(await as(staff, "POST", "/persons", { name: "Luis", mail: "luis@example.com" }), 201, "Luis").id];
    expect(await as(ana, "POST", "/reviews", { text: "muy bien" }), 201, "su reseña, sin decir de quién");
    expect(await as(staff, "POST", "/reviews", { text: "regular", personId: other }), 201, "otra");
    equal(["muy bien"], await texts(ana, "/reviews"), "las reseñas de Ana");
    equal(person, expect(await as(ana, "GET", "/reviews"), 200, "leer").items[0].personId, "su persona");
    equal([], await texts(identity.as("nadie@example.com", "customer"), "/reviews"), "las de quien no tiene ninguna");
  });
} catch (error) {
  failed = true;
  console.log(`\nNo se pudo seguir: ${error.message}`);
} finally {
  for (const service of running) await stop(service);
  const broken = results.filter(([, problem]) => problem);
  failed ||= broken.length > 0;
  if (failed) {
    for (const { log } of running) {
      const problems = [...new Set(readFileSync(log, "utf8").split(/\r?\n/).filter((l) => /Exception/.test(l) && !/[Kk]afka|Confluent/.test(l)).map((l) => l.trim().slice(0, 300)))].slice(0, 12);
      if (problems.length) console.log(`\n--- errores en ${log.split(/[\\/]/).at(-1)}\n${problems.join("\n")}`);
    }
  }
  if (existsSync(join(system, "orders", "compose.yaml"))) compose("down", "-v");
  try { rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 500 }); } catch { /* a file still open on Windows */ }
  console.log(`\n${results.length - broken.length} de ${results.length}${failed ? ". Pégale esta lista a Claude, tal cual." : ": MongoDB funciona."}`);
}
process.exit(failed ? 1 : 0);
