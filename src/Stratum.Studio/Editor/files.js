// The explorer of "Your code" (Components/Shared/UserCodeEditor.razor renders an empty <div data-stratum-files>):
// a Visual Studio-like tree of the folder (projects, folders, files; Stratum's *.g.cs nested under their half), tabs
// over one editor (Monaco: App.razor, stratumCode), context menus, keyboard, and the build's errors. Plain DOM talking
// to /_studio/files (Editor/FilesApi.cs): it works the same before and after Blazor connects.
(() => {
    if (window.stratumFiles) return;
    const english = () => document.documentElement.lang === "en";
    const T = (es, en) => english() ? en : es;
    const API = "/_studio/files/";
    const escape = (text) => String(text ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
    const h = (tag, cls, html) => { const e = document.createElement(tag); if (cls) e.className = cls; if (html !== undefined) e.innerHTML = html; return e; };
    const normalize = (text) => String(text ?? "").replace(/\r\n/g, "\n");
    const dirname = (path) => path.includes("/") ? path.slice(0, path.lastIndexOf("/")) : "";
    const basename = (path) => path.slice(path.lastIndexOf("/") + 1);
    const join = (folder, name) => folder ? folder + "/" + name : name;
    const byName = (a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: "base", numeric: true });
    const store = {
        get(area, key, fallback) { try { const v = area.getItem(key); return v === null ? fallback : JSON.parse(v); } catch { return fallback; } },
        set(area, key, value) { try { if (value === undefined) area.removeItem(key); else area.setItem(key, JSON.stringify(value)); } catch { } },
    };

    // ---------- Requests
    const request = async (method, op, data) => {
        let url = API + op, body;
        if (method === "GET") url += "?" + new URLSearchParams(data).toString();
        else body = JSON.stringify(data);
        const response = await fetch(url, { method, headers: body ? { "Content-Type": "application/json" } : undefined, body });
        if (response.status === 204) return null;
        const result = await response.json().catch(() => ({}));
        if (!response.ok) throw new Error(result.error || T(`El Studio respondió ${response.status}.`, `The Studio answered ${response.status}.`));
        return result;
    };

    // ---------- Icons
    const svg = (body, size = 16, extra = "") => `<svg width="${size}" height="${size}" viewBox="0 0 16 16" aria-hidden="true" ${extra}>${body}</svg>`;
    const ICON = {
        folder: svg('<path d="M1.5 3.5h4.2l1.4 1.5h7.4v8.5h-13z" fill="#C9A15A" stroke="#E2BE77" stroke-width=".8"/>'),
        open: svg('<path d="M1.5 3.5h4.2l1.4 1.5h6.4v2H4.2l-2.7 6.5z" fill="#C9A15A"/><path d="M4.2 7h11l-2.6 6.5H1.5z" fill="#E2BE77"/>'),
        root: svg('<rect x="1.5" y="2.5" width="13" height="11" rx="2" fill="none" stroke="#8B93A7" stroke-width="1.2"/><path d="M1.5 5.5h13" stroke="#8B93A7" stroke-width="1.2"/>'),
        project: svg('<rect x="1.5" y="1.5" width="13" height="13" rx="2.5" fill="#3B2A57" stroke="#A47FE0" stroke-width="1.1"/><text x="8" y="11" text-anchor="middle" font-size="7" font-weight="700" fill="#D9C7FF" font-family="Segoe UI,Arial">C#</text>'),
        lock: svg('<rect x="3.5" y="7" width="9" height="7" rx="1.5" fill="currentColor"/><path d="M5.5 7V5a2.5 2.5 0 0 1 5 0v2" fill="none" stroke="currentColor" stroke-width="1.4"/>', 11),
        chevron: svg('<path d="M6 4l4 4-4 4" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/>', 12),
        newFile: svg('<path d="M3.5 1.5h6l3 3v10h-9z" fill="none" stroke="currentColor" stroke-width="1.2"/><path d="M9.5 1.5v3h3M8 7v5M5.5 9.5h5" fill="none" stroke="currentColor" stroke-width="1.2"/>'),
        newFolder: svg('<path d="M1.5 3.5h4.2l1.4 1.5h7.4v8.5h-13z" fill="none" stroke="currentColor" stroke-width="1.2"/><path d="M8 7.2v4.6M5.7 9.5h4.6" stroke="currentColor" stroke-width="1.2"/>'),
        build: svg('<path d="M9.5 2.5l4 4-1.5 1.5-1-1-5.5 5.5a1.4 1.4 0 0 1-2-2L9 5l-1-1z" fill="none" stroke="currentColor" stroke-width="1.2" stroke-linejoin="round"/>'),
        test: svg('<path d="M6 1.5h4M7 1.5v4.5l-4 7.2a1 1 0 0 0 .9 1.3h8.2a1 1 0 0 0 .9-1.3L9 6V1.5" fill="none" stroke="currentColor" stroke-width="1.2" stroke-linejoin="round"/>'),
        refresh: svg('<path d="M13 8a5 5 0 1 1-1.5-3.6M13 2.5v3h-3" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linecap="round"/>'),
        collapse: svg('<rect x="2.5" y="2.5" width="11" height="11" rx="1.5" fill="none" stroke="currentColor" stroke-width="1.2"/><path d="M5.5 8h5" stroke="currentColor" stroke-width="1.3"/>'),
        generated: svg('<path d="M3.5 1.5h6l3 3v10h-9z" fill="none" stroke="currentColor" stroke-width="1.2"/><path d="M6 8.5l-1.5 1.5L6 11.5M10 8.5l1.5 1.5L10 11.5" fill="none" stroke="currentColor" stroke-width="1.1"/>'),
        more: svg('<circle cx="3.5" cy="8" r="1.2" fill="currentColor"/><circle cx="8" cy="8" r="1.2" fill="currentColor"/><circle cx="12.5" cy="8" r="1.2" fill="currentColor"/>', 14),
        ide: svg('<path d="M9 2.5h4.5V7M13.5 2.5L7.5 8.5M11.5 9.5v4h-9v-9h4" fill="none" stroke="currentColor" stroke-width="1.2" stroke-linecap="round"/>'),
        save: svg('<path d="M2.5 2.5h9l2 2v9h-11z" fill="none" stroke="currentColor" stroke-width="1.2"/><path d="M5 2.5v3.5h5V2.5M5 13.5V9.5h6v4" fill="none" stroke="currentColor" stroke-width="1.2"/>'),
        error: svg('<circle cx="8" cy="8" r="6" fill="#E5484D"/><path d="M5.8 5.8l4.4 4.4M10.2 5.8l-4.4 4.4" stroke="#fff" stroke-width="1.4"/>', 13),
        warning: svg('<path d="M8 2l6.5 11.5h-13z" fill="#E8A33D"/><path d="M8 6.5v3.5" stroke="#1a1a1a" stroke-width="1.4"/><circle cx="8" cy="11.8" r=".8" fill="#1a1a1a"/>', 13),
    };
    // Each type of file, like VS Code's: a short colored mark.
    const TYPES = [
        [/\.cs$/i, "C#", "#7FC67F"], [/\.(csproj|props|targets|slnx?|xml|config)$/i, "<>", "#E37933"], [/\.json$/i, "{}", "#CBCB41"],
        [/\.http$/i, "⇄", "#E06C75"], [/\.md$/i, "M↓", "#519ABA"], [/\.ya?ml$/i, "Y", "#A074C4"], [/\.(razor|cshtml)$/i, "@", "#9B6FD6"],
        [/\.html?$/i, "<>", "#E44D26"], [/\.css$/i, "#", "#42A5F5"], [/\.js$/i, "JS", "#E8D44D"], [/\.sql$/i, "DB", "#D8D8D8"],
        [/\.(sh|ps1)$/i, ">_", "#4EAA25"], [/(^|\/)Dockerfile$/i, "D", "#2496ED"], [/\.(png|jpe?g|gif|svg|ico|webp)$/i, "▣", "#A074C4"],
        [/\.(gitignore|dockerignore|editorconfig)$/i, "•", "#8B93A7"],
    ];
    const typeMark = (name) => {
        const [, mark, color] = TYPES.find(([re]) => re.test(name)) || [null, "≡", "#8B93A7"];
        return `<span class="sf-ft" style="color:${color}" aria-hidden="true">${escape(mark)}</span>`;
    };
    const language = (name) => {
        const ext = (name.match(/\.[^.]+$/) || [""])[0].toLowerCase();
        return ({ ".cs": "csharp", ".json": "json", ".yml": "yaml", ".yaml": "yaml", ".xml": "xml", ".csproj": "xml", ".props": "xml", ".targets": "xml",
            ".slnx": "xml", ".config": "xml", ".md": "markdown", ".razor": "razor", ".cshtml": "razor", ".html": "html", ".htm": "html", ".css": "css",
            ".js": "javascript", ".sql": "sql", ".ps1": "powershell", ".sh": "shell" })[ext] || (/^Dockerfile$/i.test(name) ? "dockerfile" : "plaintext");
    };
    const TEMPLATES = () => [
        { id: "Class", label: T("Clase", "Class"), name: "MyClass.cs", note: T("Una clase de C#", "A C# class") },
        { id: "Interface", label: T("Interfaz", "Interface"), name: "IMyService.cs", note: T("Un contrato (interface)", "A contract (interface)") },
        { id: "Record", label: "Record", name: "MyRecord.cs", note: T("Datos inmutables", "Immutable data") },
        { id: "Enum", label: "Enum", name: "MyKind.cs", note: T("Una lista de valores", "A list of values") },
        { id: "Handler", label: T("Handler de evento", "Event handler"), name: "MyEventHandler.cs", note: T("Lo que hace el servicio al recibir un evento (Stratum.Messaging)", "What the service does when an event arrives (Stratum.Messaging)") },
        { id: "Endpoints", label: "Endpoints", name: "MyEndpoints.cs", note: T("Un grupo de endpoints (minimal API)", "A group of endpoints (minimal API)") },
        { id: "Http", label: T("Peticiones .http", ".http requests"), name: "requests.http", note: T("Para probar la API desde el IDE", "To try the API from the IDE") },
        { id: "Json", label: "JSON", name: "settings.json", note: T("Un archivo JSON", "A JSON file") },
        { id: "Empty", label: T("Archivo vacío", "Empty file"), name: "notes.md", note: T("Cualquier extensión de texto", "Any text extension") },
    ];

    // ---------- Styles (the Studio's colours: App.razor)
    const CSS = `
.sf [hidden] { display: none !important; }
.sf { --sf-tree: 300px; display: grid; grid-template-columns: var(--sf-tree) 5px minmax(0, 1fr); min-height: 480px; border: 1px solid var(--line); border-radius: 10px; overflow: hidden; background: #0F131A; position: relative; }
.sf-side { display: flex; flex-direction: column; min-width: 0; min-height: 0; background: var(--bar); }
.sf-head { display: flex; align-items: center; gap: 2px; padding: 6px 6px 6px 12px; border-bottom: 1px solid var(--line); }
.sf-head b { flex: 1; font-size: 11px; letter-spacing: .08em; text-transform: uppercase; color: var(--muted); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.sf-tb { width: 28px; height: 28px; display: inline-flex; align-items: center; justify-content: center; border: 0; border-radius: 6px; background: transparent; color: var(--text-2); cursor: pointer; }
.sf-tb:hover { background: var(--panel); color: var(--text); }
.sf-tb[aria-pressed="true"] { background: var(--accent-bg); color: var(--accent); }
.sf-tb:disabled { opacity: .4; cursor: default; }
.sf-tb.busy svg { animation: sf-spin 1s linear infinite; }
@keyframes sf-spin { to { transform: rotate(360deg); } }
.sf-filter { margin: 8px 8px 4px; }
.sf-filter input { width: 100%; min-height: 30px; padding: 4px 10px; border-radius: 6px; border: 1px solid var(--line-2); background: var(--panel); color: var(--text); font: inherit; font-size: 12.5px; }
.sf-filter input:focus { outline: 2px solid var(--accent); outline-offset: 0; }
.sf-tree { flex: 1; overflow: auto; padding: 4px 0 12px; outline: none; }
.sf-row { position: relative; display: flex; align-items: center; gap: 5px; height: 24px; padding: 0 6px 0 calc(6px + var(--d) * 14px); font-size: 13px; color: var(--text-2); cursor: pointer; white-space: nowrap; user-select: none; }
.sf-row:hover { background: #1A2030; }
.sf-row.sel { background: #1F2A40; color: var(--text); }
.sf-tree:focus-within .sf-row.sel { background: #24365A; box-shadow: inset 0 0 0 1px #3D5A94; }
.sf-row:focus { outline: none; }
.sf-chev { width: 14px; flex: 0 0 14px; display: inline-flex; justify-content: center; color: var(--muted); transition: transform .12s; }
.sf-row[aria-expanded="true"] > .sf-chev { transform: rotate(90deg); }
.sf-chev.none { visibility: hidden; }
.sf-row svg, .sf-ft { flex: 0 0 auto; }
.sf-ft { width: 16px; font: 700 9px/16px var(--mono); text-align: center; letter-spacing: -.04em; }
.sf-name { overflow: hidden; text-overflow: ellipsis; }
.sf-name mark { background: #4A3B0F; color: #FFE08A; border-radius: 2px; }
.sf-gen .sf-name, .sf-other .sf-name { color: var(--muted); }
.sf-gen .sf-name { font-style: italic; }
.sf-lock { color: var(--muted); display: inline-flex; }
.sf-dot { color: var(--warn); font-size: 11px; }
.sf-badge { margin-left: auto; display: inline-flex; gap: 4px; }
.sf-badge span { min-width: 16px; height: 16px; padding: 0 5px; border-radius: 8px; font: 600 10.5px/16px var(--mono); text-align: center; }
.sf-badge .e { background: #5A1D22; color: #FFB4B8; }
.sf-badge .w { background: #4A3510; color: #F7C873; }
.sf-more { opacity: 0; width: 22px; height: 20px; flex: 0 0 auto; border: 0; border-radius: 4px; background: transparent; color: var(--text-2); cursor: pointer; display: inline-flex; align-items: center; justify-content: center; }
.sf-badge + .sf-more { margin-left: 2px; }
.sf-name + .sf-more, .sf-lock + .sf-more, .sf-dot + .sf-more { margin-left: auto; }
.sf-row:hover .sf-more, .sf-row.sel .sf-more { opacity: 1; }
.sf-more:hover { background: var(--panel-2); }
.sf-edit { flex: 1; min-width: 60px; height: 20px; padding: 0 4px; font: 13px inherit; border: 1px solid var(--accent); border-radius: 3px; background: #0B0E13; color: var(--text); outline: none; }
.sf-empty-tree { padding: 12px 14px; font-size: 12.5px; color: var(--muted); }
.sf-split { cursor: col-resize; background: var(--line); opacity: .6; }
.sf-split:hover, .sf-split.drag { background: var(--accent); opacity: 1; }
.sf-main { display: flex; flex-direction: column; min-width: 0; min-height: 0; }
.sf-tabs { display: flex; min-height: 35px; overflow-x: auto; overflow-y: hidden; background: var(--bar); border-bottom: 1px solid var(--line); scrollbar-width: thin; }
.sf-tab { display: flex; align-items: center; gap: 6px; max-width: 240px; padding: 0 6px 0 12px; border-right: 1px solid var(--line); font-size: 12.5px; color: var(--muted); cursor: pointer; white-space: nowrap; user-select: none; position: relative; }
.sf-tab:hover { color: var(--text-2); background: #151A24; }
.sf-tab.active { background: #131821; color: var(--text); }
.sf-tab.active::after { content: ""; position: absolute; left: 0; right: 0; top: 0; height: 2px; background: var(--accent); }
.sf-tab.preview .sf-tname { font-style: italic; }
.sf-tab .sf-tname { overflow: hidden; text-overflow: ellipsis; }
.sf-tab small { color: var(--muted); font-size: 11px; }
.sf-x { width: 20px; height: 20px; border: 0; border-radius: 4px; background: transparent; color: inherit; cursor: pointer; font-size: 15px; line-height: 1; display: inline-flex; align-items: center; justify-content: center; }
.sf-x:hover { background: var(--panel-2); }
.sf-tab.dirty:not(:hover) .sf-x { font-size: 0; }
.sf-tab.dirty:not(:hover) .sf-x::before { content: "●"; font-size: 12px; color: var(--warn); }
.sf-tab:not(.active):not(.dirty):not(:hover) .sf-x { visibility: hidden; }
.sf-bar { display: flex; align-items: center; gap: 8px; min-height: 38px; padding: 4px 10px; border-bottom: 1px solid var(--line); background: #131821; flex-wrap: wrap; }
.sf-crumbs { flex: 1; min-width: 160px; font: 12px var(--mono); color: var(--muted); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.sf-crumbs b { color: var(--text); font-weight: 600; }
.sf-tag { font-size: 11.5px; padding: 2px 8px; border-radius: 999px; border: 1px solid var(--line-2); color: var(--muted); white-space: nowrap; display: inline-flex; gap: 5px; align-items: center; }
.sf-tag.warn { border-color: #78350F; color: #FDE68A; }
.sf-bar .btn { min-height: 28px; padding: 0 10px; font-size: 12.5px; border-radius: 6px; gap: 6px; }
.sf-editor { flex: 1; min-height: 200px; position: relative; background: #131821; }
.sf-host { position: absolute; inset: 0; }
.sf-editor textarea.code-editor { position: absolute; inset: 0; width: 100%; height: 100%; min-height: 0; border: 0; border-radius: 0; resize: none; }
.sf-welcome { position: absolute; inset: 0; display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 10px; color: var(--muted); font-size: 13px; text-align: center; padding: 24px; }
.sf-welcome b { color: var(--text-2); font-size: 15px; }
.sf-welcome kbd, .sf-menu kbd { font: 11px var(--mono); padding: 1px 6px; border: 1px solid var(--line-2); border-radius: 4px; color: var(--text-2); }
.sf-problems { border-top: 1px solid var(--line); background: var(--bar); display: flex; flex-direction: column; min-height: 0; }
.sf-phead { display: flex; align-items: center; gap: 10px; min-height: 30px; padding: 0 10px; font-size: 12px; color: var(--text-2); }
.sf-phead > button.sf-ptoggle { display: inline-flex; align-items: center; gap: 8px; border: 0; background: none; color: inherit; font: inherit; cursor: pointer; padding: 4px 0; }
.sf-phead .sf-chev { transform: none; }
.sf-problems.open .sf-phead .sf-chev { transform: rotate(90deg); }
.sf-count { display: inline-flex; align-items: center; gap: 4px; }
.sf-phead .seg { margin-left: auto; display: inline-flex; border: 1px solid var(--line-2); border-radius: 6px; overflow: hidden; }
.sf-phead .seg button { border: 0; background: transparent; color: var(--muted); font: inherit; font-size: 11.5px; padding: 2px 10px; cursor: pointer; }
.sf-phead .seg button[aria-pressed="true"] { background: var(--panel-2); color: var(--text); }
.sf-plist { max-height: 180px; overflow: auto; border-top: 1px solid var(--line); }
.sf-problems:not(.open) .sf-plist, .sf-problems:not(.open) .seg { display: none; }
.sf-prow { display: grid; grid-template-columns: 16px 64px minmax(0, 1fr) auto; gap: 8px; align-items: start; width: 100%; padding: 4px 10px; border: 0; background: transparent; color: var(--text-2); font: 12px/1.45 inherit; text-align: left; cursor: pointer; }
.sf-prow:hover { background: #1A2030; }
.sf-prow .code { font-family: var(--mono); color: var(--muted); }
.sf-prow .where { font-family: var(--mono); color: var(--muted); white-space: nowrap; }
.sf-prow { user-select: text; }
.sf-prow:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
.sf-notice { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding: 6px 12px; font-size: 12.5px; color: #F7C873; background: #2B2212; border-bottom: 1px solid #5C4718; }
.sf-notice .btn { min-height: 28px; padding: 2px 12px; white-space: nowrap; }
.sf-foot .cs { color: #F7C873; }
.sf-pnone { padding: 8px 12px; color: var(--muted); font-size: 12px; }
.sf-foot { display: flex; gap: 14px; align-items: center; min-height: 24px; padding: 0 10px; border-top: 1px solid var(--line); background: var(--bar); font-size: 11.5px; color: var(--muted); overflow: hidden; white-space: nowrap; }
.sf-foot .tip { overflow: hidden; text-overflow: ellipsis; flex: 1; }
.sf-menu { position: fixed; z-index: 80; min-width: 220px; padding: 4px; border: 1px solid var(--line-2); border-radius: 8px; background: #1A1F2B; box-shadow: 0 12px 32px rgba(0,0,0,.5); }
.sf-menu button { display: flex; align-items: center; gap: 10px; width: 100%; min-height: 28px; padding: 0 10px; border: 0; border-radius: 5px; background: transparent; color: var(--text-2); font: 13px inherit; text-align: left; cursor: pointer; }
.sf-menu button:hover, .sf-menu button:focus { background: #24365A; color: var(--text); outline: none; }
.sf-menu button:disabled { opacity: .4; cursor: default; background: transparent; }
.sf-menu button.danger { color: #FFB4B8; }
.sf-menu button span.l { flex: 1; }
.sf-menu button .i { width: 16px; display: inline-flex; justify-content: center; color: var(--muted); }
.sf-menu hr { border: 0; border-top: 1px solid var(--line); margin: 4px 6px; }
.sf-toasts { position: absolute; right: 14px; top: 84px; z-index: 5; display: flex; flex-direction: column; gap: 8px; max-width: min(460px, 70%); pointer-events: none; }
.sf-toasts .msg { pointer-events: auto; box-shadow: 0 8px 24px rgba(0,0,0,.4); background: #161B25; }
.sf-tpl { display: grid; grid-template-columns: repeat(auto-fill, minmax(150px, 1fr)); gap: 6px; }
.sf-tpl label { display: flex; flex-direction: column; gap: 2px; padding: 8px 10px; border: 1px solid var(--line-2); border-radius: 8px; cursor: pointer; font-size: 13px; }
.sf-tpl label small { color: var(--muted); font-size: 11.5px; line-height: 1.35; }
.sf-tpl input { position: absolute; opacity: 0; pointer-events: none; }
.sf-tpl label:has(input:checked) { border-color: var(--accent); background: var(--accent-bg); }
.sf-tpl label:has(input:focus-visible) { outline: 2px solid var(--accent); }
.sf-dlg-field { display: flex; flex-direction: column; gap: 6px; font-size: 13px; }
.sf-dlg-field input { min-height: 36px; font-family: var(--mono); }
.sf-preview { margin: 0; padding: 8px 10px; max-height: 140px; overflow: auto; border: 1px solid var(--line); border-radius: 8px; background: #0B0E13; font: 11.5px/1.5 var(--mono); color: var(--text-2); white-space: pre; }
.sf-danger { background: #7F1D1D !important; border-color: #B91C1C !important; color: #FFE4E6 !important; }
@media (max-width: 760px) { .sf { grid-template-columns: 1fr; } .sf-split { display: none; } .sf-side { max-height: 40vh; } }
`;
    const ensureStyles = () => {
        if (document.getElementById("stratum-files-css")) return;
        const style = h("style"); style.id = "stratum-files-css"; style.textContent = CSS;
        document.head.appendChild(style);
    };

    // ---------- Menus and dialogs (shared by every explorer on the page)
    let openMenu = null;
    const closeMenu = () => { if (openMenu) { openMenu.remove(); openMenu.restore?.focus?.(); openMenu = null; } };
    const menu = (x, y, items, restore) => {
        closeMenu();
        const box = h("div", "sf-menu"); box.setAttribute("role", "menu"); box.restore = restore;
        items.filter(Boolean).forEach(item => {
            if (item === "-") { box.appendChild(h("hr")); return; }
            const b = h("button", item.danger ? "danger" : "", `<span class="i">${item.icon || ""}</span><span class="l">${escape(item.label)}</span>${item.key ? `<kbd>${escape(item.key)}</kbd>` : ""}`);
            b.type = "button"; b.setAttribute("role", "menuitem"); b.disabled = !!item.disabled;
            b.onclick = () => { closeMenu(); item.action(); };
            box.appendChild(b);
        });
        while (box.lastChild?.tagName === "HR") box.lastChild.remove();
        document.body.appendChild(box);
        const r = box.getBoundingClientRect();
        box.style.left = Math.max(4, Math.min(x, innerWidth - r.width - 6)) + "px";
        box.style.top = Math.max(4, Math.min(y, innerHeight - r.height - 6)) + "px";
        box.addEventListener("keydown", (e) => {
            const all = [...box.querySelectorAll("button:not(:disabled)")], i = all.indexOf(document.activeElement);
            if (e.key === "ArrowDown") { e.preventDefault(); all[(i + 1) % all.length]?.focus(); }
            else if (e.key === "ArrowUp") { e.preventDefault(); all[(i - 1 + all.length) % all.length]?.focus(); }
            else if (e.key === "Home") { e.preventDefault(); all[0]?.focus(); }
            else if (e.key === "End") { e.preventDefault(); all[all.length - 1]?.focus(); }
            else if (e.key === "Escape" || e.key === "Tab") { e.preventDefault(); e.stopPropagation(); closeMenu(); }
        });
        box.querySelector("button:not(:disabled)")?.focus();
        openMenu = box;
    };
    document.addEventListener("pointerdown", (e) => { if (openMenu && !openMenu.contains(e.target)) closeMenu(); }, true);
    window.addEventListener("blur", closeMenu);
    window.addEventListener("resize", closeMenu);

    // A dialog like the Studio's (Components/Shared/Modal.razor: drag, Esc). Resolves with the button's value, or null.
    const dialog = ({ title, subtitle, body, buttons, width = 520, init }) => new Promise((resolve) => {
        const backdrop = h("div", "modal-backdrop");
        const box = h("div", "modal"); box.setAttribute("role", "dialog"); box.setAttribute("aria-modal", "true");
        box.style.width = `min(${width}px, calc(100vw - 32px))`;
        const id = "sfd-" + Math.random().toString(36).slice(2, 8);
        box.setAttribute("aria-labelledby", id);
        const head = h("header", "modal-head"); head.dataset.drag = "";
        head.innerHTML = `<div class="stack" style="gap:2px"><h2 id="${id}">${escape(title)}</h2>${subtitle ? `<span class="hint">${escape(subtitle)}</span>` : ""}</div>`;
        const close = h("button", "icon-btn edit", "×"); close.type = "button"; close.dataset.close = ""; close.setAttribute("aria-label", T("Cerrar", "Close"));
        head.appendChild(close);
        const content = h("div", "modal-body stack");
        if (typeof body === "string") content.innerHTML = body; else if (body) content.appendChild(body);
        const error = h("div", "msg err"); error.setAttribute("role", "alert"); error.style.margin = "0 20px"; error.hidden = true;
        const foot = h("footer", "modal-foot"); foot.appendChild(h("span", "hint"));
        let done = false;
        const finish = (value) => { if (done) return; done = true; backdrop.remove(); document.removeEventListener("keydown", trap, true); resolve(value); };
        const controls = { box, error: (text) => { error.textContent = text || ""; error.hidden = !text; }, finish, busy: (on) => foot.querySelectorAll("button").forEach(b => b.disabled = on) };
        (buttons || [{ label: T("Aceptar", "OK"), value: true, primary: true }]).forEach(spec => {
            const b = h("button", "btn" + (spec.primary ? " btn-primary" : "") + (spec.danger ? " sf-danger" : ""), escape(spec.label));
            b.type = "button";
            if (spec.primary) b.dataset.primary = "";
            b.onclick = async () => {
                if (spec.value === null) { finish(null); return; }
                if (spec.validate) { controls.busy(true); try { const ok = await spec.validate(controls); if (ok === false) return; } finally { if (!done) controls.busy(false); } }
                finish(spec.value);
            };
            foot.appendChild(b);
        });
        close.onclick = () => finish(null);
        box.append(head, content, error, foot);
        backdrop.appendChild(box);
        backdrop.addEventListener("pointerdown", (e) => { if (e.target === backdrop) finish(null); });
        const trap = (e) => {
            if (!backdrop.isConnected) return;
            if (e.key === "Enter" && !e.shiftKey && e.target.closest?.(".modal") === box && e.target.tagName !== "TEXTAREA" && e.target.tagName !== "BUTTON") {
                e.preventDefault(); foot.querySelector("[data-primary]")?.click();
            } else if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); finish(null); }
        };
        document.addEventListener("keydown", trap, true);
        document.body.appendChild(backdrop);
        init?.(controls);
        // After the Studio's own focus of a new dialog's first field (App.razor), so this one wins.
        setTimeout(() => { (box.querySelector("[data-autofocus]") || box.querySelector("input:not([disabled])") || foot.querySelector("[data-primary]"))?.focus(); init?.after?.(); }, 30);
    });

    // ---------- One explorer
    let counter = 0;
    const create = (el) => {
        ensureStyles();
        const root = el.dataset.root;
        const sep = root.includes("\\") ? "\\" : "/";
        const key = "stratum.files:" + root;
        const editorId = "sf" + (++counter) + Math.random().toString(36).slice(2, 6);
        const saved = store.get(sessionStorage, key, {});
        const state = {
            data: { folders: [], files: [] }, nodes: new Map(), loaded: false,
            expanded: new Set(saved.expanded || ["", "src"]), selected: saved.selected ?? null,
            showGenerated: store.get(localStorage, "stratum.files.generated", false), filter: "",
            tabs: [], active: null, docs: new Map(),
            build: { issues: new Map(), loose: [], at: null, kind: null, failures: [], busy: false },
            live: new Map(), editedSinceBuild: new Set(),
            monaco: null, code: null, problemsOpen: store.get(localStorage, "stratum.files.problems", false), problemsAll: false,
            cursor: null, editing: null, destroyed: false,
        };
        const full = (file) => root + sep + file.replace(/\//g, sep);

        // ---------- Layout
        el.innerHTML = "";
        el.classList.add("sf");
        el.style.setProperty("--sf-tree", store.get(localStorage, "stratum.files.width", 300) + "px");
        const side = h("section", "sf-side"); side.setAttribute("aria-label", T("Explorador", "Explorer"));
        const head = h("div", "sf-head");
        head.appendChild(h("b", null, escape(T("Explorador", "Explorer"))));
        const tool = (icon, label, action, extra) => {
            const b = h("button", "sf-tb", icon); b.type = "button"; b.title = label; b.setAttribute("aria-label", label);
            b.onclick = action; if (extra) extra(b); head.appendChild(b); return b;
        };
        tool(ICON.newFile, T("Archivo nuevo… (en la carpeta elegida)", "New file… (in the chosen folder)"), () => newFile(targetFolder()));
        tool(ICON.newFolder, T("Carpeta nueva", "New folder"), () => newFolder(targetFolder()));
        const buildButton = tool(ICON.build, T("Compilar (guarda antes lo que tengas sin guardar)", "Build (saves what isn't saved first)"), () => build({}));
        tool(ICON.refresh, T("Actualizar", "Refresh"), () => refresh(true));
        tool(ICON.collapse, T("Contraer todo", "Collapse all"), () => { state.expanded = new Set([""]); persist(); renderTree(); });
        const generatedButton = tool(ICON.generated, T("Mostrar los archivos de Stratum (*.g.cs)", "Show Stratum's files (*.g.cs)"), () => {
            state.showGenerated = !state.showGenerated; store.set(localStorage, "stratum.files.generated", state.showGenerated);
            generatedButton.setAttribute("aria-pressed", String(state.showGenerated)); renderTree();
        }, (b) => b.setAttribute("aria-pressed", String(state.showGenerated)));
        const filterBox = h("div", "sf-filter");
        const filter = h("input"); filter.type = "search"; filter.placeholder = T("Buscar archivos (p. ej. Endpoints)", "Search files (e.g. Endpoints)");
        filter.setAttribute("aria-label", T("Buscar archivos", "Search files"));
        filterBox.appendChild(filter);
        const tree = h("div", "sf-tree"); tree.setAttribute("role", "tree"); tree.setAttribute("aria-label", T("Archivos", "Files"));
        side.append(head, filterBox, tree);

        const split = h("div", "sf-split"); split.setAttribute("role", "separator"); split.setAttribute("aria-orientation", "vertical");
        const main = h("section", "sf-main"); main.setAttribute("aria-label", T("Editor", "Editor"));
        const tabs = h("div", "sf-tabs"); tabs.setAttribute("role", "tablist"); tabs.setAttribute("aria-label", T("Archivos abiertos", "Open files"));
        const bar = h("div", "sf-bar");
        const editor = h("div", "sf-editor");
        const host = h("div", "sf-host");
        const plain = h("textarea", "code-editor"); plain.spellcheck = false; plain.hidden = true; plain.setAttribute("autocomplete", "off");
        const welcome = h("div", "sf-welcome");
        editor.append(host, plain, welcome);
        const notice = h("div", "sf-notice"); notice.setAttribute("role", "status"); notice.hidden = true;
        const problems = h("div", "sf-problems" + (state.problemsOpen ? " open" : ""));
        const foot = h("div", "sf-foot");
        main.append(tabs, bar, notice, editor, problems, foot);
        const toasts = h("div", "sf-toasts");
        el.append(side, split, main, toasts);

        const fit = () => {
            if (state.destroyed) return;
            const top = el.getBoundingClientRect().top + scrollY;
            // data-fill (the floating code window): down to the bottom of the window, without a margin.
            el.style.height = (el.dataset.fill ? Math.max(280, innerHeight - top) : Math.max(480, innerHeight - top - 24)) + "px";
        };
        fit();

        split.addEventListener("pointerdown", (e) => {
            e.preventDefault(); split.classList.add("drag");
            const start = e.clientX, width = side.getBoundingClientRect().width;
            const move = (ev) => el.style.setProperty("--sf-tree", Math.max(200, Math.min(640, width + ev.clientX - start)) + "px");
            const up = () => {
                split.classList.remove("drag"); removeEventListener("pointermove", move); removeEventListener("pointerup", up);
                store.set(localStorage, "stratum.files.width", Math.round(side.getBoundingClientRect().width));
            };
            addEventListener("pointermove", move); addEventListener("pointerup", up);
        });

        // ---------- Messages
        const toast = (text, kind = "ok", ms) => {
            const t = h("div", "msg " + kind); t.setAttribute("role", kind === "err" ? "alert" : "status"); t.textContent = text;
            toasts.appendChild(t);
            setTimeout(() => t.remove(), ms ?? (kind === "err" ? 9000 : 4000));
            while (toasts.children.length > 3) toasts.firstChild.remove();
        };
        const persist = () => store.set(sessionStorage, key, {
            expanded: [...state.expanded], selected: state.selected, active: state.active,
            tabs: state.tabs.map(t => ({ file: t.file, pinned: t.pinned })),
        });

        // ---------- The tree: projects (a folder with a .csproj), folders, files; *.g.cs under their half.
        const buildNodes = () => {
            const nodes = new Map();
            const rootNode = { path: "", name: el.dataset.name || basename(root.replace(/\\/g, "/")), type: "root", children: [], parent: null };
            nodes.set("", rootNode);
            for (const folder of state.data.folders) nodes.set(folder, { path: folder, name: basename(folder), type: "folder", children: [], parent: null });
            for (const folder of state.data.folders) { const n = nodes.get(folder); n.parent = nodes.get(dirname(folder)) || rootNode; n.parent.children.push(n); }
            const pairs = new Map();
            for (const f of state.data.files) if (f.pair) pairs.set(f.pair.toLowerCase(), f.path);
            const files = [];
            for (const f of state.data.files) {
                const node = { path: f.path, name: basename(f.path), type: "file", kind: f.kind, pair: f.pair, length: f.length, children: [], parent: null };
                nodes.set(f.path, node); files.push(node);
            }
            for (const node of files) {
                const folder = nodes.get(dirname(node.path)) || rootNode;
                if (/\.csproj$/i.test(node.name) && folder.type === "folder" && !folder.project) {
                    folder.type = "project"; folder.project = node.path; folder.projectName = node.name.replace(/\.csproj$/i, "");
                    node.hidden = true;   // the project node stands for it ("Edit project file")
                }
                const owner = node.kind === "generated" && pairs.get(node.path.toLowerCase());
                if (owner && nodes.get(owner)) { node.parent = nodes.get(owner); node.nested = true; }
                else node.parent = folder;
                node.parent.children.push(node);
            }
            const sort = (n) => {
                n.children.sort((a, b) => ((a.type === "file") - (b.type === "file")) || byName(a, b));
                n.children.forEach(sort);
            };
            sort(rootNode);
            state.nodes = nodes;
        };
        const label = (node) => node.type === "project" ? node.projectName : node.name;
        // What's shown: Stratum's files nested under their half always; the rest of theirs only with the toggle.
        const shown = (node) => !node.hidden && (node.type !== "file" || node.kind !== "generated" || node.nested || state.showGenerated);
        const matches = (node, text) => (text.includes("/") ? node.path : label(node)).toLowerCase().includes(text);
        const visibleRows = () => {
            const rows = [], text = state.filter.trim().toLowerCase();
            const keep = new Map();
            const wanted = (node) => {
                if (keep.has(node)) return keep.get(node);
                let ok = shown(node) || node.type === "root";
                if (ok && text) ok = matches(node, text) || node.children.some(wanted);
                keep.set(node, ok); return ok;
            };
            const walk = (node, depth) => {
                if (!wanted(node)) return;
                const kids = node.children.filter(c => text ? wanted(c) : shown(c));
                const open = node.type === "root" || (kids.length > 0 && (state.expanded.has(node.path) || (!!text && !matches(node, text))));
                rows.push({ node, depth, kids: kids.length, open });
                if (open) kids.forEach(k => walk(k, depth + 1));
            };
            walk(state.nodes.get(""), 0);
            return rows;
        };

        // ---------- Errors: the last build's, and the compiler's while typing for the open files.
        const issuesOf = (file) => {
            const live = state.live.get(file);
            const built = state.build.issues.get(file) || [];
            if (!live) return built;
            if (state.editedSinceBuild.has(file)) return live;
            return [...live, ...built.filter(b => !live.some(l => l.line === b.line && l.code === b.code))];
        };
        const counts = (prefix) => {
            let errors = 0, warnings = 0;
            const files = new Set([...state.build.issues.keys(), ...state.live.keys()]);
            for (const file of files) {
                if (prefix !== "" && file !== prefix && !file.startsWith(prefix + "/")) continue;
                for (const i of issuesOf(file)) i.error ? errors++ : warnings++;
            }
            return { errors, warnings };
        };

        const mark = (name, text) => {
            if (!text || text.includes("/")) return escape(name);
            const i = name.toLowerCase().indexOf(text);
            return i < 0 ? escape(name) : escape(name.slice(0, i)) + "<mark>" + escape(name.slice(i, i + text.length)) + "</mark>" + escape(name.slice(i + text.length));
        };
        let rows = [];
        const renderTree = () => {
            if (!state.loaded) return;
            rows = visibleRows();
            const text = state.filter.trim().toLowerCase();
            if (state.selected !== null && !rows.some(r => r.node.path === state.selected)) state.selected = rows[0]?.node.path ?? null;
            const focusWasInside = tree.contains(document.activeElement) && !state.editing;
            tree.innerHTML = "";
            for (const row of rows) {
                const n = row.node;
                const r = h("div", "sf-row" + (n.path === state.selected ? " sel" : "") + (n.kind === "generated" ? " sf-gen" : "") + (n.kind === "other" ? " sf-other" : ""));
                r.setAttribute("role", "treeitem"); r.dataset.path = n.path; r.style.setProperty("--d", row.depth);
                r.setAttribute("aria-level", row.depth + 1); r.setAttribute("aria-selected", String(n.path === state.selected));
                r.tabIndex = n.path === state.selected ? 0 : -1;
                if (row.kids > 0 && n.type !== "root") r.setAttribute("aria-expanded", String(row.open));
                r.title = n.type === "root" ? root : n.type === "project" ? n.project : n.path;
                const icon = n.type === "root" ? ICON.root : n.type === "project" ? ICON.project : n.type === "folder" ? (row.open ? ICON.open : ICON.folder) : typeMark(n.name);
                let html = `<span class="sf-chev${row.kids > 0 && n.type !== "root" ? "" : " none"}">${ICON.chevron}</span>${icon}<span class="sf-name">${mark(label(n), text)}</span>`;
                if (n.kind === "generated" || n.kind === "model") html += `<span class="sf-lock" title="${escape(T("Solo lectura: es de Stratum", "Read-only: it's Stratum's"))}">${ICON.lock}</span>`;
                if (n.type === "file" && isDirty(n.path)) html += `<span class="sf-dot" title="${escape(T("Sin guardar", "Not saved"))}">●</span>`;
                const c = n.type === "file" ? (() => { let e = 0, w = 0; issuesOf(n.path).forEach(i => i.error ? e++ : w++); return { errors: e, warnings: w }; })() : counts(n.path);
                if (c.errors || (n.type === "file" && c.warnings)) {
                    html += `<span class="sf-badge" title="${escape(T(`${c.errors} error(es), ${c.warnings} aviso(s)`, `${c.errors} error(s), ${c.warnings} warning(s)`))}">${c.errors ? `<span class="e">${c.errors}</span>` : `<span class="w">${c.warnings}</span>`}</span>`;
                }
                html += `<button type="button" class="sf-more" tabindex="-1" aria-label="${escape(T("Acciones", "Actions"))}">${ICON.more}</button>`;
                r.innerHTML = html;
                tree.appendChild(r);
            }
            if (rows.length <= 1 && state.filter.trim()) tree.appendChild(h("div", "sf-empty-tree", escape(T("Nada coincide con la búsqueda.", "Nothing matches the search."))));
            if (focusWasInside) rowOf(state.selected)?.focus();
        };
        const rowOf = (path) => path === null ? null : [...tree.children].find(r => r.dataset.path === path);
        const select = (path, focus) => {
            state.selected = path;
            tree.querySelectorAll(".sf-row").forEach(r => {
                const on = r.dataset.path === path;
                r.classList.toggle("sel", on); r.setAttribute("aria-selected", String(on)); r.tabIndex = on ? 0 : -1;
            });
            const row = rowOf(path);
            row?.scrollIntoView({ block: "nearest" });
            if (focus) row?.focus();
            persist();
        };
        const toggle = (path, open) => {
            const on = open ?? !state.expanded.has(path);
            if (on) state.expanded.add(path); else state.expanded.delete(path);
            persist(); renderTree();
        };
        // Shows a file in the tree: its folders open, it chosen.
        const reveal = (path) => {
            for (let p = state.nodes.get(path)?.parent; p; p = p.parent) state.expanded.add(p.path);
            if (state.filter && !rows.some(r => r.node.path === path)) { state.filter = ""; filter.value = ""; }
            renderTree(); select(path);
        };
        const targetFolder = () => {
            const n = state.nodes.get(state.selected ?? "");
            if (!n) return "";
            if (n.type === "file") { let p = n.parent; while (p && p.type === "file") p = p.parent; return p?.path ?? ""; }
            return n.path;
        };

        tree.addEventListener("click", (e) => {
            const row = e.target.closest(".sf-row"); if (!row || state.editing) return;
            const n = state.nodes.get(row.dataset.path); if (!n) return;
            if (e.target.closest(".sf-more")) { select(n.path); const b = e.target.closest(".sf-more").getBoundingClientRect(); nodeMenu(n, b.left, b.bottom + 2); return; }
            select(n.path, true);
            if (e.target.closest(".sf-chev") && n.children.length) { toggle(n.path); return; }
            if (n.type === "file") { if (n.kind !== "other") openFile(n.path, { pin: false, focus: false }); else if (n.children.length) toggle(n.path); }
            else if (n.type !== "root") toggle(n.path);
        });
        tree.addEventListener("dblclick", (e) => {
            const row = e.target.closest(".sf-row"); if (!row || state.editing) return;
            const n = state.nodes.get(row.dataset.path);
            if (n?.type === "file" && n.kind !== "other") openFile(n.path, { pin: true, focus: true });
        });
        tree.addEventListener("contextmenu", (e) => {
            const row = e.target.closest(".sf-row"); if (!row || state.editing) return;
            e.preventDefault();
            const n = state.nodes.get(row.dataset.path); select(n.path, true);
            nodeMenu(n, e.clientX, e.clientY);
        });
        let typed = "", typedAt = 0;
        tree.addEventListener("keydown", (e) => {
            if (state.editing || e.target.tagName === "INPUT") return;
            const i = rows.findIndex(r => r.node.path === state.selected);
            const row = rows[i], n = row?.node;
            const go = (j) => { const r = rows[Math.max(0, Math.min(rows.length - 1, j))]; if (r) select(r.node.path, true); };
            switch (e.key) {
                case "ArrowDown": e.preventDefault(); go(i + 1); return;
                case "ArrowUp": e.preventDefault(); go(i - 1); return;
                case "Home": e.preventDefault(); go(0); return;
                case "End": e.preventDefault(); go(rows.length - 1); return;
                case "PageDown": e.preventDefault(); go(i + 15); return;
                case "PageUp": e.preventDefault(); go(i - 15); return;
                case "ArrowRight":
                    e.preventDefault();
                    if (row && row.kids && !row.open) toggle(n.path, true); else if (row && row.kids) go(i + 1);
                    return;
                case "ArrowLeft":
                    e.preventDefault();
                    if (row && row.kids && row.open && n.type !== "root") toggle(n.path, false);
                    else if (n?.parent) select(n.parent.path, true);
                    return;
                case "Enter":
                    e.preventDefault();
                    if (n?.type === "file" && n.kind !== "other") openFile(n.path, { pin: true, focus: true });
                    else if (row?.kids && n.type !== "root") toggle(n.path);
                    return;
                case " ":
                    e.preventDefault();
                    if (n?.type === "file" && n.kind !== "other") openFile(n.path, { pin: false, focus: false });
                    return;
                case "F2": e.preventDefault(); if (n) rename(n); return;
                case "Delete": e.preventDefault(); if (n) remove(n); return;
                case "ContextMenu": case "F10":
                    if (e.key === "F10" && !e.shiftKey) return;
                    e.preventDefault();
                    if (n) { const b = rowOf(n.path).getBoundingClientRect(); nodeMenu(n, b.left + 24, b.bottom); }
                    return;
            }
            if (e.key.length === 1 && !e.ctrlKey && !e.metaKey && !e.altKey) {
                // Type to jump: the next row whose name starts with what was typed.
                const now = Date.now(); typed = (now - typedAt > 700 ? "" : typed) + e.key.toLowerCase(); typedAt = now;
                const order = [...rows.slice(i + (typed.length === 1 ? 1 : 0)), ...rows.slice(0, i + 1)];
                const hit = order.find(r => label(r.node).toLowerCase().startsWith(typed));
                if (hit) select(hit.node.path, true);
            }
        });
        let filterTimer = null;
        filter.addEventListener("input", () => { clearTimeout(filterTimer); filterTimer = setTimeout(() => { state.filter = filter.value; renderTree(); }, 120); });
        filter.addEventListener("keydown", (e) => {
            if (e.key === "ArrowDown") { e.preventDefault(); const r = rows.find(x => x.node.type === "file") || rows[0]; if (r) select(r.node.path, true); }
            else if (e.key === "Enter") { e.preventDefault(); const r = rows.find(x => x.node.type === "file" && x.node.kind !== "other"); if (r) { select(r.node.path); openFile(r.node.path, { pin: true, focus: true }); } }
            else if (e.key === "Escape" && filter.value) { e.preventDefault(); e.stopPropagation(); filter.value = ""; state.filter = ""; renderTree(); }
        });

        // ---------- Context menus
        const copy = async (text) => {
            try { await navigator.clipboard.writeText(text); toast(T("Copiado: ", "Copied: ") + (text.length > 160 ? text.slice(0, 160) + "…" : text)); }
            catch { toast(text, "warn", 12000); }
        };
        const canChange = (n) => n.type === "file" ? n.kind === "user" || n.kind === "other" : n.type === "folder";
        const nodeMenu = (n, x, y) => {
            const restore = rowOf(n.path);
            const ro = n.kind === "generated" || n.kind === "model";
            const items = [];
            if (n.type === "root" || n.type === "project") {
                const project = n.type === "project" ? n.project : null;
                items.push({ label: T("Compilar", "Build"), icon: ICON.build, action: () => build({ project }) });
                if (n.type === "root" || /test/i.test(n.projectName)) items.push({ label: T("Ejecutar las pruebas", "Run the tests"), icon: ICON.test, action: () => build({ project, kind: "test" }) });
                items.push("-");
            }
            if (n.type === "file") {
                if (n.kind !== "other") items.push({ label: ro ? T("Abrir (solo lectura)", "Open (read-only)") : T("Abrir", "Open"), key: "Enter", action: () => openFile(n.path, { pin: true, focus: true }) });
                if (issuesOf(n.path).length) items.push({ label: T("Ver sus errores", "See its errors"), icon: ICON.error, action: () => { openFile(n.path, { pin: true }); showProblems(true, false); } });
                if (n.pair) items.push({ label: T(`Abrir ${basename(n.pair)} (de Stratum)`, `Open ${basename(n.pair)} (Stratum's)`), action: () => openFile(n.pair, { pin: true, focus: true }) });
                items.push("-");
            } else {
                items.push({ label: T("Archivo nuevo…", "New file…"), icon: ICON.newFile, action: () => newFile(n.path) });
                items.push({ label: T("Carpeta nueva", "New folder"), icon: ICON.newFolder, action: () => newFolder(n.path) });
                if (n.type === "project") items.push({ label: T("Editar el archivo del proyecto", "Edit the project file"), action: () => openFile(n.project, { pin: true, focus: true }) });
                items.push("-");
            }
            if (n.type === "file" || n.type === "folder") {
                items.push({ label: T("Renombrar", "Rename"), key: "F2", disabled: !canChange(n), action: () => rename(n) });
                if (n.type === "file") items.push({ label: T("Duplicar", "Duplicate"), disabled: !canChange(n), action: () => duplicate(n) });
            }
            items.push({ label: T("Copiar la ruta completa", "Copy the full path"), action: () => copy(n.type === "root" ? root : n.type === "project" ? full(n.project) : full(n.path)) });
            if (n.type !== "root") items.push({ label: T("Copiar la ruta relativa", "Copy the relative path"), action: () => copy(n.type === "project" ? n.project : n.path) });
            items.push({ label: T("Abrir en el IDE", "Open in the IDE"), icon: ICON.ide, action: () => openInIde(n.type === "project" ? n.project : n.path) });
            if (n.type !== "root" && n.type !== "file" && n.children.length) items.push({ label: T("Contraer", "Collapse"), action: () => { for (const p of [...state.expanded]) if (p === n.path || p.startsWith(n.path + "/")) state.expanded.delete(p); persist(); renderTree(); } });
            if (n.type === "file" || n.type === "folder") items.push("-", { label: T("Eliminar", "Delete"), key: T("Supr", "Del"), danger: true, disabled: !canChange(n), action: () => remove(n) });
            menu(x, y, items, restore);
        };

        // ---------- Inline editing in the tree (rename, new folder), like Visual Studio's.
        const inlineEdit = (row, value, selectTo) => new Promise((resolve) => {
            const name = row.querySelector(".sf-name");
            const input = h("input", "sf-edit"); input.value = value; input.setAttribute("aria-label", T("Nombre", "Name"));
            name.replaceWith(input);
            row.querySelector(".sf-badge")?.remove();
            state.editing = input;
            input.focus(); input.setSelectionRange(0, selectTo ?? value.length);
            let done = false;
            const finish = (result) => { if (done) return; done = true; state.editing = null; resolve(result); };
            input.addEventListener("keydown", (e) => {
                e.stopPropagation();
                if (e.key === "Enter") { e.preventDefault(); finish(input.value.trim()); }
                else if (e.key === "Escape") { e.preventDefault(); finish(null); }
            });
            input.addEventListener("blur", () => finish(input.value.trim()));
            input.addEventListener("click", (e) => e.stopPropagation());
        });
        const rename = async (n) => {
            if (!canChange(n)) { toast(T("Los archivos de Stratum no se renombran: se regeneran en su sitio.", "Stratum's files aren't renamed: they're regenerated in place."), "warn"); return; }
            reveal(n.path);
            const row = rowOf(n.path); if (!row) return;
            const dot = n.type === "file" ? n.name.indexOf(".", 1) : -1;
            const name = await inlineEdit(row, n.name, dot > 0 ? dot : undefined);
            if (!name || name === n.name) { renderTree(); rowOf(n.path)?.focus(); return; }
            const target = name.includes("/") ? name.replace(/^\/+/, "") : join(dirname(n.path), name);
            let force = false;
            if (n.pair) {
                const ok = await dialog({
                    title: T(`¿Renombrar ${n.name}?`, `Rename ${n.name}?`),
                    body: `<p style="margin:0">${escape(T(`Es tu mitad de ${basename(n.pair)}: Stratum la busca con este nombre y, al regenerar, la crearía otra vez vacía.`, `It's your half of ${basename(n.pair)}: Stratum looks for it by this name and, when it regenerates, would create it again, empty.`))}</p>`,
                    buttons: [{ label: T("Cancelar", "Cancel"), value: null }, { label: T("Renombrar igualmente", "Rename anyway"), value: true, primary: true, danger: true }],
                });
                if (!ok) { renderTree(); return; }
                force = true;
            }
            try {
                const result = await request("POST", "rename", { root, path: n.path, newPath: target, force });
                moved(n.path, result.path, n.type !== "file");
                await refresh();
                reveal(result.path);
                toast(T(`Renombrado: ${result.path}`, `Renamed: ${result.path}`));
            } catch (error) {
                renderTree(); toast(error.message, "err");
            }
            rowOf(state.selected)?.focus();
        };
        // A file or folder moved: its open tabs, their models and the errors follow it.
        const moved = (from, to, folder) => {
            const map = (file) => file === from ? to : folder && file.startsWith(from + "/") ? to + file.slice(from.length) : null;
            for (const tab of state.tabs) {
                const next = map(tab.file); if (!next) continue;
                const doc = state.docs.get(tab.file);
                state.docs.delete(tab.file); state.docs.set(next, doc);
                if (state.monaco) stratumCode.rename(editorId, tab.file, next, full(next), language(basename(next)));
                moveDraft(tab.file, next);
                if (state.active === tab.file) state.active = next;
                tab.file = next;
            }
            for (const set of [state.build.issues, state.live]) for (const [file, list] of [...set]) { const next = map(file); if (next) { set.delete(file); set.set(next, list); } }
            for (const p of [...state.expanded]) { const next = map(p); if (next) { state.expanded.delete(p); state.expanded.add(next); } }
            renderTabs(); renderBar(); persist();
        };
        const newFolder = async (folder) => {
            for (let p = state.nodes.get(folder); p; p = p.parent) state.expanded.add(p.path);
            if (state.filter) { state.filter = ""; filter.value = ""; }
            renderTree();
            const parent = rowOf(folder) || tree.firstChild;
            const depth = +(parent?.style.getPropertyValue("--d") || 0) + 1;
            const row = h("div", "sf-row sel", `<span class="sf-chev none">${ICON.chevron}</span>${ICON.folder}<span class="sf-name"></span>`);
            row.style.setProperty("--d", depth);
            parent ? parent.after(row) : tree.appendChild(row);
            const name = await inlineEdit(row, T("NuevaCarpeta", "NewFolder"));
            row.remove();
            if (!name) { renderTree(); rowOf(state.selected)?.focus(); return; }
            try {
                const result = await request("POST", "folder", { root, path: join(folder, name) });
                await refresh();
                reveal(result.path); rowOf(result.path)?.focus();
            } catch (error) { renderTree(); toast(error.message, "err"); }
        };
        const newFile = async (folder) => {
            const templates = TEMPLATES();
            let chosen = templates[0], touched = false, previewTimer = null;
            const body = h("div", "stack");
            body.style.gap = "14px";
            body.innerHTML = `<div class="sf-tpl" role="radiogroup" aria-label="${escape(T("Plantilla", "Template"))}">${templates.map((t, i) =>
                `<label><input type="radio" name="sf-tpl" value="${t.id}" ${i === 0 ? "checked" : ""}><b>${escape(t.label)}</b><small>${escape(t.note)}</small></label>`).join("")}</div>
                <label class="sf-dlg-field">${escape(T("Nombre", "Name"))}<input type="text" data-autofocus value="${escape(chosen.name)}" spellcheck="false"></label>
                <span class="hint" data-where></span><pre class="sf-preview" data-preview></pre>`;
            const input = body.querySelector("input[type=text]"), where = body.querySelector("[data-where]"), preview = body.querySelector("[data-preview]");
            const path = () => join(folder, input.value.trim().replace(/^\/+/, ""));
            const showPreview = () => {
                clearTimeout(previewTimer);
                previewTimer = setTimeout(async () => {
                    if (!input.value.trim()) { preview.textContent = ""; where.textContent = ""; return; }
                    where.textContent = T("Se crea en: ", "It's created at: ") + path();
                    try {
                        const r = await request("GET", "template", { root, path: path(), template: chosen.id });
                        preview.textContent = r.text || T("(vacío)", "(empty)");
                    } catch { preview.textContent = ""; }
                }, 150);
            };
            body.querySelectorAll("input[type=radio]").forEach(r => r.addEventListener("change", () => {
                chosen = templates.find(t => t.id === r.value);
                if (!touched) input.value = chosen.name;
                else if (chosen.id !== "Empty") input.value = input.value.replace(/(\.[^./]*)?$/, chosen.name.slice(chosen.name.lastIndexOf(".")));
                showPreview();
            }));
            input.addEventListener("input", () => { touched = true; showPreview(); });
            showPreview();
            const result = await dialog({
                title: T("Archivo nuevo", "New file"), subtitle: T(`En ${folder || "la carpeta raíz"}`, `In ${folder || "the root folder"}`), body, width: 640,
                init: Object.assign(() => { }, { after: () => { const dot = input.value.lastIndexOf("."); input.setSelectionRange(0, dot > 0 ? dot : input.value.length); } }),
                buttons: [{ label: T("Cancelar", "Cancel"), value: null }, {
                    label: T("Crear", "Create"), value: true, primary: true,
                    validate: async (c) => {
                        if (!input.value.trim()) { c.error(T("Escribe un nombre.", "Type a name.")); return false; }
                        try { c.created = await request("POST", "create", { root, path: path(), template: chosen.id }); newFile.created = c.created; return true; }
                        catch (error) { c.error(error.message); return false; }
                    },
                }],
            });
            if (!result || !newFile.created) return;
            const created = newFile.created; newFile.created = null;
            await refresh();
            reveal(created.path);
            openFile(created.path, { pin: true, focus: true });
        };
        const duplicate = async (n) => {
            try {
                const result = await request("POST", "duplicate", { root, path: n.path });
                await refresh(); reveal(result.path);
                toast(T(`Duplicado: ${result.path}`, `Duplicated: ${result.path}`));
            } catch (error) { toast(error.message, "err"); }
        };
        const remove = async (n) => {
            if (!canChange(n)) { toast(n.type === "root" ? T("La carpeta raíz no se borra desde aquí.", "The root folder isn't deleted from here.") : T("Los archivos de Stratum no se borran: se regeneran desde el modelo.", "Stratum's files aren't deleted: they're regenerated from the model."), "warn"); return; }
            const inside = n.type === "folder" ? state.data.files.filter(f => f.path.startsWith(n.path + "/")).length : 0;
            const unsaved = state.tabs.filter(t => (t.file === n.path || t.file.startsWith(n.path + "/")) && isDirty(t.file)).map(t => t.file);
            const lines = [];
            lines.push(n.type === "folder"
                ? T(`Se borra la carpeta ${n.path} con ${inside} archivo(s).`, `The folder ${n.path} is deleted with its ${inside} file(s).`)
                : T(`Se borra ${n.path} del disco.`, `${n.path} is deleted from the disk.`));
            if (n.pair) lines.push(T(`Es tu mitad de ${basename(n.pair)}: Stratum la volverá a crear vacía al regenerar.`, `It's your half of ${basename(n.pair)}: Stratum will create it again, empty, when it regenerates.`));
            if (unsaved.length) lines.push(T(`Tiene cambios sin guardar (${unsaved.join(", ")}): se pierden.`, `It has changes not saved (${unsaved.join(", ")}): they're lost.`));
            lines.push(T("No se puede deshacer desde el Studio (sí desde git, si lo tenías confirmado).", "It can't be undone from the Studio (it can from git, if it was committed)."));
            const ok = await dialog({
                title: T(`¿Eliminar ${n.name}?`, `Delete ${n.name}?`),
                body: lines.map(l => `<p style="margin:0">${escape(l)}</p>`).join(""),
                buttons: [{ label: T("Cancelar", "Cancel"), value: null }, { label: T("Eliminar", "Delete"), value: true, primary: true, danger: true }],
            });
            if (!ok) { rowOf(n.path)?.focus(); return; }
            try {
                await request("POST", "delete", { root, path: n.path, force: !!n.pair });
                for (const tab of [...state.tabs]) if (tab.file === n.path || tab.file.startsWith(n.path + "/")) closeTab(tab.file, true);
                for (const set of [state.build.issues, state.live]) for (const file of [...set.keys()]) if (file === n.path || file.startsWith(n.path + "/")) set.delete(file);
                const rowsBefore = rows.map(r => r.node.path), at = rowsBefore.indexOf(n.path);
                await refresh();
                const next = rows.find(r => r.node.path === rowsBefore[at + 1]) || rows.find(r => r.node.path === rowsBefore[at - 1]) || rows[0];
                if (next) select(next.node.path, true);
                toast(T(`Eliminado: ${n.path}`, `Deleted: ${n.path}`));
            } catch (error) { toast(error.message, "err"); }
        };
        const openInIde = async (path) => {
            try {
                const line = path === state.active && state.cursor ? state.cursor.line : undefined;
                const result = await request("POST", "ide", { root, path: path || "", line });
                if (result?.message) toast(result.message);
            } catch (error) { toast(error.message, "err"); }
        };

        // ---------- Tabs and the editor
        const draftKey = (file) => "stratum.files.draft:" + root + "|" + file;
        const moveDraft = (from, to) => { const d = store.get(sessionStorage, draftKey(from)); if (d !== undefined && d !== null) { store.set(sessionStorage, draftKey(to), d); store.set(sessionStorage, draftKey(from)); } };
        const textOf = (file) => state.monaco ? stratumCode.text(editorId, file) : state.docs.get(file)?.text;
        const isDirty = (file) => {
            const doc = state.docs.get(file); if (!doc || doc.readOnly) return false;
            return state.monaco ? stratumCode.dirty(editorId, file) : normalize(doc.text) !== normalize(doc.saved);
        };
        const handlers = {
            change: (file) => changed(file),
            save: (file) => save(file),
            problems: (file, list) => { state.live.set(file, list); scheduleRender(); },
            cursor: (file, line, column) => { state.cursor = { line, column }; renderFoot(); },
            // How the C# of the open file's project is: loading, ready, or why it can't be loaded.
            code: (status) => { state.code = status; renderFoot(); renderNotice(); },
            copyError: (line) => {
                const found = issuesOf(state.active).filter(i => i.line === line);
                if (found.length) copy(found.map(i => errorText({ ...i, file: state.active })).join("\n"));
                else toast(T("No hay ningún error en esta línea.", "There's no error on this line."), "warn");
            },
        };
        const ready = (async () => {
            state.monaco = await window.stratumCode.mount(editorId, host, handlers).catch(() => false);
            if (!state.monaco) {
                plain.addEventListener("input", () => { const doc = state.docs.get(state.active); if (doc && !doc.readOnly) { doc.text = plain.value; changed(state.active); } });
                plain.addEventListener("keydown", (e) => { if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "s") { e.preventDefault(); e.stopPropagation(); save(state.active); } }, true);
            }
            renderFoot();
            renderNotice();
            return state.monaco;
        })();
        // The full editor didn't load: files are edited as plain text, it says so, and it's tried again (by itself once,
        // and with the button). What was open and not saved goes over to it.
        const retryEditor = async () => {
            if (state.monaco || state.destroyed) return;
            const loaded = await window.stratumCode.mount(editorId, host, handlers).catch(() => false);
            if (!loaded || state.destroyed) { renderNotice(); return; }
            for (const [file, doc] of state.docs) {
                stratumCode.open(editorId, file, full(file), doc.saved, language(basename(file)), doc.readOnly);
                if (normalize(doc.text) !== normalize(doc.saved)) stratumCode.replace(editorId, file, doc.text);
                const issues = state.build.issues.get(file);
                if (issues) stratumCode.setMarkers(editorId, file, markersOf(issues));
            }
            state.monaco = true; plain.hidden = true;
            if (state.active) activate(state.active, { focus: false });
            renderFoot(); renderNotice(); renderWelcome();
        };
        // Why there are no colours or suggestions, in sight (before: only in the browser's console).
        const renderNotice = () => {
            const code = state.active?.toLowerCase().endsWith(".cs") ? state.code : null;
            const text = !state.monaco ? T("El editor completo no se ha cargado: puedes escribir y guardar, pero sin colores ni sugerencias.", "The full editor didn't load: you can type and save, but with no colours or suggestions.")
                : code?.error ? T(`Sin sugerencias ni errores al escribir en este proyecto: ${code.error}`, `No suggestions or live errors in this project: ${code.error}`) : "";
            notice.hidden = !text;
            if (!text) return;
            notice.innerHTML = `<span>⚠ ${escape(text)}</span><button type="button" class="btn">${escape(T("Reintentar", "Try again"))}</button>`;
            const button = notice.querySelector("button");
            button.onclick = async () => {
                button.disabled = true; button.textContent = T("Cargando…", "Loading…");
                if (!state.monaco) await retryEditor(); else await stratumCode.retry(editorId);
                renderNotice();
            };
        };
        ready.then((loaded) => { if (!loaded) setTimeout(retryEditor, 2500); });
        let renderTimer = null;
        const scheduleRender = () => { clearTimeout(renderTimer); renderTimer = setTimeout(() => { renderTree(); renderTabs(); renderBar(); renderProblems(); }, 120); };
        const draftTimers = new Map();
        const changed = (file) => {
            if (!file) return;
            const tab = state.tabs.find(t => t.file === file);
            if (tab && !tab.pinned) tab.pinned = true;   // editing a preview keeps it open
            state.editedSinceBuild.add(file);
            clearTimeout(draftTimers.get(file));
            draftTimers.set(file, setTimeout(() => {
                if (isDirty(file)) store.set(sessionStorage, draftKey(file), textOf(file)); else store.set(sessionStorage, draftKey(file));
            }, 400));
            scheduleRender();
        };
        const renderTabs = () => {
            const names = new Map();
            state.tabs.forEach(t => names.set(basename(t.file), (names.get(basename(t.file)) || 0) + 1));
            tabs.innerHTML = "";
            for (const tab of state.tabs) {
                const name = basename(tab.file), doc = state.docs.get(tab.file);
                const t = h("div", "sf-tab" + (tab.file === state.active ? " active" : "") + (tab.pinned ? "" : " preview") + (isDirty(tab.file) ? " dirty" : ""));
                t.setAttribute("role", "tab"); t.setAttribute("aria-selected", String(tab.file === state.active)); t.dataset.file = tab.file;
                t.title = tab.file + (doc?.readOnly ? T(" (solo lectura)", " (read-only)") : "") + (tab.pinned ? "" : T(" · vista previa: doble clic para dejarla abierta", " · preview: double-click to keep it open"));
                t.tabIndex = tab.file === state.active ? 0 : -1;
                t.innerHTML = `${typeMark(name)}<span class="sf-tname">${escape(name)}</span>${names.get(name) > 1 ? `<small>${escape(basename(dirname(tab.file)) || "/")}</small>` : ""}${doc?.readOnly ? `<span class="sf-lock">${ICON.lock}</span>` : ""}<button type="button" class="sf-x" tabindex="-1" aria-label="${escape(T("Cerrar", "Close"))}">×</button>`;
                tabs.appendChild(t);
            }
            tabs.querySelector(".active")?.scrollIntoView({ block: "nearest", inline: "nearest" });
        };
        tabs.addEventListener("click", (e) => {
            const t = e.target.closest(".sf-tab"); if (!t) return;
            if (e.target.closest(".sf-x")) closeTab(t.dataset.file); else activate(t.dataset.file);
        });
        tabs.addEventListener("auxclick", (e) => { const t = e.target.closest(".sf-tab"); if (t && e.button === 1) { e.preventDefault(); closeTab(t.dataset.file); } });
        tabs.addEventListener("mousedown", (e) => { if (e.button === 1) e.preventDefault(); });
        tabs.addEventListener("dblclick", (e) => { const t = e.target.closest(".sf-tab"); const tab = t && state.tabs.find(x => x.file === t.dataset.file); if (tab) { tab.pinned = true; renderTabs(); persist(); } });
        tabs.addEventListener("keydown", (e) => {
            const i = state.tabs.findIndex(t => t.file === state.active);
            if (e.key === "ArrowRight" || e.key === "ArrowLeft") {
                e.preventDefault();
                const next = state.tabs[(i + (e.key === "ArrowRight" ? 1 : -1) + state.tabs.length) % state.tabs.length];
                if (next) { activate(next.file); tabs.querySelector(".active")?.focus(); }
            } else if (e.key === "Delete" && state.active) { e.preventDefault(); closeTab(state.active); }
        });
        tabs.addEventListener("contextmenu", (e) => {
            const t = e.target.closest(".sf-tab"); if (!t) return;
            e.preventDefault();
            const file = t.dataset.file;
            menu(e.clientX, e.clientY, [
                { label: T("Cerrar", "Close"), action: () => closeTab(file) },
                { label: T("Cerrar las demás", "Close the others"), disabled: state.tabs.length < 2, action: () => closeMany(state.tabs.filter(x => x.file !== file).map(x => x.file)) },
                { label: T("Cerrar las de la derecha", "Close the ones to the right"), disabled: state.tabs.at(-1)?.file === file, action: () => closeMany(state.tabs.slice(state.tabs.findIndex(x => x.file === file) + 1).map(x => x.file)) },
                { label: T("Cerrar todas", "Close all"), action: () => closeMany(state.tabs.map(x => x.file)) },
                "-",
                { label: T("Guardar", "Save"), icon: ICON.save, disabled: !isDirty(file), action: () => save(file) },
                { label: T("Mostrar en el explorador", "Reveal in the explorer"), action: () => { reveal(file); rowOf(file)?.focus(); } },
                { label: T("Copiar la ruta completa", "Copy the full path"), action: () => copy(full(file)) },
                { label: T("Abrir en el IDE", "Open in the IDE"), icon: ICON.ide, action: () => openInIde(file) },
            ], t);
        });

        // Opens a file in a tab: "pin" keeps it (else it's the preview tab, replaced by the next one, like Visual Studio's).
        const openFile = async (file, { pin = true, focus = true, line, column } = {}) => {
            let tab = state.tabs.find(t => t.file === file);
            if (!tab) {
                const preview = state.tabs.find(t => !t.pinned);
                if (preview && !isDirty(preview.file) && !pin) closeTab(preview.file, true, true);
                tab = { file, pinned: pin, loading: true };
                const at = state.tabs.findIndex(t => t.file === state.active);
                state.tabs.splice(at < 0 ? state.tabs.length : at + 1, 0, tab);
                try {
                    const [result] = await Promise.all([request("GET", "read", { root, path: file }), ready]);
                    state.docs.set(file, { saved: result.text, text: result.text, readOnly: result.readOnly, kind: result.kind });
                    if (state.monaco) stratumCode.open(editorId, file, full(file), result.text, language(basename(file)), result.readOnly);
                    const draft = store.get(sessionStorage, draftKey(file));
                    if (typeof draft === "string" && !result.readOnly && normalize(draft) !== normalize(result.text)) {
                        if (state.monaco) stratumCode.replace(editorId, file, draft); else state.docs.get(file).text = draft;
                        toast(T(`${basename(file)}: se recuperaron tus cambios sin guardar.`, `${basename(file)}: your unsaved changes were recovered.`), "warn");
                    }
                    const issues = state.build.issues.get(file);
                    if (issues && state.monaco) stratumCode.setMarkers(editorId, file, markersOf(issues));
                } catch (error) {
                    state.tabs = state.tabs.filter(t => t !== tab);
                    renderTabs(); toast(error.message, "err");
                    return;
                } finally { tab.loading = false; }
            } else if (pin && !tab.pinned) tab.pinned = true;
            activate(file, { line, column, focus });
        };
        const activate = (file, { line, column, focus } = {}) => {
            if (!state.docs.has(file)) return;
            state.active = file;
            const doc = state.docs.get(file);
            if (state.monaco) {
                stratumCode.open(editorId, file, full(file), doc.saved, language(basename(file)), doc.readOnly);
                if (line) stratumCode.reveal(editorId, line, column); else if (focus) stratumCode.focus(editorId);
            } else {
                plain.value = doc.text; plain.readOnly = doc.readOnly;
                if (focus || line) plain.focus();
            }
            renderTabs(); renderBar(); renderWelcome(); renderProblems(); renderTree(); renderNotice(); persist();
            if (state.selected !== file && state.nodes.has(file)) select(file);
        };
        const closeTab = async (file, force, keepFocus) => {
            const tab = state.tabs.find(t => t.file === file); if (!tab) return true;
            if (!force && isDirty(file)) {
                const answer = await dialog({
                    title: T(`¿Guardar los cambios de ${basename(file)}?`, `Save the changes to ${basename(file)}?`),
                    body: `<p style="margin:0">${escape(T("Si no los guardas, se pierden.", "If you don't save them, they're lost."))}</p>`,
                    buttons: [{ label: T("Cancelar", "Cancel"), value: null }, { label: T("No guardar", "Don't save"), value: "discard" }, { label: T("Guardar", "Save"), value: "save", primary: true }],
                });
                if (!answer) return false;
                if (answer === "save" && !(await save(file))) return false;
            }
            const i = state.tabs.indexOf(tab);
            state.tabs.splice(i, 1);
            if (state.monaco) stratumCode.close(editorId, file);
            state.docs.delete(file); state.live.delete(file);
            store.set(sessionStorage, draftKey(file));
            if (state.active === file) {
                state.active = null;
                const next = state.tabs[i] || state.tabs[i - 1];
                if (next && !keepFocus) activate(next.file);
            }
            renderTabs(); renderBar(); renderWelcome(); renderProblems(); renderTree(); persist();
            return true;
        };
        const closeMany = async (files) => { for (const f of files) if (!(await closeTab(f))) break; };
        const save = async (file) => {
            const doc = state.docs.get(file); if (!doc || doc.readOnly) return true;
            const text = textOf(file);
            try {
                await request("POST", "save", { root, path: file, text });
                doc.saved = text;
                if (state.monaco) { if (stratumCode.text(editorId, file) === text) stratumCode.saved(editorId, file); }
                else doc.saved = text;
                store.set(sessionStorage, draftKey(file));
                renderTabs(); renderBar(); renderTree();
                foot.querySelector(".state").textContent = T(`Guardado ${basename(file)} · ${new Date().toLocaleTimeString()}`, `Saved ${basename(file)} · ${new Date().toLocaleTimeString()}`);
                return true;
            } catch (error) { toast(error.message, "err"); return false; }
        };
        const saveAll = async () => { for (const t of state.tabs) if (isDirty(t.file) && !(await save(t.file))) return false; return true; };
        const revert = async (file) => {
            try {
                const result = await request("GET", "read", { root, path: file });
                const doc = state.docs.get(file); doc.saved = result.text;
                if (state.monaco) stratumCode.saved(editorId, file, result.text); else { doc.text = result.text; if (state.active === file) plain.value = result.text; }
                store.set(sessionStorage, draftKey(file));
                state.editedSinceBuild.delete(file);
                renderTabs(); renderBar(); renderTree();
            } catch (error) { toast(error.message, "err"); }
        };

        const renderBar = () => {
            bar.innerHTML = "";
            if (!state.active) { bar.hidden = true; return; }
            bar.hidden = false;
            const file = state.active, doc = state.docs.get(file), node = state.nodes.get(file);
            const crumbs = h("div", "sf-crumbs");
            const parts = file.split("/");
            crumbs.innerHTML = parts.map((p, i) => i === parts.length - 1 ? `<b>${escape(p)}</b>` : escape(p)).join(" › ");
            crumbs.title = full(file);
            bar.appendChild(crumbs);
            if (doc?.kind === "generated") bar.appendChild(h("span", "sf-tag", `${ICON.lock}${escape(T("Solo lectura: de Stratum, se regenera desde el modelo", "Read-only: Stratum's, regenerated from the model"))}`));
            if (doc?.kind === "model") bar.appendChild(h("span", "sf-tag", `${ICON.lock}${escape(T("El modelo del servicio: se cambia desde el Studio", "The service's model: changed from the Studio"))}`));
            if (node?.pair) {
                const pair = h("button", "link-btn", escape(T(`Tu mitad de ${basename(node.pair)}`, `Your half of ${basename(node.pair)}`)));
                pair.type = "button"; pair.title = T("Abrir la mitad que genera Stratum", "Open the half Stratum generates"); pair.onclick = () => openFile(node.pair, { pin: true, focus: true });
                bar.appendChild(pair);
            }
            const dirty = isDirty(file);
            if (dirty) bar.appendChild(h("span", "sf-tag warn", escape(T("sin guardar", "not saved"))));
            if (!doc?.readOnly) {
                const saveButton = h("button", "btn btn-primary", `${ICON.save}${escape(T("Guardar", "Save"))}`); saveButton.type = "button"; saveButton.disabled = !dirty; saveButton.title = "Ctrl+S"; saveButton.onclick = () => save(file);
                const discard = h("button", "btn", escape(T("Descartar", "Discard"))); discard.type = "button"; discard.disabled = !dirty; discard.onclick = () => revert(file);
                bar.append(saveButton, discard);
                if (state.tabs.filter(t => isDirty(t.file)).length > 1) {
                    const all = h("button", "btn", escape(T("Guardar todo", "Save all"))); all.type = "button"; all.onclick = () => saveAll(); bar.appendChild(all);
                }
            }
            const ide = h("button", "btn", `${ICON.ide}${escape(T("Abrir en el IDE", "Open in the IDE"))}`); ide.type = "button"; ide.onclick = () => openInIde(file);
            bar.appendChild(ide);
        };
        const renderWelcome = () => {
            const none = !state.active;
            welcome.hidden = !none;
            host.style.visibility = none || !state.monaco ? "hidden" : "visible";
            plain.hidden = none || state.monaco !== false;
            if (!none) return;
            const count = state.data.files.filter(f => f.kind === "user").length;
            welcome.innerHTML = `<b>${escape(T("Elige un archivo en el explorador", "Pick a file in the explorer"))}</b>
                <span>${escape(T(`${count} archivos tuyos · los de Stratum (*.g.cs), con el botón de la barra o dentro de su mitad`, `${count} files of yours · Stratum's (*.g.cs), with the bar's button or inside their half`))}</span>
                <span>${escape(T("Clic: vista previa · doble clic o Intro: abrir · F2: renombrar · Supr: eliminar · clic derecho: más acciones", "Click: preview · double-click or Enter: open · F2: rename · Del: delete · right-click: more actions"))}</span>`;
        };

        // ---------- The error list (the last build's and the open files' while typing)
        const markersOf = (issues) => issues.filter(i => i.line).map(i => ({ line: i.line, column: i.column || 0, message: `${i.code}: ${i.message}`, error: i.error }));
        const showProblems = (open, all) => {
            state.problemsOpen = open; if (all !== undefined) state.problemsAll = all;
            store.set(localStorage, "stratum.files.problems", open);
            renderProblems();
        };
        // An error as text, to paste it anywhere: "Archivo.cs(12,9): error CS1061: …" (as the build says it).
        const errorText = (i) => i.name ? `${i.name}: ${i.message}`
            : `${i.file ? `${i.file}${i.line ? `(${i.line}${i.column ? "," + i.column : ""})` : ""}: ` : ""}${i.error ? "error" : "warning"}${i.code ? " " + i.code : ""}: ${i.message}`;
        const errorMenu = (x, y, item, items, row) => menu(x, y, [
            { label: T("Copiar error", "Copy error"), key: "Ctrl+C", action: () => copy(errorText(item)) },
            { label: T(`Copiar todos (${items.length})`, `Copy all (${items.length})`), disabled: items.length < 2, action: () => copy(items.map(errorText).join("\n")) },
            "-",
            { label: T("Ir a la línea", "Go to the line"), disabled: !item.file, action: () => openFile(item.file, { pin: true, line: item.line, column: item.column }) },
        ], () => row.focus());
        // A row of the list: click goes to its line, right click (or Shift+F10) copies, and its text can be selected.
        const errorRow = (html, item, items) => {
            const row = h("div", "sf-prow", html);
            row.tabIndex = 0; row.setAttribute("role", "button");
            const go = () => { if (item.file) openFile(item.file, { pin: true, line: item.line, column: item.column }); };
            row.onclick = () => { if (!String(getSelection() || "")) go(); };
            row.oncontextmenu = (e) => { e.preventDefault(); e.stopPropagation(); errorMenu(e.clientX, e.clientY, item, items, row); };
            row.onkeydown = (e) => {
                if (e.key === "Enter") { e.preventDefault(); go(); }
                else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "c" && !String(getSelection() || "")) { e.preventDefault(); copy(errorText(item)); }
                else if (e.key === "ContextMenu" || (e.key === "F10" && e.shiftKey)) { e.preventDefault(); const b = row.getBoundingClientRect(); errorMenu(b.left + 24, b.bottom, item, items, row); }
            };
            return row;
        };
        const renderProblems = () => {
            if (problems.contains(getSelection()?.anchorNode) && String(getSelection())) return;   // you're selecting an error's text
            const all = counts("");
            const loose = state.build.loose;
            problems.classList.toggle("open", state.problemsOpen);
            const when = state.build.at ? T(` · ${state.build.kind === "test" ? "pruebas" : "compilado"} a las ${state.build.at.toLocaleTimeString()}`, ` · ${state.build.kind === "test" ? "tested" : "built"} at ${state.build.at.toLocaleTimeString()}`) : "";
            const errors = all.errors + loose.filter(i => i.error).length, warnings = all.warnings + loose.filter(i => !i.error).length;
            problems.innerHTML = `<div class="sf-phead"><button type="button" class="sf-ptoggle" aria-expanded="${state.problemsOpen}"><span class="sf-chev">${ICON.chevron}</span><b>${escape(T("Lista de errores", "Error list"))}</b>
                <span class="sf-count">${ICON.error}${errors}</span><span class="sf-count">${ICON.warning}${warnings}</span>${state.build.failures.length ? `<span class="sf-count" style="color:#FFB4B8">✖ ${state.build.failures.length} ${escape(T("prueba(s)", "test(s)"))}</span>` : ""}<span class="hint">${escape(when)}</span></button>
                <span class="seg" role="group"><button type="button" data-scope="file" aria-pressed="${!state.problemsAll}" ${state.active ? "" : "disabled"}>${escape(T("Este archivo", "This file"))}</button><button type="button" data-scope="all" aria-pressed="${state.problemsAll}">${escape(T("Todos", "All"))}</button></span></div>`;
            problems.querySelector(".sf-ptoggle").onclick = () => showProblems(!state.problemsOpen);
            problems.querySelectorAll("[data-scope]").forEach(b => b.onclick = () => showProblems(true, b.dataset.scope === "all"));
            const list = h("div", "sf-plist");
            const scopeAll = state.problemsAll || !state.active;
            const files = scopeAll ? [...new Set([...state.build.issues.keys(), ...state.live.keys()])].sort() : [state.active];
            const items = [];
            for (const file of files) for (const i of issuesOf(file)) items.push({ ...i, file });
            if (scopeAll) loose.forEach(i => items.push(i));
            items.sort((a, b) => (b.error - a.error) || (a.file || "").localeCompare(b.file || "") || (a.line || 0) - (b.line || 0));
            const failures = scopeAll ? state.build.failures : [];
            const everything = [...failures, ...items];
            for (const f of failures) {
                list.appendChild(errorRow(`${ICON.error}<span class="code">${escape(T("prueba", "test"))}</span><span>${escape(f.name)} — ${escape(f.message)}</span><span class="where"></span>`, f, everything));
            }
            for (const i of items.slice(0, 400)) {
                const row = errorRow(`${i.error ? ICON.error : ICON.warning}<span class="code">${escape(i.code || "")}</span><span>${escape(i.message)}</span><span class="where">${escape(i.file ? `${basename(i.file)}${i.line ? ":" + i.line : ""}` : "")}</span>`, i, everything);
                row.title = i.file ? `${i.file}${i.line ? ":" + i.line : ""}` : "";
                list.appendChild(row);
            }
            if (!list.children.length) list.appendChild(h("div", "sf-pnone", escape(state.build.at || state.live.size ? T("Sin errores ni avisos.", "No errors or warnings.") : T("Compila (o abre un .cs) para ver sus errores aquí.", "Build (or open a .cs) to see its errors here."))));
            problems.appendChild(list);
        };
        const renderFoot = () => {
            if (!foot.firstChild) foot.innerHTML = `<span class="state"></span><span class="pos"></span><span class="cs"></span><span class="tip"></span>`;
            foot.querySelector(".pos").textContent = state.active && state.cursor ? T(`Lín ${state.cursor.line}, col ${state.cursor.column}`, `Ln ${state.cursor.line}, Col ${state.cursor.column}`) : "";
            foot.querySelector(".cs").textContent = state.monaco && state.active?.toLowerCase().endsWith(".cs") && state.code?.loading ? T("Cargando las sugerencias de C#…", "Loading C# suggestions…") : "";
            foot.querySelector(".tip").textContent = state.monaco
                ? T("Ctrl+S guarda · Ctrl+Espacio sugiere (y las plantillas de Stratum: sendpoint, shandler, sjob, slog…) · los errores salen mientras escribes · se respetan los saltos de línea y el BOM",
                    "Ctrl+S saves · Ctrl+Space suggests (and Stratum's snippets: sendpoint, shandler, sjob, slog…) · errors show up as you type · line endings and BOM are kept")
                : T("Ctrl+S guarda; Tab sangra. Se respetan los saltos de línea y el BOM.", "Ctrl+S saves; Tab indents. Line endings and BOM are kept.");
        };

        // ---------- Build and tests
        const build = async ({ project = null, kind = "build" }) => {
            if (state.build.busy) { toast(T("Ya se está compilando.", "It's already building."), "warn"); return; }
            if (!(await saveAll())) return;
            state.build.busy = true; buildButton.classList.add("busy"); buildButton.disabled = true;
            const name = project ? basename(project).replace(/\.csproj$/i, "") : (el.dataset.name || basename(root.replace(/\\/g, "/")));
            foot.querySelector(".state").textContent = kind === "test" ? T(`Probando ${name}…`, `Testing ${name}…`) : T(`Compilando ${name}…`, `Building ${name}…`);
            try {
                const result = await request("POST", "build", { root, project, kind });
                takeReport(result, kind);
                const failed = result.failed ?? 0;
                if (kind === "test") {
                    if (result.ok) toast(T(`✔ ${result.passed ?? 0} prueba(s) pasan.`, `✔ ${result.passed ?? 0} test(s) pass.`));
                    else { toast(result.errors ? T(`✖ No compila: ${result.errors} error(es).`, `✖ It doesn't build: ${result.errors} error(s).`) : T(`✖ ${failed} prueba(s) fallan (${result.passed ?? 0} pasan).`, `✖ ${failed} test(s) fail (${result.passed ?? 0} pass).`), "err"); showProblems(true, true); }
                } else if (result.ok) toast(result.warnings ? T(`✔ Compila sin errores (${result.warnings} aviso(s)).`, `✔ Builds with no errors (${result.warnings} warning(s)).`) : T("✔ Compila sin errores.", "✔ Builds with no errors."));
                else { toast(result.errors ? T(`✖ ${result.errors} error(es) de compilación.`, `✖ ${result.errors} build error(s).`) : T("✖ La compilación falló: mira su salida en las tareas del Studio.", "✖ The build failed: see its output in the Studio's jobs."), "err"); showProblems(true, true); }
                foot.querySelector(".state").textContent = "";
            } catch (error) { toast(error.message, "err"); foot.querySelector(".state").textContent = ""; }
            finally { state.build.busy = false; buildButton.classList.remove("busy"); buildButton.disabled = false; }
        };
        const takeReport = (result, kind) => {
            state.build.issues = new Map(); state.build.loose = [];
            for (const i of result.issues || []) {
                if (i.file) { if (!state.build.issues.has(i.file)) state.build.issues.set(i.file, []); state.build.issues.get(i.file).push(i); }
                else state.build.loose.push(i);
            }
            state.build.at = new Date(); state.build.kind = kind; state.build.failures = result.failures || [];
            state.editedSinceBuild.clear();
            if (state.monaco) for (const tab of state.tabs) if (state.docs.has(tab.file)) stratumCode.setMarkers(editorId, tab.file, markersOf(state.build.issues.get(tab.file) || []));
            renderTree(); renderProblems();
        };

        // ---------- Loading and refreshing (also when coming back to the page: files may have changed in the IDE)
        const refresh = async (manual) => {
            try {
                state.data = await request("GET", "tree", { root });
                state.loaded = true;
                buildNodes();
                // Open files that are gone: closed if they had nothing unsaved.
                for (const tab of [...state.tabs]) if (!state.nodes.has(tab.file) && !tab.loading) {
                    if (isDirty(tab.file)) toast(T(`${tab.file} ya no existe en el disco: guárdalo para crearlo otra vez, o ciérralo.`, `${tab.file} no longer exists on disk: save it to create it again, or close it.`), "warn", 12000);
                    else closeTab(tab.file, true, true);
                }
                renderTree(); renderWelcome();
                if (manual) { await reloadOpen(); toast(T("Actualizado.", "Refreshed."), "ok", 1500); }
            } catch (error) { tree.innerHTML = ""; tree.appendChild(h("div", "sf-empty-tree", escape(error.message))); }
        };
        // Files open without changes that changed on disk (in the IDE, by Stratum…) are shown as they are now.
        const reloadOpen = async () => {
            for (const tab of state.tabs) {
                const doc = state.docs.get(tab.file);
                if (!doc || isDirty(tab.file) || tab.loading) continue;
                try {
                    const result = await request("GET", "read", { root, path: tab.file });
                    if (normalize(result.text) !== normalize(doc.saved)) {
                        doc.saved = result.text;
                        if (state.monaco) stratumCode.saved(editorId, tab.file, result.text); else { doc.text = result.text; if (state.active === tab.file) plain.value = result.text; }
                    }
                } catch { }
            }
        };
        let lastFocus = Date.now();
        const onFocus = () => { if (Date.now() - lastFocus < 2000 || state.destroyed) return; lastFocus = Date.now(); refresh().then(reloadOpen); };
        const onResize = () => fit();
        addEventListener("focus", onFocus);
        addEventListener("resize", onResize);

        const show = async (file, line) => {
            if (!state.nodes.has(file)) await refresh();
            if (!state.nodes.has(file)) return false;
            reveal(file);
            await openFile(file, { pin: true, focus: true, line });
            return true;
        };
        const app = {
            el, root, state, show,
            get dirty() { return state.tabs.some(t => isDirty(t.file)); },
            destroy() {
                state.destroyed = true;
                removeEventListener("focus", onFocus); removeEventListener("resize", onResize);
                try { window.stratumCode?.dispose(editorId); } catch { }
            },
            openFile, closeTab, build, refresh, reveal, save,
        };
        renderFoot(); renderBar(); renderWelcome(); renderProblems();
        (async () => {
            await refresh();
            try { const last = await request("GET", "issues", { root }); if (last) { takeReport(last, "build"); state.build.at = null; renderProblems(); } } catch { }
            if (state.selected !== null && state.nodes.has(state.selected)) reveal(state.selected);
            for (const t of saved.tabs || []) if (state.nodes.has(t.file) && state.nodes.get(t.file).kind !== "other") await openFile(t.file, { pin: t.pinned, focus: false });
            if (saved.active && state.docs.has(saved.active)) activate(saved.active);
            // A file asked for in the address (a task's "Open in Stratum"): on top of what was open.
            // The last one asked for wins: a second task may be opened while this window is still connecting (and is made again).
            const query = new URLSearchParams(location.search);
            const [asked, line] = lastAsked ?? [query.get("file"), Number(query.get("line")) || undefined];
            if (el.dataset.fill && asked) show(asked, line);
            setTimeout(fit, 0);
        })();
        return app;
    };

    // ---------- Mounting: every <div data-stratum-files> of the page (Blazor may replace it when it connects).
    const apps = new Set();
    let lastAsked = null;
    const scan = () => {
        for (const app of [...apps]) if (!app.el.isConnected) { app.destroy(); apps.delete(app); }
        document.querySelectorAll("[data-stratum-files]").forEach(el => {
            if (el.__stratumFiles && apps.has(el.__stratumFiles) && el.__stratumFiles.root === el.dataset.root) return;
            if (el.__stratumFiles) { el.__stratumFiles.destroy(); apps.delete(el.__stratumFiles); }
            if (!window.stratumCode) return;
            el.__stratumFiles = create(el); apps.add(el.__stratumFiles);
        });
    };
    let scanning = false;
    new MutationObserver(() => { if (scanning) return; scanning = true; requestAnimationFrame(() => { scanning = false; scan(); }); })
        .observe(document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ["data-root"] });
    if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", scan); else scan();
    // Leaving the page with changes not saved: the browser asks (they're also kept in this tab, and come back when it's opened again).
    addEventListener("beforeunload", (e) => { if ([...apps].some(a => a.el.isConnected && a.dirty)) { e.preventDefault(); e.returnValue = ""; } });
    window.stratumFiles = { apps: () => [...apps], scan, show: (file, line) => { lastAsked = [file, line]; return [...apps].find(a => a.el.isConnected).show(file, line); } };
})();
