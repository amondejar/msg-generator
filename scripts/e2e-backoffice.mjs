// End to end of the backoffice in a real browser, against the system the e2e test runs (e2e-test.sh / e2e-test.ps1):
// sign in through the gateway (BFF) with Keycloak, create, validate and edit a product, its history, two users saving
// the same product (412), an order through its lifecycle (only the possible operations) and a delete.
// It uses playwright-core with the Edge or Chrome already installed (no browser download); the e2e installs it.
//   GATEWAY=http://localhost:5000 node e2e-backoffice.mjs
// Optional: BO_USER / BO_PASSWORD (demo / demo), BROWSER (a browser executable), OUT (folder for screenshots),
// HEADED=1 (see it), ASCII=1 (PASS/FAIL instead of ✔/✘). Exit code: 0 passed, 1 a step failed, 3 no browser.
import { chromium } from "playwright-core";
import { mkdirSync } from "node:fs";
import { join } from "node:path";
import { tmpdir } from "node:os";

const gateway = (process.env.GATEWAY ?? "").replace(/\/$/, "");
const user = process.env.BO_USER ?? "demo";
const password = process.env.BO_PASSWORD ?? "demo";
const out = process.env.OUT ?? join(tmpdir(), "stratum-e2e-backoffice");
mkdirSync(out, { recursive: true });
if (!gateway) {
  console.error("GATEWAY is missing (the gateway's address, e.g. http://localhost:5000)");
  process.exit(2);
}

async function launch() {
  const options = { headless: process.env.HEADED !== "1" };
  const attempts = process.env.BROWSER
    ? [{ ...options, executablePath: process.env.BROWSER }]
    : [{ ...options, channel: "msedge" }, { ...options, channel: "chrome" }, { ...options, channel: "chromium" }, options];
  const errors = [];
  for (const attempt of attempts) {
    try {
      return await chromium.launch(attempt);
    } catch (e) {
      errors.push(`${attempt.channel ?? attempt.executablePath ?? "chromium"}: ${String(e.message).split("\n")[0]}`);
    }
  }
  console.log(`  ${ascii ? "-" : "–"} backoffice in the browser: no browser found (Edge, Chrome or Chromium; or BROWSER=<executable>)\n    ${errors.join("\n    ")}`);
  process.exit(3);
}

const browser = await launch();
// Spanish: the backoffice speaks the browser's language, and the checks read its texts.
const context = await browser.newContext({ locale: "es-ES", viewport: { width: 1280, height: 900 } });
const page = await context.newPage();
page.setDefaultTimeout(20000);
const pageErrors = [];
page.on("pageerror", (e) => pageErrors.push(String(e)));

const ascii = process.env.ASCII === "1";
const ok = ascii ? "PASS" : "✔";
const ko = ascii ? "FAIL" : "✘";
let failed = false;
async function step(name, run) {
  if (failed) return;
  try {
    await run();
    if (pageErrors.length > 0) throw new Error(`error in the page: ${pageErrors.join(" | ")}`);
    console.log(`  ${ok} backoffice: ${name}`);
  } catch (e) {
    failed = true;
    const shot = join(out, `${name.replace(/[^a-z0-9]+/gi, "-").toLowerCase()}.png`);
    await page.screenshot({ path: shot, fullPage: true }).catch(() => {});
    console.log(`  ${ko} backoffice: ${name}: ${String(e.message ?? e).split("\n")[0]}\n    ${page.url()}\n    screenshot: ${shot}`);
  }
}

function expect(condition, message) {
  if (!condition) throw new Error(message);
}

const bo = (path) => `${gateway}/backoffice/${path}`;
const idFromUrl = () => page.url().match(/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})(?:$|[?#])/)?.[1];
// A field by its label ("Name", or "Name *" when it's required).
const field = (label) => page.getByLabel(new RegExp(`^${label.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}\\s*\\*?$`));
const button = (name) => page.getByRole("button", { name, exact: true });

async function signedIn() {
  // The shell (menu) once there's a session; the sign-in page or Keycloak's otherwise.
  const shell = page.locator("nav a").first();
  const signIn = page.getByRole("link", { name: "Iniciar sesión" });
  await shell.or(signIn).waitFor();
  if (await shell.isVisible()) return;
  await signIn.click();
  const keycloak = page.locator("#username");
  await keycloak.or(shell).waitFor({ timeout: 60000 });
  if (await keycloak.isVisible()) {
    await keycloak.fill(user);
    await page.locator("#password").fill(password);
    await page.locator("#kc-login").click();
  }

  await shell.waitFor({ timeout: 60000 });
}

let product = "";
let order = "";

await step("sign in through the gateway (Keycloak) and back to the backoffice", async () => {
  await page.goto(bo(""));
  await signedIn();
  expect(page.url().startsWith(`${gateway}/backoffice/`), `ended at ${page.url()}`);
  // Without the final slash: once it was a redirect loop (ERR_TOO_MANY_REDIRECTS).
  const response = await page.goto(`${gateway}/backoffice`);
  expect(response?.ok(), `/backoffice answered ${response?.status()}`);
  await page.locator("nav a").first().waitFor();
});

await step("create a product (numbers as numbers: 400 before 0.70.5)", async () => {
  await page.goto(bo("catalog/products"));
  await page.getByRole("link", { name: "+ Nuevo" }).first().click();
  await field("Name").fill("Escritorio");
  await field("Price").fill("120.5");
  await button("Crear").click();
  await page.waitForURL(/\/catalog\/products\/[0-9a-f-]{36}$/);
  product = idFromUrl();
  await page.getByRole("heading", { name: "Escritorio" }).waitFor();
  await page.getByText("120,5").first().waitFor();
});

await step("its rules in the form (Name: 2 characters at least) and an edit", async () => {
  await page.getByRole("link", { name: "Editar" }).click();
  await field("Name").fill("x");
  await button("Guardar").click();
  await page.locator(".bo-form .bo-error, .bo-form [role=alert], .bo-banner").first().waitFor();
  expect(page.url().endsWith("/edit"), "it left the form with an invalid name");
  await field("Name").fill("Escritorio XL");
  await field("Price").fill("130");
  await button("Guardar").click();
  await page.waitForURL(/\/catalog\/products\/[0-9a-f-]{36}$/);
  await page.getByRole("heading", { name: "Escritorio XL" }).waitFor();
});

await step("its history (who, when, each field before and after)", async () => {
  await page.getByRole("tab", { name: "Historial" }).click();
  const history = page.locator(".bo-history");
  await history.waitFor();
  await history.getByText("Alta").first().waitFor();
  await history.getByText("Escritorio → Escritorio XL").waitFor();
});

await step("two users save the same product: 412, nothing saved, reload", async () => {
  await page.getByRole("link", { name: "Editar" }).click();
  await field("Name").fill("Mi escritorio");
  // Meanwhile another user saves it (straight to the API: its version moves on).
  const api = `${gateway}/api/v1/products/${product}`;
  const current = await (await fetch(api)).json();
  const saved = await fetch(api, {
    method: "PUT",
    headers: { "Content-Type": "application/json", "If-Match": `"${current.rowVersion}"` },
    body: JSON.stringify({ name: "Escritorio de otro", price: 140 }),
  });
  expect(saved.status === 204, `the other user's save answered ${saved.status}`);
  await button("Guardar").click();
  await page.getByText("Otro usuario lo ha cambiado").first().waitFor();
  await button("Recargar (pierdes lo no guardado)").click();
  await page.waitForFunction(() => (document.querySelector("input[id]")?.value ?? "") !== "");
  expect(await field("Name").inputValue() === "Escritorio de otro", `after reloading: ${await field("Name").inputValue()}`);
});

await step("an order through its lifecycle: only the possible operations", async () => {
  await page.goto(bo("orders/orders"));
  await page.getByRole("link", { name: "+ Nuevo" }).first().click();
  await field("Product id").fill(product);
  await field("Quantity").fill("2");
  const state = field("Status");
  expect(await state.isDisabled(), "the state can be edited in the form");
  expect(await state.inputValue() === "Draft", `a new order starts in ${await state.inputValue()}`);
  await button("Crear").click();
  await page.waitForURL(/\/orders\/orders\/[0-9a-f-]{36}$/);
  order = idFromUrl();
  expect(await button("Confirm").isEnabled(), "Confirm is off in Draft");
  await button("Confirm").click();
  await page.locator(".bo-dialog-buttons .bo-primary").click();
  await page.locator(".bo-props").getByText("Confirmed").first().waitFor();
  await page.waitForFunction(() => [...document.querySelectorAll(".bo-actions button")].some((b) => b.textContent === "Confirm" && b.disabled));
  expect(await button("Confirm").getAttribute("title") === "Solo desde Draft", `its hint: ${await button("Confirm").getAttribute("title")}`);
  expect(await button("Cancel").isEnabled(), "Cancel is off in Confirmed");
});

await step("delete the product", async () => {
  await page.goto(bo(`catalog/products/${product}`));
  await button("Borrar").click();
  await page.locator(".bo-dialog-buttons .bo-danger").click();
  await page.waitForURL(/\/catalog\/products$/);
  const gone = await fetch(`${gateway}/api/v1/products/${product}`);
  expect(gone.status === 404, `the product is still there (${gone.status})`);
});

await browser.close();
process.exit(failed ? 1 : 0);
