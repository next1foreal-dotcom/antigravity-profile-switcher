/* Page-behaviour scenarios, run in headless Chrome against the real ui.html (see PageBehaviourTests.cs).
   Each returns plain JSON; the C# side asserts on it. Identities are synthetic. */
(function () {
  const tick = (ms = 0) => new Promise(r => setTimeout(r, ms));
  const $ = s => document.querySelector(s);
  const key = (el, k, extra = {}) => el.dispatchEvent(new KeyboardEvent("keydown", { key: k, bubbles: true, cancelable: true, ...extra }));
  const desc = el => !el ? null : el.id ? "#" + el.id : (el.dataset && el.dataset.act ? `${el.dataset.act}:${el.dataset.id || ""}` : el.tagName.toLowerCase() + "." + el.className);

  // one model group of a row, as DashboardStateBuilder sends it (AGS-6)
  const Q = (group, extra = {}) => Object.assign({
    group, pct5h: 0, level5h: "ok", reset5hMinutes: 0, disabled5h: false, official5h: false,
    pct7d: 0, level7d: "ok", reset7dMinutes: 0, official7d: false
  }, extra);
  const ACC = (id, name, extra = {}) => Object.assign({
    id, displayName: name, rawSubtitle: "", initials: name.slice(0, 2).toUpperCase(), accentHex: "#000", rootPath: "",
    isDefaultProfile: false, isRunning: false, isSoleActive: false, isAuthenticated: true, isSharedChats: true, pids: [],
    tierBadge: "PRO", tierOverride: "", turns5h: 0, steps5h: 0, tokens5h: 0, tokens24h: 0, loadPercent5h: 0, resetMinutes: 0,
    steps7d: 0, tokens7d: 0, usageStatus: "idle", avatarSeed: 0, quota: [Q("claudeGpt"), Q("gemini")]
  }, extra);
  const STATE = (accounts, privacy, extra = {}) => ({ type: "state", payload: Object.assign({
    logoDataUri: "", activeNames: [], hasActiveSession: false, isBusy: false, busyProfileId: null, hideDefaultProfile: false,
    activeContextTokens: 0, contextBudgetPercent: 0, activeCacheHitPercent: 0, totalTokens24h: 0, totalTurns24h: 0, status: null,
    prefs: { language: "en", theme: "dark", resolvedLanguage: "en", privacyMode: !!privacy }, accounts,
    readQuotaWithAgy: true
  }, extra) });

  const PLAIN = [
    ACC("alex-sample-example-com", "alex.sample@example.com", { rawSubtitle: "Casey's laptop", isRunning: true, isSoleActive: true, pids: [4242], avatarSeed: 3 }),
    ACC("jordan-test-example-org", "jordan.test@example.org", { avatarSeed: 1 }),
  ];
  const MASKED = [
    ACC("p-aaaaaaaaaaaa", "al•••••@e•••.com", { rawSubtitle: "C••••", initials: "••", isRunning: true, isSoleActive: true, pids: [4242], avatarSeed: 3 }),
    ACC("p-bbbbbbbbbbbb", "jo•••••@e•••.org", { initials: "••", avatarSeed: 1 }),
  ];
  const SECRETS = ["alex.sample", "jordan.test", "example.com", "example.org", "Casey's laptop", "alex-sample", "jordan-test"];

  // text the page shows (or holds in the DOM), excluding the harness's own <script> source
  function domText() {
    const out = [], w = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    for (let n = w.nextNode(); n; n = w.nextNode()) if (!n.parentElement.closest("script,style")) out.push(n.nodeValue);
    return out.join(String.fromCharCode(10));
  }

  async function openMenuFor(id) {
    const b = [...document.querySelectorAll('#list [data-act="menu"]')].find(x => x.dataset.id === id);
    b.focus(); b.click(); await tick(20);
    return b;
  }
  const menuItem = act => [...document.querySelectorAll('#rowMenu [role="menuitem"]')].find(x => x.dataset.act === act);

  const S = {};

  // AGS-2-CR1 #6: the window-state message really flips the maximize button, and the button really asks the host.
  S.maximize = async () => {
    __deliver(STATE(PLAIN, false)); await tick(20);
    const read = () => ({ icon: $("#btnMax").dataset.icon, label: $("#btnMax").getAttribute("aria-label"), cls: document.documentElement.classList.contains("maximized") });
    const before = read();
    __deliver({ type: "windowState", maximized: true }); await tick(10);
    const max = read();
    __deliver({ type: "windowState", maximized: false }); await tick(10);
    const back = read();
    __posted.length = 0; $("#btnMax").click();
    $("#dragRegion").dispatchEvent(new MouseEvent("dblclick", { bubbles: true }));
    return { before, max, back, posted: __posted.map(p => p.action) };
  };

  // AGS-2-CR1 #6: nothing the page loads comes from the network.
  S.noRemote = async () => {
    __deliver(STATE(PLAIN, false));
    await document.fonts.ready; await tick(300);
    const urls = performance.getEntriesByType("resource").map(e => e.name);
    const fontsLoaded = [...document.fonts].filter(f => f.status === "loaded").length;
    // positive control: a request to a closed local port must show up, or the probe proves nothing
    const img = new Image(); img.src = "http://127.0.0.1:9/ags-probe.png";
    await new Promise(r => { img.onerror = img.onload = r; setTimeout(r, 2000); }); await tick(50);
    const control = performance.getEntriesByType("resource").some(e => e.name.includes("ags-probe"));
    return { urls, remote: urls.filter(u => !/^(file|data|blob|about):/i.test(u)), docUrl: location.protocol, fontsLoaded, control };
  };

  // AGS-4-CR1 M6: vault paths never reach the DOM, avatar colour comes from the host's slot.
  S.vaultPath = async () => {
    const accs = PLAIN.map((a, i) => Object.assign({}, a, { rootPath: "C:\\Vault\\VAULTSECRET" + i }));
    __deliver(STATE(accs, false)); await tick(20);
    const attrs = [];
    for (const el of document.querySelectorAll("*")) for (const a of el.attributes) attrs.push(a.value);
    return {
      inDom: [domText(), ...attrs].join(" | ").includes("VAULTSECRET"),
      avatarVars: [...document.querySelectorAll("#list .av")].map(a => a.getAttribute("style")),
    };
  };

  // AGS-4-CR1 M3 + M6: edit in privacy mode asks for the one account, gates saving, and matches the reply by request id.
  S.privacyEdit = async () => {
    __deliver(STATE(MASKED, true)); await tick(20);
    const id = MASKED[1].id, r = {};
    await openMenuFor(id); menuItem("edit").click(); await tick(20);
    const reveals = () => __posted.filter(p => p.action === "revealAccount");
    const inputs = () => ({ name: $("#inpName").value, sub: $("#inpSub").value, disabled: $("#inpName").disabled,
      obscured: $("#inpName").classList.contains("obscured"), saveDisabled: [...document.querySelectorAll("#sheetAddEdit .sheet-foot-r button")].every(b => b.disabled) });
    r.req1 = reveals().slice(-1)[0];
    r.pending = inputs();
    __posted.length = 0; saveAccount(false); r.savedWhilePending = __posted.filter(p => p.action === "saveAccount").length;
    __deliver({ type: "accountDetail", id, name: "jordan.test@example.org", subtitle: "", requestId: "nope" }); await tick(10);
    r.afterWrongRequest = inputs();
    __deliver({ type: "accountDetail", id, name: "jordan.test@example.org", subtitle: "", requestId: r.req1.requestId }); await tick(10);
    r.filled = inputs();
    // close and reopen the same account: the first request's late reply must not fill the new sheet
    document.querySelector('#sheetAddEdit .sheet-foot .b-ghost').click(); await tick(10);
    r.afterClose = inputs();
    await openMenuFor(id); menuItem("edit").click(); await tick(20);
    r.req2 = reveals().slice(-1)[0];
    __deliver({ type: "accountDetail", id, name: "STALE@example.net", subtitle: "", requestId: r.req1.requestId }); await tick(10);
    r.afterStale = inputs();
    __deliver({ type: "accountDetail", id, name: "jordan.test@example.org", subtitle: "", requestId: r.req2.requestId }); await tick(10);
    r.filled2 = inputs();
    return r;
  };

  function blurredLeaks() {
    const out = [];
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    for (let n = walker.nextNode(); n; n = walker.nextNode()) {
      if (n.parentElement.closest("script,style")) continue;
      const hit = SECRETS.find(s => n.nodeValue.toLowerCase().includes(s.toLowerCase()));
      if (!hit) continue;
      let el = n.parentElement, blurred = false;
      for (; el; el = el.parentElement) if (getComputedStyle(el).filter.includes("blur")) { blurred = true; break; }
      if (!blurred) out.push(hit + " @ " + desc(n.parentElement));
    }
    return out;
  }

  // AGS-4-CR2 nit 1 (M1 coverage) + N5: privacy on at boot blurs from the first frame; a stale plaintext state stays
  // blurred everywhere it shows an identity; only the masked state lifts the blur.
  S.coldStartBlur = async () => {
    const r = {};
    r.firstFrame = { pending: document.documentElement.classList.contains("priv-pending"), menuFilter: getComputedStyle($("#rowMenu")).filter };
    __deliver(STATE(PLAIN, false)); await tick(20);
    await openMenuFor(PLAIN[0].id);
    r.stale = { pending: document.documentElement.classList.contains("priv-pending"), unblurred: blurredLeaks(),
      nameFilter: getComputedStyle($("#list .r-name")).filter, menuFilter: getComputedStyle($("#rowMenu")).filter };
    __deliver(STATE(MASKED, true)); await tick(20);
    r.masked = { pending: document.documentElement.classList.contains("priv-pending"), leaks: blurredLeaks(),
      menuIds: [...document.querySelectorAll("#rowMenu [data-id]")].map(b => b.dataset.id) };
    return r;
  };

  // AGS-4-CR2 nit 2: an open menu from a plaintext state whose slug happens to start with "p-" is not kept when a
  // privacy-on state arrives.
  S.rowMenuAliasGuard = async () => {
    const plain = [ACC("p-rivate-person-example-com", "private.person@example.com"), PLAIN[1]];
    __deliver(STATE(plain, false)); await tick(20);
    await openMenuFor(plain[0].id);
    const before = [...document.querySelectorAll("#rowMenu [data-id]")].map(b => b.dataset.id);
    __deliver(STATE(MASKED, true)); await tick(20);
    return { before, after: [...document.querySelectorAll("#rowMenu [data-id]")].map(b => b.dataset.id), open: $("#rowMenu").classList.contains("open") };
  };

  // AGS-2-CR1 #9: the ⋯ menu is keyboard-walkable and survives the 2 s re-render.
  S.keyboardMenu = async () => {
    __deliver(STATE(PLAIN, false)); await tick(20);
    const id = PLAIN[1].id, r = {};
    const trig = () => [...document.querySelectorAll('#list [data-act="menu"]')].find(x => x.dataset.id === id);
    r.closedExpanded = trig().getAttribute("aria-expanded");
    await openMenuFor(id);
    const cur = () => document.activeElement && document.activeElement.dataset ? document.activeElement.dataset.act : null;
    r.open = { expanded: trig().getAttribute("aria-expanded"), focus: cur(), items: [...document.querySelectorAll('#rowMenu [role="menuitem"]')].map(b => b.dataset.act) };
    key(document.activeElement, "ArrowDown"); r.down = cur();
    key(document.activeElement, "End"); r.end = cur();
    key(document.activeElement, "Home"); r.home = cur();
    key(document.activeElement, "ArrowUp"); r.upWraps = cur();
    __deliver(STATE(PLAIN, false)); await tick(20);   // the poll re-renders every row
    r.afterPoll = { expanded: trig().getAttribute("aria-expanded"), menuOpen: $("#rowMenu").classList.contains("open"), focusInMenu: $("#rowMenu").contains(document.activeElement) };
    key(document.activeElement, "Escape"); await tick(10);
    r.afterEsc = { menuOpen: $("#rowMenu").classList.contains("open"), expanded: trig().getAttribute("aria-expanded"), focusIsTrigger: document.activeElement === trig() };
    // focus on a row button survives a re-render too
    trig().focus(); __deliver(STATE(PLAIN, false)); await tick(20);
    r.rowFocusAfterPoll = document.activeElement === trig();
    return r;
  };

  // AGS-2-CR1 #9: sheets are modal for keyboard and screen readers, and hand focus back.
  S.keyboardSheet = async () => {
    __deliver(STATE(PLAIN, false)); await tick(20);
    const id = PLAIN[1].id, r = {};
    const trig = () => [...document.querySelectorAll('#list [data-act="menu"]')].find(x => x.dataset.id === id);
    await openMenuFor(id); menuItem("edit").click(); await tick(20);
    const sheet = $("#sheetAddEdit");
    r.edit = { appInert: $(".app").inert, menuInert: $("#rowMenu").inert, otherSheetInert: $("#sheetDelete").inert, sheetInert: sheet.inert,
      focus: desc(document.activeElement), focusInSheet: sheet.contains(document.activeElement) };
    const f = focusables(sheet);
    f[f.length - 1].focus(); key(document.activeElement, "Tab"); r.tabWrapsTo = desc(document.activeElement); r.firstIs = desc(f[0]);
    key(document.activeElement, "Tab", { shiftKey: true }); r.shiftTabWrapsTo = desc(document.activeElement); r.lastIs = desc(f[f.length - 1]);
    key(document.activeElement, "Escape"); await tick(10);
    r.afterEsc = { open: sheet.classList.contains("open"), appInert: $(".app").inert, focusIsTrigger: document.activeElement === trig() };
    await openMenuFor(id); menuItem("delete").click(); await tick(20);
    r.delete = { focus: desc(document.activeElement), isCancel: document.activeElement === $("#sheetDelete .sheet-foot .b-ghost") };
    key(document.activeElement, "Escape"); await tick(10);
    r.afterDeleteEsc = document.activeElement === trig();
    $("#lpHead .add").focus(); $("#lpHead .add").click(); await tick(20);
    r.add = { focus: desc(document.activeElement) };
    key(document.activeElement, "Escape"); await tick(10);
    r.afterAddEsc = document.activeElement === $("#lpHead .add");
    return r;
  };

  // AGS-5-CR1 M2: while a sheet is open the 2 s poll never moves focus back onto a row control. Synthetic: focus a
  // row ⋯, then open a scrim without openSheet (which would move focus itself) and without inert (a focus() on an
  // inert element fails silently, so the old and new code would look the same).
  S.pollWhileSheetOpen = async () => {
    __deliver(STATE(PLAIN, false)); await tick(20);
    const id = PLAIN[1].id;
    const trig = () => [...document.querySelectorAll('#list [data-act="menu"]')].find(x => x.dataset.id === id);
    trig().focus();
    const before = document.activeElement === trig();
    $("#sheetDelete").classList.add("open");
    __deliver(STATE(PLAIN, false)); await tick(20);
    const focusInList = $("#list").contains(document.activeElement);
    $("#sheetDelete").classList.remove("open");
    return { before, focusInList };
  };

  // AGS-6: both groups per row (Claude/GPT first), official vs estimate, a disabled 5h bucket, fixed-window resets,
  // the pill judging the worst bar, and the usage grid never making a row taller than its text column.
  S.quota = async () => {
    const accs = [
      ACC("a1", "Casey", { usageStatus: "limit", quota: [
        Q("claudeGpt", { pct5h: 100, level5h: "crit", disabled5h: true, official5h: true, pct7d: 100, level7d: "crit", reset7dMinutes: 22 * 60 + 8, official7d: true }),
        Q("gemini", { pct5h: 0, official5h: true, pct7d: 96, level7d: "crit", reset7dMinutes: 23 * 60 + 38, official7d: true }),
      ] }),
      ACC("a2", "Robin", { usageStatus: "near", quota: [
        Q("claudeGpt", { pct5h: 34, reset5hMinutes: 187, pct7d: 41, reset7dMinutes: 6 * 1440 + 19 * 60 }),
        Q("gemini", { pct5h: 12, reset5hMinutes: 64, pct7d: 84, level7d: "warn", reset7dMinutes: 2 * 1440 + 5 * 60 }),
      ] }),
      ACC("a3", "Sam", { quota: [] }),
    ];
    const read = () => [...document.querySelectorAll("#list .row")].map(row => ({
      groups: [...row.querySelectorAll(".q-grp")].map(g => g.dataset.group + ":" + g.querySelector(".q-full").textContent),
      cells: [...row.querySelectorAll(".u-line")].map(l => ({
        win: l.dataset.win, cls: l.className, text: l.querySelector(".u-top").innerText.replace(/\s+/g, ""), title: l.getAttribute("title"),
        width: l.querySelector(".u-bar i").style.width })),
      src: row.querySelector(".src").textContent, srcOfficial: row.querySelector(".src").classList.contains("official"),
      pill: row.querySelector(".st") ? row.querySelector(".st").className : null,
      rowH: row.offsetHeight, bodyH: row.querySelector(".r-body").offsetHeight, usageH: row.querySelector(".r-usage").offsetHeight,
    }));
    __deliver(STATE(accs, false)); await tick(20);
    const en = read();
    const estTip = $(".est").title;
    toggleLang(); await tick(20);
    const zh = read();
    return { en, zh, estTip, zhEstTip: $(".est").title, oldFieldsInDom: !!(document.getElementById("inpLim5h") || document.getElementById("inpLim7d") || document.querySelector(".u-fall")) };
  };

  // AGS-6: the "Read quota with official agy" switch is a pressed/unpressed title-bar button the host owns.
  S.agyToggle = async () => {
    __deliver(STATE(PLAIN, false)); await tick(20);
    const b = $("#btnAgy");
    const before = { pressed: b.getAttribute("aria-pressed"), label: b.getAttribute("aria-label") };
    __posted.length = 0; b.click(); await tick(10);
    const posted = __posted.map(p => ({ action: p.action, official: p.official }));
    const afterClick = b.getAttribute("aria-pressed");
    __deliver(STATE(PLAIN, false, { readQuotaWithAgy: true })); await tick(20);   // host still says on: the page follows the host
    const hostOn = b.getAttribute("aria-pressed");
    __deliver(STATE(PLAIN, false, { readQuotaWithAgy: false })); await tick(20);
    const hostOff = b.getAttribute("aria-pressed");
    toggleLang(); await tick(10);
    return { before, posted, afterClick, hostOn, hostOff, zhLabel: b.getAttribute("aria-label") };
  };

  window.__runScenario = name => {
    setTimeout(async () => {
      let result;
      try { result = await S[name](); } catch (e) { result = { error: String(e && e.stack || e) }; }
      const pre = document.createElement("pre");
      pre.id = "ags-result";
      pre.textContent = JSON.stringify(result);
      document.body.appendChild(pre);
    }, 50);
  };
})();
