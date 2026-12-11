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

  // AGS-7: each account's own agy sign-in. The menu offers "Connect official quota" (not connected, mismatch, error),
  // shows "Official quota connected" as a state line (connected), and nothing for the primary profile; the connect
  // click asks the host with the row's (possibly aliased) id; a mismatch is marked on the row instead of "Estimate".
  S.officialLink = async () => {
    const accs = [
      ACC("c1", "Casey", { officialLink: "connected", quota: [Q("claudeGpt", { pct5h: 20, official5h: true, officialAge5hMinutes: 12, pct7d: 30, official7d: true, officialAge7dMinutes: 12 }), Q("gemini")] }),
      ACC("n1", "Robin", { officialLink: "none" }),
      ACC("m1", "Sam", { officialLink: "mismatch" }),
      ACC("e1", "Kai", { officialLink: "error" }),
      ACC("default", "Primary", { isDefaultProfile: true, officialLink: "unavailable" }),
    ];
    __deliver(STATE(accs, false)); await tick(20);
    const menus = {};
    for (const a of accs) {
      await openMenuFor(a.id);
      menus[a.id] = [...document.querySelectorAll('#rowMenu [role="menuitem"]')].map(b => b.dataset.act + (b.getAttribute("aria-disabled") === "true" ? "(disabled)" : ""));
      closeMenu(false);
    }
    await openMenuFor("n1");
    const conn = menuItem("connectOfficial");
    const connectText = conn.textContent, connectTip = conn.getAttribute("title");
    __posted.length = 0; conn.click(); await tick(10);
    const postedConnect = __posted.map(p => ({ action: p.action, id: p.id }));
    const menuOpenAfterConnect = $("#rowMenu").classList.contains("open");
    await openMenuFor("c1");
    const done = menuItem("connected");
    const connectedText = done.textContent;
    __posted.length = 0; done.click(); await tick(10);
    const postedConnected = __posted.length;
    closeMenu(false);
    const rowOf = id => [...document.querySelectorAll("#list .row")].find(r => r.querySelector('[data-act="menu"]').dataset.id === id);
    const mark = id => { const s = rowOf(id).querySelector(".src"); return { text: s.textContent, cls: s.className, title: s.getAttribute("title") }; };
    const en = { c1: mark("c1"), n1: mark("n1"), m1: mark("m1"), e1: mark("e1") };
    const tip = [...rowOf("c1").querySelectorAll(".u-line")][0].getAttribute("title");
    toggleLang(); await tick(20);
    const zh = { m1: mark("m1"), c1: mark("c1") };
    await openMenuFor("n1"); const zhConnect = menuItem("connectOfficial").textContent, zhConnectTip = menuItem("connectOfficial").getAttribute("title"); closeMenu(false);
    await openMenuFor("c1"); const zhConnected = menuItem("connected").textContent; closeMenu(false);
    toggleLang(); await tick(10);
    // privacy mode: the page only knows aliases, and posts the alias back (the host resolves it)
    const masked = [ACC("p-aaaaaaaaaaaa", "R••••", { officialLink: "none" }), ACC("p-bbbbbbbbbbbb", "S••••", { officialLink: "mismatch" })];
    __deliver(STATE(masked, true)); await tick(20);
    // the mismatch mark is a fixed sentence, not an identity: it stays visible (and unblurred) in privacy mode
    const pm = rowOf("p-bbbbbbbbbbbb").querySelector(".src");
    const blurred = el => { for (let e = el; e; e = e.parentElement) { const f = getComputedStyle(e).filter; if (f && f !== "none") return true; } return false; };
    const privMismatch = { text: pm.textContent, cls: pm.className, shown: getComputedStyle(pm).display !== "none" && getComputedStyle(pm).visibility !== "hidden" && pm.getBoundingClientRect().width > 0,
                           blurred: blurred(pm), pending: document.documentElement.classList.contains("priv-pending") };
    await openMenuFor("p-aaaaaaaaaaaa");
    __posted.length = 0; menuItem("connectOfficial").click(); await tick(10);
    const postedPrivacy = __posted.map(p => ({ action: p.action, id: p.id }));
    return { menus, connectText, connectTip, postedConnect, menuOpenAfterConnect, connectedText, postedConnected, en, zh, tip, zhConnect, zhConnectTip, zhConnected, postedPrivacy, privMismatch };
  };

  // AGS-8: the refresh button spins from the click until the host's "refreshDone" (or the 35 s cap); clicks meanwhile
  // post nothing; a state poll does not end it. The cap timer is captured, not waited for (the harness has 20 s of time).
  S.refreshButton = async () => {
    __deliver(STATE(PLAIN, false)); await tick(20);
    const b = $("#btnRefresh");
    const read = () => ({ spinning: b.classList.contains("spinning"), busy: b.getAttribute("aria-busy"),
      anim: getComputedStyle(b.querySelector("svg")).animationName, glyphOpacity: getComputedStyle(b.querySelector("svg")).opacity,
      reduced: matchMedia("(prefers-reduced-motion: reduce)").matches });
    const refreshes = () => __posted.filter(p => p.action === "refresh").length;
    const before = read();
    __posted.length = 0;
    b.click(); await tick(10);
    const afterClick = read(), postedAfterClick = refreshes();
    b.click(); b.click(); await tick(10);                         // ignored while busy
    const postedWhileBusy = refreshes();
    __deliver(STATE(PLAIN, false)); await tick(20);               // a 2 s poll during the refresh
    const afterPoll = read();
    __deliver({ type: "refreshDone" }); await tick(10);
    const afterDone = read();
    // the cap: capture the timer the next click arms, then fire it by hand
    const realSet = window.setTimeout, timers = [];
    window.setTimeout = (fn, ms, ...rest) => { timers.push({ fn, ms }); return realSet(() => {}, 0); };
    try { b.click(); } finally { window.setTimeout = realSet; }
    const afterSecondClick = read(), postedSecond = refreshes();
    const cap = timers.find(t => t.ms === 35000);
    const capMs = timers.map(t => t.ms);
    if (cap) cap.fn();
    const afterCap = read();
    b.click(); await tick(10);
    const afterThirdClick = read(), postedThird = refreshes();
    __deliver({ type: "refreshDone" }); await tick(10);
    return { before, afterClick, postedAfterClick, postedWhileBusy, afterPoll, afterDone, afterSecondClick, postedSecond,
             capMs, afterCap, afterThirdClick, postedThird, end: read() };
  };

  // AGS-8: the official read time in the tooltip follows each new state, without reopening the window.
  S.officialTime = async () => {
    const hhmm = ageMin => { const d = new Date(Date.now() - ageMin * 60000); return String(d.getHours()).padStart(2, "0") + ":" + String(d.getMinutes()).padStart(2, "0"); };
    const withAge = age => [ACC("alex-sample-example-com", "alex.sample@example.com", { isRunning: true, isSoleActive: true, pids: [4242],
      quota: [Q("claudeGpt", { pct5h: 40, official5h: true, officialAge5hMinutes: age, pct7d: 50, official7d: true, officialAge7dMinutes: age }), Q("gemini")] })];
    const tipNow = () => $("#list .row .u-line").getAttribute("title");
    __deliver(STATE(withAge(23), false)); await tick(20);
    const old = { tip: tipNow(), expect: hhmm(23) };
    __deliver(STATE(withAge(0), false)); await tick(20);
    const fresh = { tip: tipNow(), expect: hhmm(0) };
    return { old, fresh };
  };

  // AGS-8: the footer lines for a refresh click, in both languages.
  S.refreshFooter = async () => {
    const lines = {};
    const msgs = { read: { key: "st_refreshedOfficial", tone: "ok" }, floor: { key: "st_refreshedFloor", args: { m: "12" }, tone: "info" },
      just: { key: "st_refreshedFloorJustNow", tone: "info" }, failed: { key: "st_refreshedReadFailed", tone: "attention" },
      plain: { key: "st_refreshed", tone: "info" } };
    for (const L of ["en", "zh"]) {
      if (lang() !== L) { toggleLang(); await tick(10); }
      for (const [k, m] of Object.entries(msgs)) {
        __deliver(STATE(PLAIN, false, { status: m })); await tick(10);
        lines[L + "_" + k] = $("#status").textContent;
      }
    }
    return lines;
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
