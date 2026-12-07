// The "Escenarios" page (Components/Pages/ScenariosPage.razor renders an empty <div data-stratum-scenarios>): the
// system's scenarios (scenarios/*.scenario.json) in a list, the selected one in Monaco with the schema built from the
// system (its services, topics, routes and users: suggestions and errors while typing), and running them with each
// step's result as it happens. Plain DOM talking to /_studio/scenarios (ScenariosApi.cs): it works the same before
// and after Blazor connects.
(() => {
    if (window.stratumScenarios) return;
    const english = () => document.documentElement.lang === "en";
    const T = (es, en) => english() ? en : es;
    const API = "/_studio/scenarios/";
    const SCHEMA_URI = "https://stratum.local/schemas/scenario.schema.json";
    const escape = (text) => String(text ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
    const h = (tag, cls, html) => { const e = document.createElement(tag); if (cls) e.className = cls; if (html !== undefined) e.innerHTML = html; return e; };
    const store = {
        get(key, fallback) { try { const v = sessionStorage.getItem(key); return v === null ? fallback : JSON.parse(v); } catch { return fallback; } },
        set(key, value) { try { sessionStorage.setItem(key, JSON.stringify(value)); } catch { } },
    };
    const request = async (method, op, data) => {
        let url = API + op, body;
        if (method === "GET" && data) url += "?" + new URLSearchParams(data).toString();
        else if (method !== "GET") body = JSON.stringify(data ?? {});
        const response = await fetch(url, { method, headers: body ? { "Content-Type": "application/json" } : undefined, body });
        const result = await response.json().catch(() => ({}));
        if (!response.ok) throw new Error(result.error || T(`El Studio respondió ${response.status}.`, `The Studio answered ${response.status}.`));
        return result;
    };
    const seconds = (ms) => ms >= 1000 ? `${(ms / 1000).toFixed(1)} s` : `${ms} ms`;
    const MARK = { ok: "✔", failed: "✕", skipped: "·", running: "◌" };

    const style = () => {
        if (document.getElementById("stratum-scenarios-style")) return;
        const css = h("style");
        css.id = "stratum-scenarios-style";
        css.textContent = `
.ss { display: grid; grid-template-columns: 290px 1fr; gap: 14px; height: calc(100vh - 170px); min-height: 520px; }
.ss [hidden] { display: none !important; }
.ss-side, .ss-main { background: var(--panel); border: 1px solid var(--line); border-radius: var(--radius); min-height: 0; display: flex; flex-direction: column; }
.ss-tools { display: flex; gap: 6px; padding: 10px; border-bottom: 1px solid var(--line); flex-wrap: wrap; }
.ss-b { min-height: 30px; padding: 0 10px; border-radius: 7px; border: 1px solid var(--line-2); background: transparent; color: var(--text); font: inherit; font-size: 13px; font-weight: 600; cursor: pointer; display: inline-flex; align-items: center; gap: 6px; }
.ss-b:hover:not(:disabled) { border-color: var(--muted); }
.ss-b:disabled { opacity: .5; cursor: default; }
.ss-b.primary { background: var(--accent); border-color: var(--accent); color: var(--accent-ink); }
.ss-b.danger { border-color: var(--err); color: var(--err); }
.ss-new { display: flex; gap: 6px; padding: 10px; border-bottom: 1px solid var(--line); }
.ss-new input { flex: 1; min-width: 0; background: var(--bg); color: var(--text); border: 1px solid var(--line-2); border-radius: 7px; padding: 6px 8px; font: inherit; font-size: 13px; }
.ss-list { overflow: auto; flex: 1; padding: 6px; }
.ss-item { display: grid; grid-template-columns: 18px 1fr auto; gap: 8px; align-items: start; padding: 8px; border-radius: 8px; cursor: pointer; border: 1px solid transparent; }
.ss-item:hover { background: var(--panel-2); }
.ss-item.active { background: var(--accent-bg); border-color: #1f4d4a; }
.ss-item .n { font-weight: 600; font-size: 13.5px; color: var(--text); overflow-wrap: anywhere; }
.ss-item .s { font-size: 12px; color: var(--muted); margin-top: 2px; }
.ss-item .st { font-size: 14px; line-height: 20px; text-align: center; }
.ss-item .dirty { color: var(--warn); font-size: 12px; }
.st.ok { color: var(--ok); } .st.failed { color: var(--err); } .st.running { color: var(--accent); } .st.none { color: var(--line-2); } .st.problems { color: var(--warn); }
.ss-empty { color: var(--muted); font-size: 13px; padding: 14px; line-height: 1.5; }
.ss-empty code, .ss-hint code { font-family: var(--mono); font-size: 12px; color: var(--text-2); }
.ss-head { display: flex; gap: 10px; align-items: center; padding: 10px 12px; border-bottom: 1px solid var(--line); flex-wrap: wrap; }
.ss-head .t { font-weight: 700; font-size: 15px; }
.ss-head .f { font-family: var(--mono); font-size: 12px; color: var(--muted); }
.ss-head .sp { flex: 1; }
.ss-body { flex: 1; min-height: 0; display: grid; grid-template-rows: minmax(160px, 1fr) auto; }
.ss-editor { min-height: 0; position: relative; }
.ss-editor .host { position: absolute; inset: 0; }
.ss-editor textarea { position: absolute; inset: 0; width: 100%; height: 100%; box-sizing: border-box; background: #131821; color: var(--text); border: 0; padding: 10px; font: 13px/1.5 var(--mono); resize: none; }
.ss-problems { border-top: 1px solid var(--line); max-height: 110px; overflow: auto; padding: 6px 12px; font-size: 12.5px; }
.ss-problems div { color: var(--warn); padding: 2px 0; }
.ss-problems div.err { color: var(--err); }
.ss-result { border-top: 1px solid var(--line); max-height: 40vh; overflow: auto; padding: 10px 12px; }
.ss-result .sum { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; font-size: 13px; margin-bottom: 8px; }
.ss-result .sum b.ok { color: var(--ok); } .ss-result .sum b.failed { color: var(--err); } .ss-result .sum b.running { color: var(--accent); }
.ss-result .sum .mono { font-family: var(--mono); font-size: 12px; color: var(--muted); }
.ss-result a { color: var(--link); font-size: 12.5px; text-decoration: none; cursor: pointer; }
.ss-step { display: grid; grid-template-columns: 18px 1fr auto; gap: 8px; padding: 5px 0; border-top: 1px dashed var(--line); font-size: 13px; }
.ss-step:first-of-type { border-top: 0; }
.ss-step .ss-ti { color: var(--text); }
.ss-step .ss-ms { color: var(--muted); font-size: 12px; white-space: nowrap; }
.ss-step .ss-m { color: var(--text-2); font-size: 12.5px; margin-top: 2px; }
.ss-step.failed .ss-m { color: var(--err); }
.ss-step.skipped .ss-ti { color: var(--muted); }
.ss-step pre { margin: 4px 0 0; font: 12px/1.45 var(--mono); color: var(--muted); white-space: pre-wrap; overflow-wrap: anywhere; }
.ss-notice { margin: 10px; padding: 8px 10px; border-radius: 8px; font-size: 12.5px; line-height: 1.45; border: 1px solid #5a4a1c; background: #2a2410; color: var(--warn); }
.ss-notice.err { border-color: #5c2a2a; background: #2a1414; color: var(--err); }
.ss-hint { padding: 8px 12px; font-size: 12px; color: var(--muted); border-top: 1px solid var(--line); line-height: 1.5; }
.ss-welcome { margin: auto; text-align: center; color: var(--muted); font-size: 13.5px; padding: 30px; line-height: 1.6; max-width: 520px; }
`;
        document.head.appendChild(css);
    };

    let schemaSet = false;
    const useSchema = async () => {
        const monaco = window.monaco;
        if (!monaco?.languages?.json?.jsonDefaults) return;
        try {
            const schema = await request("GET", "schema");
            monaco.languages.json.jsonDefaults.setDiagnosticsOptions({
                validate: true, allowComments: false, enableSchemaRequest: false, schemaValidation: "error",
                schemas: [{ uri: SCHEMA_URI, fileMatch: ["*.scenario.json"], schema }],
            });
            schemaSet = true;
        } catch (e) { console.warn("scenario schema", e); }
    };

    let counter = 0;
    const create = (el) => {
        style();
        const editorId = "scenarios-" + (++counter);
        const state = {
            list: [], info: {}, selected: store.get("stratum.scenarios.selected", null), results: {}, running: false, runningId: null,
            monaco: false, opened: new Set(), problems: {}, destroyed: false, confirmDelete: false,
        };
        el.innerHTML = "";
        el.classList.add("ss");
        const side = h("div", "ss-side"), main = h("div", "ss-main");
        el.append(side, main);

        // ---------- Side: tools, the new form, the list
        const tools = h("div", "ss-tools");
        const newButton = h("button", "ss-b", "+ " + T("Nuevo", "New"));
        const runAll = h("button", "ss-b primary", "▶ " + T("Ejecutar todos", "Run all"));
        const reload = h("button", "ss-b", "↻");
        reload.title = T("Volver a leer los escenarios", "Read the scenarios again");
        tools.append(newButton, runAll, reload);
        const form = h("div", "ss-new");
        form.hidden = true;
        const nameInput = h("input");
        nameInput.type = "text";
        nameInput.placeholder = T("Nombre: Pedido pagado", "Name: Order paid");
        const createButton = h("button", "ss-b primary", T("Crear", "Create"));
        form.append(nameInput, createButton);
        const notices = h("div");
        const list = h("div", "ss-list");
        side.append(tools, form, notices, list);

        // ---------- Main: head, editor, problems, result
        const head = h("div", "ss-head");
        const body = h("div", "ss-body");
        const editorBox = h("div", "ss-editor");
        const host = h("div", "host");
        editorBox.append(host);
        const below = h("div");
        const problems = h("div", "ss-problems");
        const result = h("div", "ss-result");
        const hint = h("div", "ss-hint");
        below.append(problems, result, hint);
        body.append(editorBox, below);
        const welcome = h("div", "ss-welcome");
        main.append(head, body, welcome);

        let fallback = null;
        const text = (id) => state.monaco ? window.stratumCode.text(editorId, id) : (fallback && fallback.dataset.id === id ? fallback.value : null);
        const dirty = (id) => state.monaco ? window.stratumCode.dirty(editorId, id) : (fallback?.dataset.id === id && fallback.value !== fallback.dataset.saved);

        const status = (s) => {
            if (state.runningId === s.id) return ["running", MARK.running, T("ejecutándose", "running")];
            const r = state.results[s.id];
            if (r) return r.ok ? ["ok", MARK.ok, T("pasa", "passes")] : ["failed", MARK.failed, T("falla", "fails")];
            if ((state.problems[s.id] ?? s.problems).length) return ["problems", "!", T("tiene problemas", "has problems")];
            return ["none", "○", T("sin ejecutar", "not run")];
        };

        const renderList = () => {
            list.innerHTML = "";
            if (state.list.length === 0) {
                list.innerHTML = `<div class="ss-empty">${T(
                    `Todavía no hay escenarios. Un escenario es un flujo de negocio de punta a punta (peticiones a la API, eventos que tienen que llegar y quién los procesa) que se ejecuta contra el sistema arrancado.<br><br>Crea uno con <b>+ Nuevo</b>, desde una cadena de eventos de las <b>Trazas</b> («Guardar como escenario») o con <code>stratum scenario new "Pedido pagado"</code>.`,
                    `No scenarios yet. A scenario is an end-to-end business flow (API requests, events that must arrive and who handles them) run against the running system.<br><br>Create one with <b>+ New</b>, from a chain of events in the <b>Traces</b> ("Save as a scenario") or with <code>stratum scenario new "Order paid"</code>.`)}</div>`;
                return;
            }
            for (const s of state.list) {
                const [cls, mark, label] = status(s);
                const item = h("div", "ss-item" + (s.id === state.selected ? " active" : ""));
                item.dataset.id = s.id;
                const count = (state.problems[s.id] ?? s.problems).length;
                item.innerHTML = `<span class="st ${cls}" title="${escape(label)}">${mark}</span>
                    <div><div class="n">${escape(s.name)}</div><div class="s">${s.steps} ${T("paso(s)", "step(s)")}${count ? ` · ${count} ${T("problema(s)", "problem(s)")}` : ""}</div></div>
                    <span class="dirty" title="${escape(T("Cambios sin guardar", "Unsaved changes"))}">${state.opened.has(s.id) && dirty(s.id) ? "●" : ""}</span>`;
                item.onclick = () => select(s.id);
                list.append(item);
            }
        };

        const renderNotices = (data) => {
            const items = [];
            if (data.identity && !data.scenariosClient) items.push(["", T(
                "El realm de Keycloak no tiene el cliente de los escenarios: regenera el AppHost (stratum aspire o «Aplicar» en el Studio) para poder usar \"as\" en las peticiones.",
                "The Keycloak realm doesn't have the scenarios' client: regenerate the AppHost (stratum aspire or \"Apply\" in the Studio) to use \"as\" in requests.")]);
            notices.innerHTML = items.map(([cls, text]) => `<div class="ss-notice ${cls}">${escape(text)}</div>`).join("");
            const users = (data.users || []).map(u => `<code>${escape(u)}</code>`).join(", ");
            hint.innerHTML = T(
                `Pasos: <code>request</code> ("POST orders /api/v1/orders", con <code>expect</code>, <code>response</code> y <code>capture</code>), <code>publish</code>, <code>event</code> (con <code>handledBy</code> y <code>within</code>), <code>noEvent</code> y <code>wait</code>. Variables: <code>{{orderId}}</code>, <code>{{$guid}}</code>, <code>{{$now}}</code>, <code>{{$run}}</code>. Ctrl+Espacio sugiere.${users ? ` Usuarios para <code>as</code>: ${users}.` : ""}`,
                `Steps: <code>request</code> ("POST orders /api/v1/orders", with <code>expect</code>, <code>response</code> and <code>capture</code>), <code>publish</code>, <code>event</code> (with <code>handledBy</code> and <code>within</code>), <code>noEvent</code> and <code>wait</code>. Variables: <code>{{orderId}}</code>, <code>{{$guid}}</code>, <code>{{$now}}</code>, <code>{{$run}}</code>. Ctrl+Space suggests.${users ? ` Users for <code>as</code>: ${users}.` : ""}`);
        };

        const renderHead = () => {
            const s = state.info[state.selected];
            head.innerHTML = "";
            body.hidden = !s;
            welcome.hidden = !!s;
            head.hidden = !s;
            if (!s) {
                welcome.innerHTML = state.list.length ? T("Elige un escenario de la lista.", "Pick a scenario from the list.") : T("Los escenarios aparecerán aquí.", "Scenarios show up here.");
                return;
            }
            head.innerHTML = `<span class="t">${escape(s.name)}</span><span class="f">${escape(s.file)}</span><span class="sp"></span>`;
            const run = h("button", "ss-b primary", "▶ " + T("Ejecutar", "Run"));
            run.disabled = state.running;
            run.onclick = () => runScenarios([s.id]);
            const save = h("button", "ss-b", T("Guardar", "Save"));
            save.title = "Ctrl+S";
            save.onclick = () => saveCurrent();
            const remove = h("button", "ss-b" + (state.confirmDelete ? " danger" : ""), state.confirmDelete ? T("¿Seguro? Borrar", "Sure? Delete") : T("Borrar", "Delete"));
            remove.disabled = state.running;
            remove.onclick = () => removeCurrent();
            head.append(run, save, remove);
        };

        const renderProblems = () => {
            const items = state.problems[state.selected] ?? state.info[state.selected]?.problems ?? [];
            problems.hidden = items.length === 0;
            problems.innerHTML = items.map(p => `<div>${p.step ? `${T("paso", "step")} ${p.step}: ` : ""}${escape(p.message)}</div>`).join("");
        };

        const renderResult = () => {
            const r = state.results[state.selected];
            result.hidden = !r;
            if (!r) return;
            const running = state.runningId === state.selected && !r.done;
            const cls = running ? "running" : r.ok ? "ok" : "failed";
            const label = running ? T("Ejecutándose…", "Running…") : r.ok ? T("✔ Pasa", "✔ Passes") : T("✕ Falla", "✕ Fails");
            result.innerHTML = `<div class="sum"><b class="${cls}">${label}</b>
                ${!running && r.durationMs !== undefined ? `<span>${seconds(r.durationMs)}</span>` : ""}
                ${r.startedAt ? `<span class="mono">${escape(new Date(r.startedAt).toLocaleTimeString())}</span>` : ""}
                ${r.traceId ? `<span class="mono" title="trace id">${escape(r.traceId)}</span><a data-traces="${escape(r.traceId)}">${T("Ver en Trazas", "Open in Traces")} ↗</a>` : ""}</div>
                ${(r.problems || []).map(p => `<div class="ss-step failed"><span class="st failed">✕</span><div><div class="ss-m">${p.step ? `${T("paso", "step")} ${p.step}: ` : ""}${escape(p.message)}</div></div><span></span></div>`).join("")}
                ${(r.steps || []).map(step => `<div class="ss-step ${step.status}">
                    <span class="st ${step.status === "skipped" ? "none" : step.status}">${MARK[step.status] || "·"}</span>
                    <div><div class="ss-ti">${step.number}. ${escape(step.title)}</div>
                    ${step.message ? `<div class="ss-m">${escape(step.message)}</div>` : ""}
                    ${step.details?.length ? `<pre>${escape(step.details.join("\n"))}</pre>` : ""}</div>
                    <span class="ss-ms">${step.status === "skipped" ? T("no se ejecuta", "not run") : step.status === "running" ? "…" : seconds(step.durationMs)}</span></div>`).join("")}`;
            result.querySelector("[data-traces]")?.addEventListener("click", (e) => {
                window.open("/traces?q=" + encodeURIComponent(e.currentTarget.dataset.traces), "stratum-traces");
            });
        };

        const renderAll = () => {
            runAll.disabled = state.running || state.list.length === 0;
            renderList(); renderHead(); renderProblems(); renderResult();
        };

        // ---------- Loading and editing
        const load = async () => {
            try {
                const data = await request("GET", "list");
                state.list = data.scenarios;
                state.info = Object.fromEntries(data.scenarios.map(s => [s.id, s]));
                for (const s of data.scenarios) if (!state.problems[s.id] || !state.opened.has(s.id)) state.problems[s.id] = s.problems;
                if (!state.running) state.running = data.running;
                renderNotices(data);
                if (Object.keys(state.results).length === 0) {
                    for (const r of await request("GET", "results")) state.results[r.id] = { ...r, done: true };
                }
                if (state.selected && !state.info[state.selected]) state.selected = null;
                if (!state.selected && state.list.length) state.selected = state.list[0].id;
                renderAll();
                if (state.selected) await show(state.selected);
            } catch (e) {
                notices.innerHTML = `<div class="ss-notice err">${escape(e.message)}</div>`;
            }
        };

        const show = async (id) => {
            const s = state.info[id];
            if (!s) return;
            if (state.monaco) {
                if (!state.opened.has(id)) {
                    const read = await request("GET", "read", { id });
                    state.opened.add(id);
                    window.stratumCode.open(editorId, id, s.file, read.text, "json", false, `file:///${s.file}`);
                } else {
                    window.stratumCode.open(editorId, id, s.file, "", "json", false);
                }
            } else {
                if (fallback?.dataset.id === id) return;
                if (fallback && fallback.value !== fallback.dataset.saved && !confirm(T("Hay cambios sin guardar: ¿descartarlos?", "There are unsaved changes: discard them?"))) {
                    state.selected = fallback.dataset.id; renderAll(); return;
                }
                const read = await request("GET", "read", { id });
                if (!fallback) {
                    fallback = h("textarea");
                    fallback.spellcheck = false;
                    fallback.addEventListener("input", () => changed(fallback.dataset.id));
                    fallback.addEventListener("keydown", (e) => {
                        if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "s") { e.preventDefault(); saveCurrent(); }
                    });
                    editorBox.append(fallback);
                }
                fallback.dataset.id = id;
                fallback.value = fallback.dataset.saved = read.text;
                state.opened.add(id);
            }
        };

        const select = async (id) => {
            if (id === state.selected) return;
            state.selected = id;
            state.confirmDelete = false;
            store.set("stratum.scenarios.selected", id);
            renderAll();
            await show(id);
        };

        let checking = null;
        const changed = (id) => {
            renderList();
            clearTimeout(checking);
            checking = setTimeout(async () => {
                const value = text(id);
                if (value === null) return;
                try {
                    const answer = await request("POST", "check", { id, text: value });
                    state.problems[id] = answer.problems;
                } catch (e) {
                    state.problems[id] = [{ step: null, message: e.message }];
                }
                if (id === state.selected) renderProblems();
                renderList();
            }, 600);
        };

        const saveCurrent = async () => {
            const id = state.selected;
            const value = id ? text(id) : null;
            if (value === null) return true;
            try {
                const answer = await request("POST", "save", { id, text: value });
                state.problems[id] = answer.problems;
                notices.querySelector(".ss-notice.err")?.remove();
                if (state.monaco) window.stratumCode.saved(editorId, id);
                else fallback.dataset.saved = value;
                const fresh = await request("GET", "list");
                state.list = fresh.scenarios;
                state.info = Object.fromEntries(fresh.scenarios.map(s => [s.id, s]));
                renderAll();
                return true;
            } catch (e) {
                const name = state.info[id]?.name ?? id;
                notices.innerHTML = `<div class="ss-notice err">${escape(T(`No se ha podido guardar «${name}»: `, `"${name}" couldn't be saved: `) + e.message)}</div>`;
                if (id === state.selected) { problems.hidden = false; problems.innerHTML = `<div class="err">${escape(e.message)}</div>`; }
                return false;
            }
        };

        const removeCurrent = async () => {
            const id = state.selected;
            if (!id) return;
            if (!state.confirmDelete) { state.confirmDelete = true; renderHead(); setTimeout(() => { if (state.confirmDelete) { state.confirmDelete = false; renderHead(); } }, 4000); return; }
            state.confirmDelete = false;
            try {
                await request("POST", "delete", { id });
                if (state.monaco && state.opened.has(id)) window.stratumCode.close(editorId, id);
                if (fallback?.dataset.id === id) { fallback.remove(); fallback = null; }
                state.opened.delete(id);
                delete state.results[id];
                state.selected = null;
                await load();
            } catch (e) {
                notices.innerHTML = `<div class="ss-notice err">${escape(e.message)}</div>`;
            }
        };

        const createScenario = async () => {
            const name = nameInput.value.trim();
            if (!name) { nameInput.focus(); return; }
            createButton.disabled = true;
            try {
                const made = await request("POST", "create", { name });
                nameInput.value = "";
                form.hidden = true;
                state.selected = made.id;
                store.set("stratum.scenarios.selected", made.id);
                await load();
            } catch (e) {
                notices.innerHTML = `<div class="ss-notice err">${escape(e.message)}</div>`;
            } finally {
                createButton.disabled = false;
            }
        };

        // ---------- Running (NDJSON: start, step, done, end)
        const runScenarios = async (ids) => {
            if (state.running) return;
            // What's on screen is what runs: the open scenarios with changes are saved first.
            for (const id of state.opened) {
                if (dirty(id) && (ids.length === 0 || ids.includes(id))) {
                    const before = state.selected;
                    state.selected = id;
                    const ok = await saveCurrent();
                    state.selected = before;
                    if (!ok) return;
                }
            }
            state.running = true;
            notices.querySelectorAll(".ss-notice.err").forEach(n => n.remove());
            renderAll();
            try {
                const response = await fetch(API + "run", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ ids }) });
                if (!response.ok) {
                    const answer = await response.json().catch(() => ({}));
                    throw new Error(answer.error || T(`El Studio respondió ${response.status}.`, `The Studio answered ${response.status}.`));
                }
                const reader = response.body.getReader();
                const decoder = new TextDecoder();
                let buffer = "";
                for (;;) {
                    const { value, done } = await reader.read();
                    if (done) break;
                    buffer += decoder.decode(value, { stream: true });
                    let line;
                    while ((line = buffer.indexOf("\n")) >= 0) {
                        const raw = buffer.slice(0, line).trim();
                        buffer = buffer.slice(line + 1);
                        if (raw) take(JSON.parse(raw));
                    }
                }
            } catch (e) {
                notices.innerHTML = `<div class="ss-notice err">${escape(e.message)}</div>`;
            } finally {
                state.running = false;
                state.runningId = null;
                if (!state.destroyed) renderAll();
            }
        };

        const take = (message) => {
            if (state.destroyed) return;
            if (message.type === "start") {
                state.runningId = message.id;
                state.results[message.id] = { id: message.id, name: message.name, steps: [], problems: [], startedAt: new Date().toISOString(), done: false };
            } else if (message.type === "step") {
                const r = state.results[message.id];
                if (!r) return;
                const i = r.steps.findIndex(s => s.number === message.step.number);
                if (i >= 0) r.steps[i] = message.step; else r.steps.push(message.step);
            } else if (message.type === "done") {
                state.results[message.id] = { ...message.result, done: true };
                state.runningId = null;
            }
            renderList();
            if (message.id === state.selected || message.type === "end") renderResult();
        };

        // ---------- Events
        newButton.onclick = () => { form.hidden = !form.hidden; if (!form.hidden) nameInput.focus(); };
        createButton.onclick = createScenario;
        nameInput.addEventListener("keydown", (e) => {
            if (e.key === "Enter") { e.preventDefault(); createScenario(); }
            if (e.key === "Escape") { form.hidden = true; }
        });
        runAll.onclick = () => runScenarios([]);
        reload.onclick = () => load();
        const onFocus = () => { if (!state.running) load(); };
        addEventListener("focus", onFocus);

        (async () => {
            state.monaco = await window.stratumCode.mount(editorId, host, {
                change: (id) => changed(id),
                save: () => saveCurrent(),
            });
            if (state.monaco && !schemaSet) await useSchema();
            if (state.destroyed) return;
            await load();
        })();

        return {
            el,
            get dirty() { return [...state.opened].some(id => dirty(id)); },
            destroy() {
                state.destroyed = true;
                removeEventListener("focus", onFocus);
                try { window.stratumCode?.dispose(editorId); } catch { }
            },
            run: runScenarios,
            select,
        };
    };

    // ---------- Mounting: every <div data-stratum-scenarios> of the page (Blazor may replace it when it connects).
    const apps = new Set();
    const scan = () => {
        for (const app of [...apps]) if (!app.el.isConnected) { app.destroy(); apps.delete(app); }
        document.querySelectorAll("[data-stratum-scenarios]").forEach(el => {
            if (el.__stratumScenarios && apps.has(el.__stratumScenarios)) return;
            if (!window.stratumCode) return;
            el.__stratumScenarios = create(el); apps.add(el.__stratumScenarios);
        });
    };
    let scanning = false;
    new MutationObserver(() => { if (scanning) return; scanning = true; requestAnimationFrame(() => { scanning = false; scan(); }); })
        .observe(document.documentElement, { childList: true, subtree: true });
    if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", scan); else scan();
    addEventListener("beforeunload", (e) => { if ([...apps].some(a => a.el.isConnected && a.dirty)) { e.preventDefault(); e.returnValue = ""; } });
    window.stratumScenarios = { apps: () => [...apps], scan };
})();
