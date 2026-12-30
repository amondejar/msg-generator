// The Studio, used with the mouse: a real browser clicks through it on a small system of its own, made here with the
// CLI. It covers what a check of the HTML can't see (buttons that never turn on, forms that lose what you type, a page
// that stops answering) and that nothing stays running once the Studio is closed.
// It uses playwright-core with the Edge or Chrome already installed; the smoke tests install it and run this.
//   STRATUM=<path to stratum.dll or stratum[.exe]> node studio-clicks.mjs
// Optional: PACKAGES (folder with the Stratum.* packages, for the service it builds), WORK (an empty folder), PORT, BROWSER (a browser executable), OUT (screenshots), HEADED=1 (see it),
// ASCII=1 (PASS/FAIL instead of ✔/✘), BLAZOR_JS (blazor.web.js, for SDKs built from source, that don't bring it).
// Exit code: 0 passed, 1 something failed, 3 no browser.
import { chromium } from "playwright-core";
import { spawn, spawnSync } from "node:child_process";
import { createServer } from "node:http";
import { fileURLToPath } from "node:url";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { tmpdir } from "node:os";

const ascii = process.env.ASCII === "1";
const [ok, ko] = ascii ? ["PASS", "FAIL"] : ["✔", "✘"];
const stratum = process.env.STRATUM ?? "";
if (!existsSync(stratum)) {
  console.error("STRATUM is missing (the path of stratum.dll)");
  process.exit(2);
}

const [command, before] = stratum.endsWith(".dll") ? ["dotnet", [stratum]] : [stratum, []];
const work = process.env.WORK ?? mkdtempSync(join(tmpdir(), "stratum-clicks-"));
const out = process.env.OUT ?? join(tmpdir(), "stratum-studio-clicks");
const port = Number(process.env.PORT ?? 5993);
const base = `http://127.0.0.1:${port}/`;
const system = join(work, "shop");
const home = join(work, "home");
const env = { ...process.env, STRATUM_HOME: home, STRATUM_STUDIO_LANGUAGE: "es", STRATUM_NO_UPDATE_CHECK: "1", STRATUM_BUILD_AFTER_APPLY: "no" };
mkdirSync(system, { recursive: true });
mkdirSync(home, { recursive: true });
rmSync(out, { recursive: true, force: true });
mkdirSync(out, { recursive: true });

// A Claude that isn't: the assistant's API, answering what the test needs (no key, no network).
const asked = [];
let answers = [];
const claude = createServer((request, response) => {
  let body = "";
  request.on("data", (d) => { body += d; });
  request.on("end", () => {
    asked.push(JSON.parse(body));
    const answer = answers.shift() ?? { text: "Nada más." };
    const block = answer.tool
      ? [{ type: "content_block_start", index: 0, content_block: { type: "tool_use", id: `toolu_${asked.length}`, name: answer.tool, input: {} } },
         { type: "content_block_delta", index: 0, delta: { type: "input_json_delta", partial_json: JSON.stringify(answer.input) } }]
      : [{ type: "content_block_start", index: 0, content_block: { type: "text", text: "" } },
         { type: "content_block_delta", index: 0, delta: { type: "text_delta", text: answer.text } }];
    const events = [
      { type: "message_start", message: { id: "m", type: "message", role: "assistant", model: "fake", content: [], stop_reason: null, usage: { input_tokens: 1, output_tokens: 1 } } },
      ...block, { type: "content_block_stop", index: 0 },
      { type: "message_delta", delta: { stop_reason: answer.tool ? "tool_use" : "end_turn", stop_sequence: null }, usage: { output_tokens: 1 } }, { type: "message_stop" }];
    response.writeHead(200, { "content-type": "text/event-stream" });
    response.end(events.map((e) => `event: ${e.type}\ndata: ${JSON.stringify(e)}\n\n`).join(""));
  });
});
await new Promise((resolve) => claude.listen(0, "127.0.0.1", resolve));
env.ANTHROPIC_BASE_URL = `http://127.0.0.1:${claude.address().port}`;
env.ANTHROPIC_API_KEY = "test-key";

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
/** Tries again for a while: on Windows a file can't be opened while something else (the Studio, the antivirus) has it. */
function insist(run) {
  for (const end = Date.now() + 15000; ; Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 50)) {
    try { return run(); } catch (e) { if (!["EBUSY", "EPERM", "EACCES", "EMFILE"].includes(e.code) || Date.now() > end) throw e; }
  }
}
const write = (path, text) => insist(() => writeFileSync(path, text));
/** A file the Studio writes: for an instant it is empty. Its line endings (Windows, or as git left them) don't matter. */
function read(path) {
  for (let i = 0; ; i++) {
    const text = insist(() => readFileSync(path, "utf8"));
    if (text.length > 0 || i >= 40) return text.replaceAll("\r\n", "\n");
    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 50);
  }
}
function check(condition, message) { if (!condition) throw new Error(message); }
async function until(condition, message, ms = 20000) {
  for (const end = Date.now() + ms; Date.now() < end; await sleep(100)) {
    if (await condition()) return;
  }
  throw new Error(message);
}

function cli(...args) {
  const run = spawnSync(command, [...before, ...args], { env, cwd: system, encoding: "utf8" });
  if (run.status !== 0) throw new Error(`stratum ${args.join(" ")}: ${run.stdout}${run.stderr}`);
  return run.stdout;
}

// ---- the browser and the Studio ----
async function launch() {
  const options = { headless: process.env.HEADED !== "1", args: process.getuid?.() === 0 ? ["--no-sandbox"] : [] };
  const attempts = process.env.BROWSER
    ? [{ ...options, executablePath: process.env.BROWSER }]
    : [{ ...options, channel: "chrome" }, { ...options, channel: "msedge" }, { ...options, channel: "chromium" }, options];
  for (const attempt of attempts) {
    try { return await chromium.launch(attempt); } catch { /* the next one */ }
  }
  console.log(`  ${ascii ? "-" : "–"} studio with clicks: no browser found (Chrome, Edge or Chromium; or BROWSER=<executable>)`);
  process.exit(3);
}

let studio = null;
let studioLog = "";
async function openStudio() {
  studioLog = "";
  studio = spawn(command, [...before, "studio", "--path", system, "--port", String(port), "--no-browser"], { env, cwd: system, stdio: ["ignore", "pipe", "pipe"] });
  studio.stdout.on("data", (d) => { studioLog += d; });
  studio.stderr.on("data", (d) => { studioLog += d; });
  await until(async () => {
    check(studio.exitCode === null, `the Studio ended: ${studioLog}`);
    try { return (await fetch(base)).ok; } catch { return false; }
  }, `the Studio doesn't answer: ${studioLog}`, 60000);
}

const closed = () => studio.exitCode !== null || studio.signalCode !== null;

const browser = await launch();
const context = await browser.newContext({ locale: "es-ES", viewport: { width: 1440, height: 1000 } });
if (process.env.BLAZOR_JS) {
  const body = readFileSync(process.env.BLAZOR_JS, "utf8");
  await context.route("**/_framework/blazor.web.js*", (route) => route.fulfill({ body, contentType: "text/javascript" }));
}
const page = await context.newPage();
page.setDefaultTimeout(30000);
let pageErrors = [];
page.on("pageerror", (e) => pageErrors.push(String(e)));
page.on("console", (m) => { if (m.type() === "error" && !/ERR_FAILED/.test(m.text())) pageErrors.push(`${m.text()} (${m.location().url})`); });

let failed = false;
let number = 0;
async function step(name, run) {
  if (failed) return;
  number++;
  try {
    pageErrors = [];
    await run();
    check(pageErrors.length === 0, `error in the page: ${pageErrors.join(" | ").slice(0, 600)}`);
    console.log(`  ${ok} clicks: ${name}`);
  } catch (e) {
    failed = true;
    const shot = join(out, `${String(number).padStart(2, "0")}.png`);
    await page.screenshot({ path: shot, fullPage: true }).catch(() => {});
    console.log(`  ${ko} clicks: ${name}\n    ${String(e.message).split("\n").slice(0, 12).join("\n    ")}\n    screenshot: ${shot}`);
  }
}

/** Opens a page and waits until it answers clicks (Blazor's circuit), not just until it is drawn. */
async function open(path) {
  await page.goto(base + path);
  await ready(page);
}
/** The Studio marks <html data-ready> once it answers: a fixed wait loses the click on a busy computer. */
async function ready(where) {
  await where.locator("html[data-ready]").waitFor({ state: "attached", timeout: 60000 });
  await sleep(200);
}

// ---- the design's forms ----
const drawer = page.locator(".design-drawer");
const steps = page.locator(".design-steps > li");
const button = (name, scope = page) => scope.getByRole("button", { name, exact: true });
async function add(kind) {
  await page.locator(".add-groups button", { hasText: `+ ${kind}` }).first().click();
  await drawer.waitFor();
}
const saveButton = drawer.locator("footer .btn-primary");
/** What the person can see: the button turns on only when the form is complete. */
async function save() {
  await until(() => saveButton.isEnabled(), "the form's button doesn't turn on with everything filled in", 5000);
  await saveButton.click();
  await drawer.waitFor({ state: "detached" });
}
async function field(index, name, type) {
  const row = drawer.locator(".field-row:not(.head)").nth(index);
  await row.locator("input[type=text]").fill(name);
  if (type) await row.locator("select").selectOption(type);
}
async function edit(n) {
  await button(`Editar el paso ${n}`).click();
  await drawer.waitFor();
}

let change = "";
let design = "";
let tasks = "";
let requirements = "";
let proposal = "";
const commands = () => read(design).split("\n").filter((l) => l.startsWith("stratum "));

try {
  cli("new", "Sales", "-o", join(system, "sales"), "--architecture", "clean-ddd", ...(process.env.PACKAGES ? ["--package-source", process.env.PACKAGES] : []));
  cli("enum", "add", "OrderStatus", "--values", "Pending, Paid", "--path", join(system, "sales"));
  cli("add", "entity", "Order", "--props", "Number:string, Total:decimal, Status:OrderStatus", "--path", join(system, "sales"));
  cli("change", "new", "Avisar al cliente", "--services", "Sales", "--path", system);
  const folder = readdirSync(join(system, "docs", "cambios")).find((f) => f.startsWith("CAM-"));
  change = folder.split("-").slice(0, 2).join("-");
  design = join(system, "docs", "cambios", folder, "diseno.md");
  tasks = join(system, "docs", "cambios", folder, "tareas.md");
  requirements = join(system, "docs", "cambios", folder, "requisitos.md");
  proposal = join(system, "docs", "cambios", folder, "propuesta.md");
  await openStudio();

  await step("every page opens, without errors and answering", async () => {
    for (const path of ["", "services", "events", "changes", "stories", "spec", "run", "templates", "traces", "designer", "processes", "access", "web", "system/databases", "system/files", "system/github", "system/deploy", "system/check", "system/scenarios", "system/adopt"]) {
      const response = await page.goto(base + path);
      check(response.ok(), `/${path} answers ${response.status()}`);
      if (await page.locator("script[src*='blazor.web']").count() > 0) await ready(page); else await sleep(700);   // the traces and the designer are pages of their own
      check(!(await page.locator("#blazor-error-ui").isVisible().catch(() => false)), `/${path} stopped with an error`);
    }
    await open("");
    await page.locator("#nav-search").fill("Sales");
    await page.getByRole("button", { name: "Abrir Sales" }).click();
    await until(async () => (await page.locator(".crumbs").innerText()).includes("Sales"), "the search doesn't open the service");
    for (const path of ["service", "entities", "service/messaging", "service/data", "service/code", "service/files", "service/spec", "service/build", "service/remove"]) {
      await page.evaluate((to) => Blazor.navigateTo(`/${to}`), path);
      await page.locator(".main h1, .main h2").first().waitFor();
      await sleep(400);
    }
  });

  await step("what to do now, and the requirements with a form: requisitos.md is always well formed", async () => {
    const now = page.locator(".next-step");
    await open(`changes?id=${change}&tab=design`);
    check((await now.innerText()).includes("Completa la propuesta"), `the next step isn't the proposal: ${await now.innerText()}`);
    write(proposal, read(proposal).replaceAll("_(por completar)_", "Porque sí"));
    await open(`changes?id=${change}&tab=design`);
    check((await now.innerText()).includes("primer requisito"), `the next step isn't the requirements: ${await now.innerText()}`);
    await now.locator(".btn-primary").click();   // it goes to the tab and opens the form
    await drawer.waitFor();
    check(!(await saveButton.isEnabled()), "the button is on with an empty form");
    const part = (name, row = 0) => drawer.locator(`[data-part=${name}]`).nth(row);
    await drawer.locator("#req-title").fill("Un pedido pagado avisa al cliente");
    await drawer.locator("#req-when").fill("cuando se paga un pedido,");
    await drawer.locator("#req-must").fill("debe guardar un aviso con su número.");
    await part("title").fill("Pagar avisa");
    await part("given").fill("un pedido de Ana\nY sin pagar");
    await part("when").fill("Cuando se paga");
    check(!(await saveButton.isEnabled()), "the button is on with a scenario without its result");
    await part("then").fill("hay un aviso para Ana");
    await save();
    const text = read(requirements);
    for (const expected of ["## R1 · Un pedido pagado avisa al cliente\n", "**Servicio:** sales\n", "CUANDO se paga un pedido, EL SISTEMA DEBE guardar un aviso con su número.\n",
      "```gherkin\nEscenario: Pagar avisa\n  Dado un pedido de Ana\n  Y sin pagar\n  Cuando se paga\n  Entonces hay un aviso para Ana\n```"]) {
      check(text.toLowerCase().includes(expected.toLowerCase()), `requisitos.md hasn't «${expected}»:\n${text}`);
    }
    await until(async () => (await now.innerText()).includes("Haz el diseño"), `the next step isn't the design: ${await now.innerText()}`);
    await button("Editar R1").click();
    await save();
    check(read(requirements) === text, "opening it and saving changed the file");

    await page.getByRole("button", { name: "+ Requisito" }).click();
    await drawer.locator("#req-title").fill("Dos avisos no se repiten");
    await drawer.getByRole("checkbox").first().check();
    await drawer.locator("#req-must").fill("guardar un solo aviso por pedido");
    await save();
    await button("Subir R2").click();
    await until(() => /^## R2 [^]*^## R1 /m.test(read(requirements)), "R2 doesn't go up");
    await button("Quitar R2").click();
    await button("Quitar", page.locator(".req-card .step-confirm")).click();
    await until(() => !read(requirements).includes("## R2"), "R2 is still there");
    check(read(requirements) === text, `moving and removing changed R1:\n${read(requirements)}`);
  });

  await step("a requirement badly written by hand is pointed out and fixed with a click", async () => {
    const good = read(requirements);
    write(requirements, good.replace("```gherkin", "´´´gherkin").replace("  Cuando se paga", "  Cuandose paga").replace(/```\s*$/, "´´´\n"));
    await open(`changes?id=${change}&tab=req`);
    check((await page.locator(".next-step").innerText()).includes("Arregla los requisitos"), "the next step doesn't say it");
    await button("Arreglarlo").click();
    await until(() => read(requirements) === good, `it isn't as it was:\n${read(requirements)}`);
  });

  await step("design with forms: a new service with its list, entity, actions and states", async () => {
    await open(`changes?id=${change}&tab=design`);
    await add("Servicio nuevo");
    await drawer.getByPlaceholder("Payments", { exact: true }).fill("Notices");
    await save();
    await add("Lista de valores");
    check(!(await saveButton.isEnabled()), "the button is on with an empty form");
    await drawer.locator("select").first().selectOption({ label: await label(drawer.locator("select").first(), "notices") });
    await drawer.getByPlaceholder("PaymentStatus").fill("NoticeStatus");
    await drawer.getByPlaceholder("Pending, Captured, Failed").fill("Pending, Sent, Failed");
    await save();
    await add("Entidad");
    await drawer.getByPlaceholder("Payment", { exact: true }).fill("Notice");
    await field(0, "Message", "string");
    await button("+ Otro dato", drawer).click();
    await field(1, "Status", "NoticeStatus");
    await save();
    for (const [name, to] of [["MarkSent", "Sent"], ["MarkFailed", "Failed"]]) {
      await add("Acción");
      await drawer.getByPlaceholder("Refund").fill(name);
      await drawer.locator(".chips button", { hasText: /^Pending$/ }).click();
      await drawer.locator(".chips select").selectOption(to);
      await save();
    }
    const written = commands();
    check(written.some((c) => c.includes("new Notices")) && written.some((c) => c.includes("enum add NoticeStatus"))
      && written.some((c) => c.includes("add entity Notice")) && written.some((c) => c.includes("operation add Notice MarkFailed")), `diseno.md: ${written.join("\n")}`);
    check(written.filter((c) => c.includes("lifecycle Notice")).length === 1, `one step of states per entity: ${written.join("\n")}`);
    check(await page.locator(".step-warning").count() === 0, `warnings: ${await page.locator(".step-warning").allInnerTexts()}`);
  });

  await step("editing a step: a new name reaches the steps that use it; opening and saving changes nothing", async () => {
    const list = commands().findIndex((c) => c.includes("enum add NoticeStatus")) + 1;
    await edit(list);
    await drawer.getByPlaceholder("PaymentStatus").fill("NoticeState");
    await save();
    check(!commands().some((c) => c.includes("NoticeStatus")), `the old name is still there: ${commands().join("\n")}`);
    check(commands().some((c) => c.includes("Status:NoticeState")), `the entity doesn't follow it: ${commands().join("\n")}`);
    const saved = read(design).trim();
    for (let i = 1; i <= await steps.count(); i++) {
      await edit(i);
      if (await saveButton.isEnabled()) await saveButton.click(); else await button("Cancelar", drawer).click();
      await drawer.waitFor({ state: "detached" });
    }
    check(read(design).trim() === saved, `saving without touching changed the design:\n${read(design)}`);
  });

  await step("removing a step asks first, saying which ones would fail without it (also through others)", async () => {
    const before = commands().length;
    const entity = commands().findIndex((c) => c.includes("add entity Notice")) + 1;
    const list = commands().findIndex((c) => c.includes("enum add NoticeState")) + 1;
    await button(`Quitar el paso ${list}`).click();
    const asked = await page.locator(".step-confirm").innerText();
    check(asked.includes(`${[entity, entity + 1, entity + 2, entity + 3].join(", ")}.`), `the entity, its actions and its states: ${asked}`);
    await button("Cancelar", page.locator(".step-confirm")).click();
    check(commands().length === before, "cancelling removed something");
  });

  await step("change mode: a service edited on its page is kept in the change, the system untouched", async () => {
    const model = read(join(system, "sales", "stratum.json"));
    await page.locator("details.other-ways summary").click();
    await button("Editar en el Studio").click();
    await page.locator(".change-mode-bar").waitFor();
    await page.evaluate(() => Blazor.navigateTo("/services"));
    await page.locator("#nav-search").fill("Sales");
    await page.getByRole("button", { name: "Abrir Sales" }).click();
    await until(async () => (await page.locator(".crumbs").innerText()).includes("Sales"), "Sales doesn't open");
    await page.evaluate(() => Blazor.navigateTo("/entities"));
    await button("+ Añadir propiedad").first().click();
    const dialog = page.locator(".modal").last();
    await dialog.locator("input[type=text], input:not([type])").first().fill("Notes");
    await dialog.locator(".btn-primary").click();
    await page.locator("a[href=apply]").last().click();
    const keep = page.locator("main button, .main button", { hasText: `Guardar en ${change}` }).first();
    await until(() => keep.isEnabled(), "it can't be saved in the change");
    await keep.click();
    await until(() => commands().some((c) => c.includes("model apply --from")), "the design has no step with the model");
    check(read(join(system, "sales", "stratum.json")) === model, "the system changed before applying");
  });

  await step("the plan, applying it, and ticking a task", async () => {
    await open(`changes?id=${change}&tab=design`);
    await button("Ver el plan", page.locator(".next-step")).click();
    await page.locator(".plan-out").first().waitFor({ timeout: 90000 });
    check(!(await page.locator(".plan-out").first().innerText()).includes("✕"), await page.locator(".plan-out").first().innerText());
    await button("Aplicar al modelo").click();
    await until(() => existsSync(join(system, "notices", "stratum.json")), "the new service isn't there", 120000);
    await until(() => read(join(system, "sales", "stratum.json")).includes("Notes"), "Sales isn't changed");
    await sleep(1500);
    write(tasks, read(tasks).replace("- [ ] …", "- [ ] R1 · Revisar los textos"));
    await open(`changes?id=${change}&tab=tasks`);
    check(!(await page.locator(".change-steps, main, .main").first().innerText()).includes("por aplicar"), "it still says «por aplicar»");
    const own = page.getByRole("checkbox", { name: "R1 · Revisar los textos" });
    await own.click();
    await until(() => read(tasks).includes("- [x] R1 · Revisar los textos"), "the task isn't ticked in tareas.md");
    check(await own.isChecked(), "the page doesn't show it ticked");
  });

  await step("a task opens in Stratum's own editor, in the file itself; another one, in the same window", async () => {
    check((await page.locator(".next-step").innerText()).includes("Te faltan 2 archivos por escribir: empieza por Notice.MarkFailed"), `next step: ${await page.locator(".next-step").innerText()}`);
    const links = page.locator("ul.checks").getByRole("button", { name: "Abrir en Stratum" });
    check(await links.count() === 2, `${await links.count()} tasks open in Stratum, not 2`);
    const [code] = await Promise.all([context.waitForEvent("page"), links.nth(0).click()]);
    const active = async (name) => until(async () => (await code.locator(".sf-tab[aria-selected=true]").innerText().catch(() => "")).includes(name), `${name} isn't open`, 30000);
    await active("Notice.MarkFailed.cs");
    check((await code.locator(".cw-pick select").inputValue()) === "notices", "it's the window of another service");
    const before = context.pages().length;
    await links.nth(1).click();
    await active("Notice.MarkSent.cs");
    check(context.pages().length === before, "another window was opened");
    await code.close();
  });

  let second = "";
  const notices = join(system, "notices");
  const handler = join(notices, "src", "Notices.Application", "Events", "Sales", "OrderCreatedHandler.cs");
  const tests = join(notices, "tests", "Notices.Api.Tests", "Changes", "Cam02Tests.cs");
  await step("a handler with a form: what it creates, from which data, once per event; and its repository query", async () => {
    for (const service of ["sales", "notices"]) cli("messaging", "on", "--broker", "inMemory", "--path", join(system, service));
    cli("events", "on", "Order", "--path", join(system, "sales"));
    cli("entity", "update", "Notice", "--props", "Message:string, Status:NoticeState, OrderId:guid", "--path", notices);
    cli("change", "new", "Avisos de pedidos", "--services", "Notices", "--path", system);
    const folder = join(system, "docs", "cambios", readdirSync(join(system, "docs", "cambios")).find((f) => f.startsWith("CAM-02")));
    second = "CAM-02";
    write(join(folder, "propuesta.md"), read(join(folder, "propuesta.md")).replaceAll("_(por completar)_", "Porque sí"));
    write(join(folder, "requisitos.md"), "# Requisitos · CAM-02\n\n## R1 · Un pedido nuevo avisa\n\n**Servicio:** notices\n\nCUANDO sales crea un pedido, EL SISTEMA DEBE guardar un aviso con su número.\n\n"
      + '```gherkin\nEscenario: Un pedido nuevo avisa\n  Dado un pedido de Ana\n  Cuando notices recibe que se creó el pedido\n  Entonces hay un aviso que dice "Pedido"\n```\n');
    write(join(folder, "diseno.md"), "# Diseño · CAM-02\n\n## Modelo\n\n### notices\n\nstratum subscribe sales Order.Created\n\n## Decisiones\n\nNinguna.\n");
    cli("change", "plan", second, "--apply", "--path", system);
    await open(`changes?id=${second}&tab=tasks`);
    check((await page.locator(".next-step").innerText()).includes("OrderCreatedHandler"), `next step: ${await page.locator(".next-step").innerText()}`);
    await button("Escribir OrderCreatedHandler con el formulario").click();
    await drawer.waitFor();
    check(!(await saveButton.isEnabled()), "the button is on without the text of the notice");
    check((await drawer.locator(".missing").innerText()).includes("Message"), "it doesn't say what's missing");
    check(await drawer.locator("#hf-OrderId").inputValue() === "event:Id", "OrderId isn't proposed from the event");
    await drawer.locator("[data-target=Message] textarea").fill("Pedido {Number} de {Total:0.00} EUR");
    await until(() => saveButton.isEnabled(), "the button doesn't turn on");
    await saveButton.click();
    await drawer.waitFor({ state: "detached" });
    const text = read(handler);
    check(text.includes("$\"Pedido {integrationEvent.Number} de {integrationEvent.Total:0.00} EUR\"") && text.includes("ExistsAsync(integrationEvent.Id, cancellationToken)"), text);
    check(read(join(notices, "src", "Notices.Domain", "Notices", "INoticeRepository.cs")).includes("Task<bool> ExistsAsync(Guid orderId, CancellationToken cancellationToken);"), "the repository hasn't the query");
    await until(async () => (await page.locator(".next-step").innerText()).includes("Falta el test"), `the task isn't done: ${await page.locator(".next-step").innerText()}`);
  });

  await step("the test of a scenario with a form, filled in from its own words", async () => {
    await open(`changes?id=${second}&tab=check`);
    await button("Crear el test de Un pedido nuevo avisa").click();
    await drawer.waitFor();
    check(await drawer.locator("#tf-trigger").inputValue() === "event:OrderCreated", `it proposes ${await drawer.locator("#tf-trigger").inputValue()}`);
    check(await drawer.locator("[data-expect=Message]").inputValue() === "Pedido", "it doesn't propose what the scenario says");
    // The same form for something asked to the API: its data, what it answers and what it's checked (nothing is saved).
    await drawer.locator("#tf-trigger").selectOption("create:Notice");
    await drawer.locator("[data-event=Message]").fill("Hola");
    await drawer.locator("[data-expect=Message]").fill("Hola");
    check(await drawer.locator("#tf-status").inputValue() === "201", "creating something doesn't answer 201");
    await until(async () => (await drawer.locator(".written").textContent()).includes('PostAsJsonAsync(new Uri("/api/v1/notices"'), "the test of the API isn't written");
    await drawer.getByRole("button", { name: "Cancelar" }).click();
    await button("Crear el test de Un pedido nuevo avisa").click();
    await drawer.waitFor();
    await drawer.locator("[data-event=Number]").fill("P-7");
    await saveButton.click();
    await drawer.waitFor({ state: "detached" });
    const text = read(tests);
    for (const expected of ['[Trait("Escenario", "CAM-02 · Un pedido nuevo avisa")]', 'Number: "P-7"', "DeliverAsync<OrderCreatedHandler, OrderCreated>", 'Assert.Contains("Pedido", notice.Message']) {
      check(text.includes(expected), `the test hasn't «${expected}»:\n${text}`);
    }
    await until(async () => (await page.locator(".next-step").innerText()).includes("comprueba el cambio"), `next step: ${await page.locator(".next-step").innerText()}`);
  });

  await step("the assistant writes the tests: it shows the file, and it's saved only when it's accepted", async () => {
    const mine = read(tests);
    insist(() => rmSync(tests));
    await open(`changes?id=${second}&tab=check`);
    await button("Escribir los tests con el asistente").click();
    const input = page.locator(".as-input textarea");
    await until(async () => (await input.inputValue()).includes("Cam02Tests.cs"), "the message isn't prepared");
    const path = "notices/tests/Notices.Api.Tests/Changes/Cam02Tests.cs";
    answers = [
      { tool: "propose_file", input: { path: "notices/src/Notices.Domain/Notices/Notice.g.cs", content: "// no", why: "No" } },
      { tool: "propose_file", input: { path, content: mine, why: "El test del pedido nuevo." } },
      { text: "Listo: guárdalo y comprueba el cambio." }];
    await input.press("Enter");
    const plan = page.locator(".as-plan");
    await plan.waitFor({ timeout: 120000 });
    await page.getByText("Listo: guárdalo").waitFor({ timeout: 60000 });
    const refused = JSON.stringify(asked.at(-2).messages.at(-1));
    check(refused.includes("is_error") && refused.includes("no se escribe aquí"), `a .g.cs isn't refused: ${refused}`);
    check(await plan.count() === 1 && (await plan.innerText()).includes("+     [Fact]"), "it doesn't show the file");
    check(!existsSync(tests), "it was saved without asking");
    await button("Guardar el archivo", plan).click();
    await until(() => existsSync(tests), "it isn't saved");
    check(read(tests).replaceAll("\r\n", "\n") === mine.replaceAll("\r\n", "\n"), "it isn't what was shown");
    await until(async () => (await page.locator(".next-step").innerText()).includes("comprueba el cambio"), "the change doesn't see the test");
    await page.evaluate(() => stratumAssistant.toggle(false));
  });

  await step("undoing an applied change: it asks for the code that's yours, keeps a copy, and it can be applied again", async () => {
    const model = () => JSON.parse(read(join(notices, "stratum.json")));
    const code = read(handler);
    check(model().subscriptions?.length === 1, "it isn't applied");
    await open(`changes?id=${second}&tab=design`);
    await button("Deshacer el cambio…").click();
    const box = page.locator(".undo-box");
    await box.waitFor();
    check((await box.innerText()).includes("OrderCreatedHandler.cs") && (await box.innerText()).includes("Cam02Tests.cs"), `it doesn't say what's yours: ${await box.innerText()}`);
    const go = page.getByRole("button", { name: "Deshacer", exact: true });
    check(!(await go.isEnabled()), "it can be undone without saying what to do with your code");
    await box.locator("input[type=checkbox]").check();
    await until(() => go.isEnabled(), "the button doesn't turn on");
    await page.screenshot({ path: join(out, "undo.png") });
    await go.click();
    await box.waitFor({ state: "detached" });
    await page.locator(".msg.ok", { hasText: "Deshecho" }).waitFor();
    check(!existsSync(handler) && !existsSync(tests) && !model().subscriptions?.length, "something is left in the service");
    const folder = join(system, "docs", "cambios", readdirSync(join(system, "docs", "cambios")).find((f) => f.startsWith(second)));
    const copies = join(folder, readdirSync(folder).find((f) => f.startsWith("codigo-guardado")) ?? "no copies");
    check(read(join(copies, "notices", "src", "Notices.Application", "Events", "Sales", "OrderCreatedHandler.cs")) === code, "the copy isn't your code");
    check(await button("Deshacer el cambio…").count() === 0, "it offers to undo it again");
    await button("Aplicar al modelo").click();
    await until(() => existsSync(handler) && model().subscriptions?.length === 1, "it can't be applied again", 60000);
  });

  await step("checking that everything builds after a change: which services, and it can be stopped", async () => {
    await open(`changes?id=${second}&tab=design`);
    await button("Comprobar que compila").click();
    const box = page.locator(".build-check");
    await box.waitFor();
    check((await box.innerText()).includes("notices"), `it doesn't say what it builds: ${await box.innerText()}`);
    await button("Parar", box).click({ timeout: 5000 }).catch(() => {});   // or it had already ended
    await button("Comprobar otra vez", box).waitFor();
    await until(() => !running().some((p) => (p.Title ?? "").startsWith("Comprobar ")), "the build is still running");
  });

  await step("the validation of a value object's fields in its dialog: a wrong example is refused, a good one is written", async () => {
    await open("services");
    await page.locator("#nav-search").fill("Sales");
    await page.getByRole("button", { name: "Abrir Sales" }).click();
    await until(async () => (await page.locator(".crumbs").innerText()).includes("Sales"), "Sales doesn't open");
    await page.evaluate(() => Blazor.navigateTo("/entities"));
    await button("+ Nuevo value object").click();
    const dialog = page.locator(".modal").last();
    await dialog.getByLabel("Nombre", { exact: true }).first().fill("Price");
    await dialog.locator(".rows .r").nth(1).locator("input").fill("Currency");
    await dialog.locator(".rows .r").nth(1).locator("input").press("Tab");
    await dialog.getByRole("button", { name: "Reglas de Currency" }).click();
    await dialog.getByLabel("Patrón (expresión regular)").fill("^[A-Z]{3}$");
    await dialog.getByLabel("Ejemplo válido").fill("eur");
    await dialog.getByLabel("Ejemplo válido").press("Tab");
    await button("+ Añadir propiedad", dialog).click();
    await dialog.locator(".rows .r").nth(2).locator("input").fill("Amount");
    await dialog.locator(".btn-primary").click();
    await until(async () => (await dialog.innerText()).includes("no cumple el patrón"), "a wrong example is accepted");
    await dialog.getByLabel("Ejemplo válido").fill("EUR");
    await dialog.getByLabel("Ejemplo válido").press("Tab");
    await dialog.locator(".btn-primary").click();
    await until(async () => await page.locator(".modal").count() === 0, "the dialog doesn't close");
    await page.evaluate(() => Blazor.navigateTo("/apply"));
    const apply = page.locator("main button, .main button", { hasText: "Aplicar" }).first();
    await until(() => apply.isEnabled(), "there's nothing to apply");
    await apply.click();
    await until(() => { const t = read(join(system, "sales", "stratum.json")); return t.includes('"example": "EUR"') && t.includes("A-Z"); }, "the rules aren't in stratum.json");
  });

  await step("a rule over the copy of another service with the form; and an old copy, updated from the event map", async () => {
    const [clients, sales] = [join(system, "clients"), join(system, "sales")];
    cli("new", "Clients", "-o", clients, "--architecture", "clean-ddd", ...(process.env.PACKAGES ? ["--package-source", process.env.PACKAGES] : []));
    cli("enum", "add", "ClientStatus", "--values", "Active, Blocked", "--path", clients);
    cli("add", "entity", "Client", "--props", "Name:string, Status:ClientStatus", "--path", clients);
    cli("messaging", "on", "--broker", "kafka", "--path", clients);
    cli("events", "on", "Client", "--path", clients);
    cli("replica", "add", clients, "Client", "--fields", "Name, Status", "--path", sales);
    const order = JSON.parse(read(join(sales, "stratum.json"))).entities.find((e) => e.name === "Order");
    const spec = order.properties.map((p) => `${p.name}:${p.enum ?? p.of ?? p.references ?? p.type}${p.list ? "[]" : ""}${p.nullable ? "?" : ""}`);
    cli("entity", "update", "Order", "--props", [...spec, "ClientId:Client?"].join(", "), "--path", sales);
    await open("services");
    await page.locator("#nav-search").fill("Sales");
    await page.getByRole("button", { name: "Abrir Sales" }).click();
    await until(async () => (await page.locator(".crumbs").innerText()).includes("Sales"), "Sales doesn't open");
    await page.evaluate(() => Blazor.navigateTo("/entities"));
    await page.getByRole("button", { name: "Editar ClientId" }).first().click();
    const dialog = page.locator(".modal").last();
    await dialog.getByLabel("Dato que se comprueba").selectOption("Status");
    await dialog.locator(".btn-primary").click();
    await until(async () => (await dialog.innerText()).includes("Falta el valor"), "a condition without a value is accepted");
    await dialog.getByLabel("Valor que tiene que tener").selectOption("Active");
    await dialog.locator(".btn-primary").click();
    await until(async () => await page.locator(".modal").count() === 0, "the dialog doesn't close");
    await page.evaluate(() => Blazor.navigateTo("/apply"));
    const apply = page.locator("main button, .main button", { hasText: "Aplicar" }).first();
    await until(() => apply.isEnabled(), "there's nothing to apply");
    await apply.click();
    await until(() => read(join(sales, "stratum.json")).includes('"requires": "Status = Active"'), "the rule isn't in stratum.json");
    cli("--no-consumers", "rule", "set", "Client.Name", "--example", "Ana", "--path", clients);
    await open("events");
    await page.getByRole("button", { name: "Actualizar copia" }).first().click();
    await until(async () => await page.getByRole("button", { name: "Actualizar copia" }).count() === 0, "the copies are still old");
    check(read(join(sales, "stratum.json")).includes('"example": "Ana"'), "the copy wasn't updated");
  });

  await step("the verdict on the system, and an architecture rule added and removed with the form", async () => {
    await open("system/check");
    const verdict = page.locator(".verdict");
    await until(async () => !(await verdict.innerText()).includes("Comprobando"), "it doesn't end", 60000);
    await button("Empezar con las recomendadas").click();
    const rules = page.locator(".rules > li");
    await until(async () => await rules.count() === 3, "the recommended rules aren't there");
    await page.locator("#rule-kind").selectOption("forbid");
    check(await button("Añadir la regla").isDisabled(), "a rule about nothing can be added");
    await page.locator("#rule-what").fill("AutoMapper");
    await page.locator("#rule-because").fill("Los mapeos se escriben");
    await until(() => button("Añadir la regla").isEnabled(), "the button doesn't turn on");
    await button("Añadir la regla").click();
    await until(async () => await rules.count() === 4, "the rule isn't there");
    check(read(join(system, "stratum.rules.json")).includes("Los mapeos se escriben"), "the reason isn't in the file");
    await button("Quitar A4").click();
    await button("Sí, quitar").click();
    await until(async () => await rules.count() === 3, "the rule is still there");
    await until(async () => !(await verdict.innerText()).includes("Comprobando"), "it doesn't end", 60000);
    rmSync(join(system, "stratum.rules.json"));
  });

  await step("a process with a time limit: suggested, changed in its form, written when applied, and removed", async () => {
    const sales = join(system, "sales");
    cli("enum", "update", "OrderStatus", "--values", "Pending, Paid, Cancelled", "--path", sales);
    cli("entity", "operation", "add", "Order", "Pay", "--path", sales);
    cli("entity", "operation", "add", "Order", "Cancel", "--params", "Reason:string", "--path", sales);
    cli("entity", "lifecycle", "Order", "--state", "Status", "--transition", "Pay: Pending -> Paid", "--transition", "Cancel: Pending -> Cancelled", "--path", sales);
    const file = join(sales, "src", "Sales.Application", "Processes", "OrderProcessProcess.g.cs");
    await open("");
    await open("processes");
    await button("Proceso nuevo").click();
    const dialog = page.locator(".modal").last();
    await dialog.locator("#process-entity option", { hasText: "Order (Sales)" }).waitFor({ state: "attached" });
    await dialog.locator("#process-entity").selectOption({ label: await label(dialog.locator("#process-entity"), "order") });
    await until(async () => await dialog.locator("#process-name").inputValue() === "OrderProcess", "it doesn't suggest a process for Order");
    await dialog.locator("input[data-limit='0']").fill("nunca");
    await dialog.locator(".btn-primary").click();
    await dialog.locator(".msg.err").waitFor();
    await dialog.locator("input[data-limit='0']").fill("30m");
    await dialog.getByLabel("Reason").fill("No se ha pagado");
    await until(async () => (await dialog.innerText()).includes("si pasan 30m: Cancel(Reason=No se ha pagado)"), "it doesn't say what it will do");
    await dialog.locator(".btn-primary").click();
    await dialog.waitFor({ state: "detached" });
    await page.getByText("OrderProcess está en el borrador de Sales").waitFor();
    check(!existsSync(file), "it's written before applying");
    await page.locator(".msg.ok a[href=apply]").click();
    await button("Aplicar al repositorio").click();
    await until(() => existsSync(file) && read(join(sales, "stratum.json")).includes('"limit": "30m"'), "its code isn't there, or the model doesn't say it");   // stratum.json is the last one
    check(read(file).includes('PerformCancel("No se ha pagado")'), "the model or the code don't say it");
    await open("processes");
    await page.getByRole("tab", { name: "En marcha" }).click();
    await page.getByText("No está arrancado").waitFor();
    await page.getByRole("tab", { name: "Definidos" }).click();
    await button("Quitar").click();
    await page.getByText("OrderProcess se quita de Sales").waitFor();
    await page.locator(".msg.ok a[href=apply]").click();
    await button("Aplicar al repositorio").click();
    await until(() => !existsSync(file), "its code is still there");
  });

  await step("permissions: a role with everything, another only with its own, and out again", async () => {
    const sales = join(system, "sales");
    const file = join(sales, "src", "Sales.Api", "Features", "Orders", "OrderAccess.g.cs");
    await open("");
    await open("access");
    const card = page.locator("[data-access=Order]").first();
    await card.getByRole("button", { name: "Dar permisos" }).click();
    const dialog = page.locator(".modal").last();
    const add = async (role) => {
      await dialog.locator("#access-role").fill(role);
      await dialog.getByRole("button", { name: "Añadir", exact: true }).click();
      await dialog.locator(`tr[data-role=${role}]`).waitFor();
    };
    const level = (role, action) => dialog.locator(`tr[data-role=${role}] select[data-action=${action}]`);
    await add("empleado");
    check(await level("empleado", "delete").inputValue() === "all", "the first role doesn't get everything");
    await add("cliente");
    check(await level("cliente", "read").inputValue() === "", "the second role starts with something");
    await level("cliente", "read").selectOption("own");
    await dialog.locator("#access-owner").waitFor();
    const field = await dialog.locator("#access-owner").evaluate((e) => [...e.options].map((o) => o.value).filter(Boolean)[0]);
    check(field, "nothing can say whose an order is");
    await dialog.locator("#access-owner").selectOption(field);
    await until(async () => (await dialog.innerText()).includes("ver: empleado; cliente (solo lo suyo)"), "it doesn't say what it will do");
    await dialog.locator(".btn-primary").click();
    await dialog.waitFor({ state: "detached" });
    await page.getByText("Los permisos de Order están en el borrador de Sales").waitFor();
    check(!existsSync(file), "it's written before applying");
    await page.locator(".msg.ok a[href=apply]").click();
    await button("Aplicar al repositorio").click();
    await until(() => existsSync(file) && read(join(sales, "stratum.json")).includes('"auth": true'), "its code or the sign-in aren't there");   // stratum.json is the last one
    check(read(file).includes('Read { get; } = new() { All = ["empleado"], Own = ["cliente"] }'), `the code doesn't say it: ${read(file)}`);
    await open("access");
    await card.getByRole("button", { name: "Cambiar" }).click();
    check(await level("cliente", "read").inputValue() === "own", "it isn't read back");
    await dialog.getByRole("button", { name: /^Quitar los permisos/ }).click();
    await dialog.waitFor({ state: "detached" });
    await page.locator(".msg.ok a[href=apply]").click();
    await button("Aplicar al repositorio").click();
    await until(() => !existsSync(file), "its code is still there");
  });

  await step("deployment from GitHub: what's missing, on with a click, the commands to copy, and off", async () => {
    const workspace = join(system, "stratum.workspace.json");
    const before = existsSync(workspace) ? read(workspace) : null;
    const workflow = join(system, ".github", "workflows", "deploy.yml");
    await open("system/deploy");
    check(await page.getByRole("button", { name: "Solo cuando yo lo pida" }).isDisabled(), "it can be turned on without GitHub and Docker");
    cli("gateway", "on");
    cli("deploy", "add", "docker", "--public-url", "https://1-2-3-4.sslip.io");
    write(workspace, JSON.stringify({ ...JSON.parse(before ?? "{}"), github: { layout: "system", repository: "acme/follow" } }));
    await open("");
    await open("system/deploy");
    await page.getByRole("button", { name: "Solo cuando yo lo pida" }).click();
    await until(() => existsSync(workflow), "the workflow isn't written");
    check(!read(workflow).includes("push:"), "it deploys by itself, and it was only when asked");
    await page.locator("main details summary").waitFor();
    check((await page.locator("main details").textContent()).includes("gh secret set DEPLOY_SSH_KEY"), "the commands aren't shown");
    check(await page.getByRole("button", { name: "Desplegar ahora" }).isDisabled(), "it can deploy without a server");
    // The backups of the server (1.3).
    const watch = join(system, ".github", "workflows", "backups.yml");
    const outside = page.getByLabel("También fuera del servidor (opcional)");
    await outside.fill("una clave");
    await outside.press("Tab");
    await page.getByRole("button", { name: "Activar las copias" }).click();
    await page.getByText("no es un destino").waitFor();
    await outside.fill("fuera:copias");
    await outside.press("Tab");
    await page.getByRole("button", { name: "Activar las copias" }).click();
    await until(() => existsSync(watch), "the backups aren't on");
    await page.getByRole("button", { name: "Quitarlas" }).click();
    await until(() => !existsSync(watch), "the backups are still on");
    await until(async () => !(await page.getByRole("button", { name: "Dejar de desplegar desde GitHub" }).isDisabled()), "the page doesn't answer");
    await page.getByRole("button", { name: "Dejar de desplegar desde GitHub" }).click();
    await until(() => !existsSync(workflow), "the workflow is still there");
    if (before !== null) write(workspace, before); else rmSync(workspace);
  });

  await step("a system that wasn't made with Stratum: read, seen on its map, and what would be sent to an AI is shown first", async () => {
    const legacy = fileURLToPath(new URL("legacy-system", import.meta.url));
    await open("system/adopt");
    const folder = page.getByLabel("Carpeta del sistema que quieres leer");
    await folder.fill(legacy);
    await folder.press("Tab");
    await button("Leer").click();
    const wrong = page.locator("main > .msg.warn[role=alert]");
    await page.getByText("✔ Leído: 3 servicios.").or(wrong).first().waitFor({ timeout: 60000 });
    check(await wrong.count() === 0, `it can't be read: ${await wrong.first().innerText().catch(() => "")}`);
    await button("Sales", page.locator("#tab-services")).click();
    await page.getByText("POST /api/Orders/{id:int}/ship").waitFor();
    await page.getByRole("tab", { name: "Mapa" }).click();
    await until(async () => await page.locator(".adopt-node").count() === 3, "the map doesn't have the three services");
    await page.locator(".adopt-node", { hasText: "Sales" }).click();
    await page.locator("#tab-map .checks").getByText("ProductPriceChanged").waitFor();
    await page.getByRole("tab", { name: "No cuadra" }).click();
    await page.getByText("Sales espera Currency en ProductPriceChanged").waitFor();
    await page.getByRole("tab", { name: "Sin entender" }).click();
    const before = asked.length;
    await button("Ver lo que se mandaría").click();
    await page.locator("#tab-doubts pre").waitFor();
    check((await page.locator("#tab-doubts pre").innerText()).includes('settings["Courier:Url"]'), "the code that would be sent isn't shown");
    await button("Llevarlo al asistente").click();
    await until(async () => (await page.locator("#stratum-assistant textarea").inputValue()).includes("adopt_suggest"), "the question doesn't reach the assistant");
    check(asked.length === before, "something was sent to the AI without pressing Send");
    // The AI cites a line that isn't there (refused), and then the real one: noted, and waiting for somebody's yes.
    const says = (code) => ({ tool: "adopt_suggest", input: { system: "legacy-system", service: "Sales", kind: "call", name: "POST /pickups", detail: "Catalog", file: "src/Store.Sales.API/Clients.cs", line: 12, code, why: "Pide la recogida." } });
    answers = [says("http.PostAsync(invented)"), says("public Task Collect(int order) =>"), { text: "Anotado: decide tú." }];
    await page.locator("#stratum-assistant textarea").press("Enter");
    await page.getByText("Anotado: decide tú.").waitFor({ timeout: 60000 });
    check(JSON.stringify(asked.at(-2).messages.at(-1)).includes("no está esa línea"), "a line that isn't there is accepted");
    await page.evaluate(() => stratumAssistant.toggle(false));
    await button("Aceptar", page.locator("#tab-doubts")).click();
    await page.locator("#tab-doubts").getByText("aceptado", { exact: true }).waitFor();
    await page.getByText("No queda nada sin entender").waitFor();
    // A copy of one of its services, and whether both answer the same: two servers that aren't, and nothing but GET for the original.
    await page.getByRole("tab", { name: "Copiar" }).click();
    await button("Crear la copia: Catalog").click();
    await until(() => existsSync(join(system, "catalog", "stratum.json")), "the copy isn't made", 60000);
    await button("Lo que hace Product.ChangePrice (PUT /api/products/{id:guid}/price)").click();
    await page.locator("#tab-copy pre").filter({ hasText: "throw new ArgumentException" }).waitFor();
    await page.getByLabel("Hecha: Lo que hace Product.ChangePrice (PUT /api/products/{id:guid}/price)").check();
    await page.getByText("1 de 1 tareas a mano hechas").waitFor();
    const calls = [];
    const serve = (answer) => new Promise((resolve) => {
      const server = createServer((request, response) => {
        const [status, body] = answer(request.method, request.url);
        response.writeHead(status, { "content-type": "application/json", connection: "close" });
        response.end(JSON.stringify(body));
      });
      server.listen(0, "127.0.0.1", () => resolve(server));
    });
    const chair = { id: "7d0f1c1e-0000-4000-8000-000000000001", name: "Silla", price: 40, state: 1 };
    const old = await serve((method, url) => { calls.push(method); return url === "/api/products" ? [200, [chair]] : [200, chair]; });
    const mine = { id: "9a0f1c1e-0000-4000-8000-000000000009", originalId: chair.id, name: "Silla", price: 41.5, state: "OnSale" };
    const made = await serve((_, url) => (url.startsWith("/api/v1/products?") ? [200, { items: [mine] }] : [200, mine]));
    try {
      await page.getByLabel("El original", { exact: true }).fill(`http://localhost:${old.address().port}`);
      await page.getByLabel("La copia", { exact: true }).fill(`http://localhost:${made.address().port}`);
      await page.keyboard.press("Tab");
      await button("Comparar").click();
      await page.getByText("Price: 40 → 41.5").first().waitFor({ timeout: 30000 });
      check(!(await page.locator("#tab-copy").innerText()).includes("State:"), "the same state, said as a number and by its name, isn't seen as equal");
      check(calls.length > 0 && calls.every((m) => m === "GET"), `the original was asked for more than reads: ${calls}`);
    } finally {
      old.close();
      made.close();
    }
    await button("Quitar", page.locator("main > .row").first()).click();
    await button("Sí, quitar").click();
    await until(() => !existsSync(join(system, "adopted", "legacy-system.json")), "the reading is still there");
  });

  await step("the code editor: it says when it can't load, recovers with a click and keeps what was typed; errors can be copied", async () => {
    let blocked = true;
    await page.route("**/_studio/monaco/vs/loader.js", (route) => (blocked ? route.abort() : route.continue()));
    await page.goto(base + "window/code?folder=sales");
    await page.locator(".sf-notice").waitFor();
    await page.locator(".sf-row").first().waitFor();
    await ready(page);   // the page is drawn once, and again when it starts to answer
    await page.locator(".sf-filter input").fill("Order.cs");
    await page.locator(".sf-row", { hasText: "Order.cs" }).first().dblclick();
    await page.locator("textarea.code-editor").click();
    await page.keyboard.press("Control+End");
    await page.keyboard.type("// mine");
    blocked = false;
    await page.locator(".sf-notice button").click();
    await page.locator(".monaco-editor").first().waitFor();
    check((await page.evaluate("stratumCode.current().text")).includes("// mine"), "what was typed is lost");
    const problem = { line: 1, column: 1, endLine: 1, endColumn: 5, code: "CS1061", message: "no contiene una definición", error: true };
    await page.route("**/_studio/code/problems", (route) => route.fulfill({ json: { ready: true, error: null, problems: [problem] } }));
    await page.keyboard.type(" ");
    if (await page.locator(".sf-problems.open").count() === 0) await page.locator(".sf-ptoggle").click();
    await page.locator(".sf-prow").first().click({ button: "right" });
    check((await page.locator(".sf-menu").innerText()).includes("Copiar error"), "the menu can't copy the error");
    await page.keyboard.press("Escape");
    pageErrors = pageErrors.filter((e) => !/loader|monaco/i.test(e));
  });

  await step("closing the Studio in the middle of a build leaves nothing running", async () => {
    await open("");
    await page.locator("#nav-search").fill("Sales");
    await page.getByRole("button", { name: "Abrir Sales" }).click();
    await until(async () => (await page.locator(".crumbs").innerText()).includes("Sales"), "Sales doesn't open");
    await page.evaluate(() => Blazor.navigateTo("/service/build"));
    await button("Compilar").first().click();
    let build = null;
    await until(() => (build = running().find((p) => p.Kind === "task")), "the build isn't in the list of what runs");
    // On Windows this is the hard way (like the task manager): its job object has to take the build with it.
    studio.kill();
    await until(closed, "the Studio doesn't close with a page open", 8000);
    await until(() => !alive(build.Pid), `the build (${build.Pid}) is still running`, 10000);
    pageErrors = [];
  });

  await step("what an earlier session left is offered to be closed; stratum ps and stratum stop", async () => {
    const left = spawn(process.execPath, ["-e", "setInterval(() => {}, 1000)"], { stdio: "ignore" });
    try {
      mkdirSync(join(home, "processes"), { recursive: true });
      write(join(home, "processes", `${left.pid}.json`), JSON.stringify({
        Pid: left.pid, StartedAt: new Date().toISOString(), Kind: "system", Title: "Sistema (Aspire)", Workspace: system, Version: "0", Port: null, Parent: 2147480000,
      }));
      await openStudio();
      check(studioLog.includes("stratum stop --left"), `the terminal doesn't say it: ${studioLog}`);
      await open("");
      await button("Cerrarlo", page.locator(".leftovers")).click();
      await page.locator(".leftovers").waitFor({ state: "detached" });
      await until(() => left.exitCode !== null || left.signalCode !== null, "it is still running");
      check(cli("ps").includes(`http://localhost:${port}`), "stratum ps doesn't show the Studio");
      // Not waiting for it with cli(): Node wouldn't notice that the Studio, its child, has ended.
      const stop = spawn(command, [...before, "stop", "--all"], { env, cwd: system, stdio: "ignore" });
      const stopped = await new Promise((resolve) => stop.on("exit", resolve));
      check(stopped === 0, `stratum stop --all ended with ${stopped}`);
      await until(closed, "stratum stop --all doesn't close the Studio");
      check(cli("ps").includes("nada en marcha"), "stratum ps still shows something");
      pageErrors = [];
    } finally {
      left.kill();
    }
  });
} catch (e) {
  failed = true;
  console.log(`  ${ko} clicks: ${e.message}`);
} finally {
  await browser.close();
  claude.closeAllConnections();
  claude.close();
  if (studio && !closed()) studio.kill();
  if (failed && studioLog.trim()) console.log(`    the Studio's output: ${studioLog.trim().slice(-1500)}`);
  if (!process.env.WORK) {
    await sleep(500);
    // Windows doesn't let a folder go while something still uses it: that's no reason to hide the result.
    try { rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 300 }); } catch (e) { console.log(`    ${work} is still in use: ${e.code}`); }
  }
}

function running() {
  const folder = join(home, "processes");
  if (!existsSync(folder)) return [];
  return readdirSync(folder).filter((f) => f.endsWith(".json")).flatMap((f) => {
    try { return [JSON.parse(readFileSync(join(folder, f), "utf8"))]; } catch { return []; }
  });
}

async function label(select, text) {
  const labels = await select.locator("option").allInnerTexts();
  return labels.find((l) => l.toLowerCase().includes(text)) ?? labels[0];
}

process.exit(failed ? 1 : 0);
