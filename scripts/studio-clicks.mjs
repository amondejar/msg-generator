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
const env = { ...process.env, STRATUM_HOME: home, STRATUM_STUDIO_LANGUAGE: "es", STRATUM_NO_UPDATE_CHECK: "1" };
mkdirSync(system, { recursive: true });
mkdirSync(home, { recursive: true });
rmSync(out, { recursive: true, force: true });
mkdirSync(out, { recursive: true });

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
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
page.setDefaultTimeout(15000);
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
  const connected = page.waitForEvent("websocket", { timeout: 20000 });
  await page.goto(base + path);
  const socket = await connected;
  await socket.waitForEvent("framereceived", { timeout: 20000 });
  await sleep(400);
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
const commands = () => readFileSync(design, "utf8").split("\n").filter((l) => l.startsWith("stratum "));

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
    for (const path of ["", "services", "events", "changes", "stories", "spec", "run", "templates", "traces", "designer", "system/databases", "system/files", "system/github", "system/scenarios"]) {
      const response = await page.goto(base + path);
      check(response.ok(), `/${path} answers ${response.status()}`);
      await sleep(700);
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
    writeFileSync(proposal, readFileSync(proposal, "utf8").replaceAll("_(por completar)_", "Porque sí"));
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
    const text = readFileSync(requirements, "utf8");
    for (const expected of ["## R1 · Un pedido pagado avisa al cliente\n", "**Servicio:** sales\n", "CUANDO se paga un pedido, EL SISTEMA DEBE guardar un aviso con su número.\n",
      "```gherkin\nEscenario: Pagar avisa\n  Dado un pedido de Ana\n  Y sin pagar\n  Cuando se paga\n  Entonces hay un aviso para Ana\n```"]) {
      check(text.toLowerCase().includes(expected.toLowerCase()), `requisitos.md hasn't «${expected}»:\n${text}`);
    }
    await until(async () => (await now.innerText()).includes("Haz el diseño"), `the next step isn't the design: ${await now.innerText()}`);
    await button("Editar R1").click();
    await save();
    check(readFileSync(requirements, "utf8") === text, "opening it and saving changed the file");

    await page.getByRole("button", { name: "+ Requisito" }).click();
    await drawer.locator("#req-title").fill("Dos avisos no se repiten");
    await drawer.getByRole("checkbox").first().check();
    await drawer.locator("#req-must").fill("guardar un solo aviso por pedido");
    await save();
    await button("Subir R2").click();
    await until(() => /^## R2 [^]*^## R1 /m.test(readFileSync(requirements, "utf8")), "R2 doesn't go up");
    await button("Quitar R2").click();
    await button("Quitar", page.locator(".req-card .step-confirm")).click();
    await until(() => !readFileSync(requirements, "utf8").includes("## R2"), "R2 is still there");
    check(readFileSync(requirements, "utf8") === text, `moving and removing changed R1:\n${readFileSync(requirements, "utf8")}`);
  });

  await step("a requirement badly written by hand is pointed out and fixed with a click", async () => {
    const good = readFileSync(requirements, "utf8");
    writeFileSync(requirements, good.replace("```gherkin", "´´´gherkin").replace("  Cuando se paga", "  Cuandose paga").replace(/```\s*$/, "´´´\n"));
    await open(`changes?id=${change}&tab=req`);
    check((await page.locator(".next-step").innerText()).includes("Arregla los requisitos"), "the next step doesn't say it");
    await button("Arreglarlo").click();
    await until(() => readFileSync(requirements, "utf8") === good, `it isn't as it was:\n${readFileSync(requirements, "utf8")}`);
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
    const saved = readFileSync(design, "utf8").trim();
    for (let i = 1; i <= await steps.count(); i++) {
      await edit(i);
      if (await saveButton.isEnabled()) await saveButton.click(); else await button("Cancelar", drawer).click();
      await drawer.waitFor({ state: "detached" });
    }
    check(readFileSync(design, "utf8").trim() === saved, `saving without touching changed the design:\n${readFileSync(design, "utf8")}`);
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
    const model = readFileSync(join(system, "sales", "stratum.json"), "utf8");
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
    check(readFileSync(join(system, "sales", "stratum.json"), "utf8") === model, "the system changed before applying");
  });

  await step("the plan, applying it, and ticking a task", async () => {
    await open(`changes?id=${change}&tab=design`);
    await button("Ver el plan", page.locator(".next-step")).click();
    await page.locator(".plan-out").first().waitFor({ timeout: 90000 });
    check(!(await page.locator(".plan-out").first().innerText()).includes("✕"), await page.locator(".plan-out").first().innerText());
    await button("Aplicar al modelo").click();
    await until(() => existsSync(join(system, "notices", "stratum.json")), "the new service isn't there", 120000);
    await until(() => readFileSync(join(system, "sales", "stratum.json"), "utf8").includes("Notes"), "Sales isn't changed");
    await sleep(1500);
    writeFileSync(tasks, readFileSync(tasks, "utf8").replace("- [ ] …", "- [ ] R1 · Revisar los textos"));
    await open(`changes?id=${change}&tab=tasks`);
    check(!(await page.locator(".change-steps, main, .main").first().innerText()).includes("por aplicar"), "it still says «por aplicar»");
    const own = page.getByRole("checkbox", { name: "R1 · Revisar los textos" });
    await own.click();
    await until(() => readFileSync(tasks, "utf8").includes("- [x] R1 · Revisar los textos"), "the task isn't ticked in tareas.md");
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

  await step("the code editor: it says when it can't load, recovers with a click and keeps what was typed; errors can be copied", async () => {
    let blocked = true;
    await page.route("**/_studio/monaco/vs/loader.js", (route) => (blocked ? route.abort() : route.continue()));
    await page.goto(base + "window/code?folder=sales");
    await page.locator(".sf-notice").waitFor();
    await page.locator(".sf-row").first().waitFor();
    await sleep(1500);   // the page is drawn once, and again when it starts to answer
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
      writeFileSync(join(home, "processes", `${left.pid}.json`), JSON.stringify({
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
  if (studio && !closed()) studio.kill();
  if (failed && studioLog.trim()) console.log(`    the Studio's output: ${studioLog.trim().slice(-1500)}`);
  if (!process.env.WORK) { await sleep(500); rmSync(work, { recursive: true, force: true, maxRetries: 5, retryDelay: 300 }); }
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
