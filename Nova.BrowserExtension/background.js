const BRIDGE_URL = "ws://127.0.0.1:5065/ws";
const KEEPALIVE_ALARM = "nova-keepalive";
const EXTENSION_PROTOCOL_VERSION = 2;

let ws = null;
let reconnectTimer = null;
// Maps tabId -> Map(globalElementIdStr -> { frameId, localId }) so cross-origin iframes (video players, widgets, embedded forms) work seamlessly.
const frameElementMap = new Map();

function resolveFrameTarget(tabId, rawId) {
  const key = String(rawId || "").trim();
  const tabMap = frameElementMap.get(tabId);
  if (key && tabMap && tabMap.has(key)) {
    return tabMap.get(key);
  }
  return { frameId: 0, localId: key };
}

function isConnected() {
  return ws && ws.readyState === WebSocket.OPEN;
}

function scheduleReconnect() {
  if (reconnectTimer) return;
  reconnectTimer = setTimeout(() => {
    reconnectTimer = null;
    connect();
  }, 3000);
}

function connect() {
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) {
    return;
  }

  try {
    ws = new WebSocket(BRIDGE_URL);
  } catch {
    scheduleReconnect();
    return;
  }

  ws.onopen = () => {
    updateBadge(true);
  };

  ws.onmessage = async (event) => {
    let msg;
    try {
      msg = JSON.parse(event.data);
    } catch {
      return;
    }
    if (!msg || !msg.id || !msg.type) return;

    const reply = await handleCommand(msg.type, msg.arguments || {});
    if (isConnected()) {
      ws.send(JSON.stringify({
        id: msg.id,
        success: !!reply.success,
        payload: reply
      }));
    }
  };

  ws.onclose = () => {
    ws = null;
    updateBadge(false);
    scheduleReconnect();
  };

  ws.onerror = () => {
    try { ws?.close(); } catch { /* ignore */ }
  };
}

function updateBadge(connected) {
  chrome.action.setBadgeText({ text: connected ? "ON" : "" });
  if (connected) {
    chrome.action.setBadgeBackgroundColor({ color: "#16a34a" });
  }
}

async function getActiveTab() {
  const [focused] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
  if (focused && focused.id !== undefined) return focused;
  const [anyActive] = await chrome.tabs.query({ active: true });
  return anyActive || null;
}

async function waitForTabNavigation(tabId, prevUrl, expectNavigation, maxWaitMs) {
  const startedAt = Date.now();
  const deadline = startedAt + maxWaitMs;
  const detectGraceMs = expectNavigation ? 600 : 420;
  await new Promise((r) => setTimeout(r, expectNavigation ? 150 : 120));

  const isInternalBlank = (u) =>
    !u || u === "about:blank" || u.startsWith("chrome://newtab") || u.startsWith("brave://newtab");

  let latest = null;
  let sawLoadingOrChange = false;
  while (Date.now() < deadline) {
    try { latest = await chrome.tabs.get(tabId); } catch { break; }
    if (!latest) break;
    const hasRealUrl = !isInternalBlank(latest.url);
    const urlChanged = Boolean(hasRealUrl && prevUrl && latest.url !== prevUrl);
    if (latest.status === "loading" || urlChanged) sawLoadingOrChange = true;

    if (latest.status === "complete" && hasRealUrl) {
      if (sawLoadingOrChange) break;
      if (!expectNavigation && Date.now() - startedAt >= detectGraceMs) break;
      if (expectNavigation && (!prevUrl || isInternalBlank(prevUrl) || Date.now() - startedAt >= detectGraceMs)) break;
    }
    await new Promise((r) => setTimeout(r, 150));
  }
  return latest;
}

async function handleCommand(type, args) {
  try {
    switch (type.toLowerCase()) {
      case "web.status": {
        const tabs = await chrome.tabs.query({});
        const active = await getActiveTab();
        return {
          success: true,
          available: true,
          transport: "extension",
          extVersion: EXTENSION_PROTOCOL_VERSION,
          tabCount: tabs.length,
          activeTab: active
            ? { id: active.id, title: active.title || "", url: active.url || "", status: active.status || "" }
            : null,
          tabs: tabs.slice(0, 50).map((t) => ({
            id: t.id,
            title: t.title || "",
            url: t.url || "",
            active: Boolean(t.active),
            status: t.status || ""
          }))
        };
      }

      case "web.navigate": {
        let url = (args.url || "").trim();
        if (!url) return { success: false, error: "web.navigate requires a 'url' argument." };
        if (!/^https?:\/\//i.test(url)) url = "https://" + url;
        const tab = await getActiveTab();
        const wantNewTab = String(args.newTab || "").toLowerCase() === "true";
        const currentHost = tab && tab.url ? (() => { try { return new URL(tab.url).hostname.replace(/^www\./, "").toLowerCase(); } catch { return ""; } })() : "";
        const targetHost = (() => { try { return new URL(url).hostname.replace(/^www\./, "").toLowerCase(); } catch { return ""; } })();
        const isBlankTab = !tab || !tab.url || tab.url.startsWith("chrome://newtab") || tab.url.startsWith("brave://newtab") || tab.url === "about:blank";

        if (!tab || tab.id === undefined || (wantNewTab && !isBlankTab && currentHost !== targetHost)) {
          const created = await chrome.tabs.create({ url, active: true });
          if (created && created.windowId !== undefined) {
            try { await chrome.windows.update(created.windowId, { focused: true }); } catch {}
          }
          const loaded = created && created.id !== undefined
            ? await waitForTabNavigation(created.id, "", true, 4500)
            : null;
          return {
            success: true,
            navigated: url,
            url: (loaded && loaded.url) || url,
            title: (loaded && loaded.title) || "",
            tabId: created.id,
            newTab: true
          };
        }
        const prevUrl = tab.url || "";
        await chrome.tabs.update(tab.id, { url, active: true });
        if (tab.windowId !== undefined) {
          try { await chrome.windows.update(tab.windowId, { focused: true }); } catch {}
        }
        const loaded = await waitForTabNavigation(tab.id, prevUrl, true, 4500);
        return {
          success: true,
          navigated: url,
          url: (loaded && loaded.url) || url,
          title: (loaded && loaded.title) || "",
          tabId: tab.id,
          newTab: false
        };
      }

      case "web.inspect": {
        const tab = await getActiveTab();
        if (!tab || tab.id === undefined) return { success: false, error: "No active browser tab found." };
        const maxElements = Math.min(Math.max(parseInt(args.maxElements || "120", 10) || 120, 10), 300);
        let frames;
        try {
          frames = await chrome.scripting.executeScript({
            target: { tabId: tab.id, allFrames: true },
            func: domInspect,
            args: [maxElements]
          });
        } catch {
          frames = await chrome.scripting.executeScript({
            target: { tabId: tab.id },
            func: domInspect,
            args: [maxElements]
          });
        }
        const mainFrame = (frames || []).find((f) => f && f.frameId === 0 && f.result) || (frames || []).find((f) => f && f.result);
        if (!mainFrame || !mainFrame.result) return { success: false, error: "DOM inspection returned no data." };

        const mainFrameId = mainFrame.frameId || 0;
        const tabMap = new Map();
        let nextId = 1;

        // Collect interactive elements and live mediaPlaying state from meaningful visible child iframes
        // (embedded video players, widgets, forms) so cross-origin embeds are directly inspectable & clickable.
        let anyMediaPlaying = Boolean(mainFrame.result.mediaPlaying);
        const iframeElements = [];
        for (const f of (frames || [])) {
          if (!f || f.frameId === mainFrameId || !f.result || !f.result.success) continue;
          const child = f.result;
          if (child.mediaPlaying) anyMediaPlaying = true;
          if ((child.viewportWidth || 0) < 160 || (child.viewportHeight || 0) < 100) continue;

          let frameHost = "";
          try { frameHost = new URL(child.url || "").hostname.replace(/^www\./, ""); } catch { /* ignore */ }
          const iframeTag = frameHost ? `[iframe:${frameHost}]` : "[iframe]";
          for (const cel of (child.elements || []).slice(0, 14)) {
            if (iframeElements.length >= 24) break;
            const mergedCtx = cel.ctx ? `${iframeTag} ${cel.ctx}` : iframeTag;
            iframeElements.push({
              frameId: f.frameId,
              localId: String(cel.id),
              el: { ...cel, ctx: mergedCtx.slice(0, 110) }
            });
          }
        }

        const mainCap = iframeElements.length > 0 ? Math.min(maxElements - iframeElements.length, 60) : maxElements;
        const mainEls = (mainFrame.result.elements || []).slice(0, Math.max(20, mainCap));
        const finalElements = [];

        for (const el of mainEls) {
          tabMap.set(String(el.id), { frameId: mainFrameId, localId: String(el.id) });
          finalElements.push(el);
          if (el.id >= nextId) nextId = el.id + 1;
        }
        for (const item of iframeElements) {
          const globalId = nextId++;
          tabMap.set(String(globalId), { frameId: item.frameId, localId: item.localId });
          finalElements.push({ ...item.el, id: globalId });
        }

        const merged = {
          ...mainFrame.result,
          mediaPlaying: anyMediaPlaying,
          elements: finalElements
        };

        frameElementMap.set(tab.id, tabMap);
        return merged;
      }

      case "web.click": {
        const tab = await getActiveTab();
        if (!tab || tab.id === undefined) return { success: false, error: "No active browser tab found." };
        const prevUrl = tab.url || "";
        const target = resolveFrameTarget(tab.id, args.id);
        const [{ result }] = await chrome.scripting.executeScript({
          target: { tabId: tab.id, frameIds: [target.frameId] },
          func: domClick,
          args: [target.localId, args.text || "", args.href || ""]
        });
        if (!result) return { success: false, error: "DOM click returned no data." };
        if (result.success && target.frameId === 0) {
          const clickedHref = String(result.href || "").trim();
          const likelyNav = Boolean(clickedHref && !clickedHref.startsWith("#") && !clickedHref.startsWith("javascript:"));
          const loaded = await waitForTabNavigation(tab.id, prevUrl, likelyNav, likelyNav ? 4000 : 3000);
          if (loaded) {
            if (loaded.url) result.url = loaded.url;
            if (loaded.title) result.title = loaded.title;
          }
        }
        return result;
      }

      case "web.select": {
        const tab = await getActiveTab();
        if (!tab || tab.id === undefined) return { success: false, error: "No active browser tab found." };
        const target = resolveFrameTarget(tab.id, args.id);
        const [{ result }] = await chrome.scripting.executeScript({
          target: { tabId: tab.id, frameIds: [target.frameId] },
          func: domSelect,
          args: [target.localId, args.option || args.value || "", args.label || ""]
        });
        return result || { success: false, error: "DOM select returned no data." };
      }

      case "web.type": {
        const tab = await getActiveTab();
        if (!tab || tab.id === undefined) return { success: false, error: "No active browser tab found." };
        const value = args.value !== undefined ? args.value : (args.text || "");
        const replace = String(args.replace || "true").toLowerCase() !== "false";
        const submit = String(args.submit || "false").toLowerCase() === "true";
        const target = resolveFrameTarget(tab.id, args.id);
        const [{ result }] = await chrome.scripting.executeScript({
          target: { tabId: tab.id, frameIds: [target.frameId] },
          func: domType,
          args: [target.localId, value, replace, submit]
        });
        return result || { success: false, error: "DOM type returned no data." };
      }

      case "web.read": {
        const tab = await getActiveTab();
        if (!tab || tab.id === undefined) return { success: false, error: "No active browser tab found." };
        const maxChars = Math.min(Math.max(parseInt(args.maxChars || "8000", 10) || 8000, 200), 50000);
        const selector = (args.selector || "").trim();
        const [{ result }] = await chrome.scripting.executeScript({
          target: { tabId: tab.id },
          func: domRead,
          args: [maxChars, selector]
        });
        return result || { success: false, error: "DOM read returned no data." };
      }

      case "web.switch_tab": {
        const wantedId = parseInt(args.id || "", 10);
        const wantedUrl = (args.url || "").trim().toLowerCase();
        const wantedTitle = (args.title || "").trim().toLowerCase();
        if (!wantedId && !wantedUrl && !wantedTitle)
          return { success: false, error: "web.switch_tab requires 'id', 'url', or 'title'." };

        const tabs = await chrome.tabs.query({});
        let best = null;
        let bestScore = -1;

        let wantedHost = "";
        let wantedPath = "";
        if (wantedUrl) {
          try {
            const u = new URL(/^https?:\/\//i.test(wantedUrl) ? wantedUrl : "https://" + wantedUrl);
            wantedHost = u.hostname.replace(/^www\./, "").toLowerCase();
            wantedPath = u.pathname.replace(/\/+$/, "").toLowerCase();
          } catch { /* treat as substring */ }
        }

        for (const t of tabs) {
          if (t.id === undefined) continue;
          let score = -1;
          if (!Number.isNaN(wantedId) && t.id === wantedId) {
            score = 1000;
          } else {
            const tUrl = (t.url || "").toLowerCase();
            const tTitle = (t.title || "").toLowerCase();
            let tHost = "";
            let tPath = "";
            try {
              const parsed = new URL(t.url || "");
              tHost = parsed.hostname.replace(/^www\./, "").toLowerCase();
              tPath = parsed.pathname.replace(/\/+$/, "").toLowerCase();
            } catch { /* ignore */ }

            if (wantedHost && tHost === wantedHost) {
              score = wantedPath && tPath.startsWith(wantedPath) ? 300 : 200;
            } else if (wantedUrl && tUrl.includes(wantedUrl)) {
              score = 150;
            } else if (wantedTitle && tTitle.includes(wantedTitle)) {
              score = 100;
            }
          }
          if (score > bestScore) {
            bestScore = score;
            best = t;
          }
        }

        if (!best || bestScore < 0)
          return { success: false, error: "No matching browser tab was found." };

        await chrome.tabs.update(best.id, { active: true });
        if (best.windowId !== undefined) {
          try { await chrome.windows.update(best.windowId, { focused: true }); } catch { /* ignore */ }
        }
        return { success: true, tabId: best.id, url: best.url || "", title: best.title || "" };
      }

      case "web.back":
      case "web.forward": {
        const tab = await getActiveTab();
        if (!tab || tab.id === undefined) return { success: false, error: "No active browser tab found." };
        const isBack = type.toLowerCase() === "web.back";
        const previousUrl = tab.url || "";
        try {
          if (isBack) await chrome.tabs.goBack(tab.id);
          else await chrome.tabs.goForward(tab.id);
        } catch (navErr) {
          return {
            success: false,
            error: isBack
              ? `Cannot go back: ${navErr && navErr.message ? navErr.message : "no previous page in tab history."}`
              : `Cannot go forward: ${navErr && navErr.message ? navErr.message : "no next page in tab history."}`
          };
        }

        // Wait briefly for the tab's URL/title to reflect the history navigation.
        let latest = tab;
        for (let i = 0; i < 10; i++) {
          await new Promise((r) => setTimeout(r, 150));
          try { latest = await chrome.tabs.get(tab.id); } catch { break; }
          if (latest && latest.url && latest.url !== previousUrl && latest.status !== "loading") break;
        }

        return {
          success: true,
          direction: isBack ? "back" : "forward",
          previousUrl,
          url: (latest && latest.url) || previousUrl,
          title: (latest && latest.title) || "",
          tabId: tab.id
        };
      }

      case "web.scroll": {
        const tab = await getActiveTab();
        if (!tab || tab.id === undefined) return { success: false, error: "No active browser tab found." };
        let amount = parseInt(args.amount || "500", 10) || 500;
        if (String(args.direction || "").toLowerCase() === "up") amount = -Math.abs(amount);
        const [{ result }] = await chrome.scripting.executeScript({
          target: { tabId: tab.id },
          func: (delta) => {
            window.scrollBy(0, delta);
            return { success: true, scrollY: Math.round(window.scrollY) };
          },
          args: [amount]
        });
        return result || { success: true };
      }

      default:
        return { success: false, error: `Unknown web command '${type}'.` };
    }
  } catch (err) {
    return { success: false, error: err && err.message ? err.message : String(err) };
  }
}

// Generic DOM functions injected into the active tab (zero site-specific code).
function domInspect(max) {
  const queryAllDeep = (sel, root = document) => {
    const out = [];
    const seen = new Set();
    const visit = (node) => {
      if (!node || typeof node.querySelectorAll !== "function") return;
      for (const m of node.querySelectorAll(sel)) {
        if (!seen.has(m)) { seen.add(m); out.push(m); }
      }
      for (const el of node.querySelectorAll("*")) {
        if (el.shadowRoot) visit(el.shadowRoot);
      }
    };
    visit(root);
    return out;
  };
  const getDeepActive = () => {
    let a = document.activeElement;
    while (a && a.shadowRoot && a.shadowRoot.activeElement) a = a.shadowRoot.activeElement;
    return a;
  };
  const deepActive = getDeepActive();

  // Always clear stale IDs from previous inspections (including inside open shadow roots)
  // so SPA re-renders never leave duplicate data-nova-id matches.
  for (const old of queryAllDeep("[data-nova-id]")) {
    old.removeAttribute("data-nova-id");
  }

  const selector = [
    "a[href]", "button", "input", "textarea", "select", "summary", "th", "[aria-sort]",
    '[role="button"]', '[role="link"]', '[role="textbox"]', '[role="searchbox"]',
    '[role="tab"]', '[role="menuitem"]', '[role="menuitemradio"]', '[role="menuitemcheckbox"]',
    '[role="option"]', '[role="checkbox"]', '[role="radio"]', '[role="switch"]',
    '[role="combobox"]', '[contenteditable="true"]', "video",
    '[role="menu"] > *', '[role="listbox"] > *', '[role="menu"] [tabindex]',
    '[role="listbox"] [tabindex]', '[role="dialog"] [tabindex]', '[popover] [tabindex]'
  ].join(", ");

  const nodes = queryAllDeep(selector);
  const vh = window.innerHeight || 900;
  const vw = window.innerWidth || 1440;
  const cleanText = (s) => String(s || "").replace(/\s+/g, " ").trim();

  const normalizeHrefKey = (rawHref) => {
    if (!rawHref) return "";
    try {
      const u = new URL(rawHref, location.href);
      // Strip common ephemeral tracking parameters so thumbnail+title links to the same target merge cleanly.
      for (const k of Array.from(u.searchParams.keys())) {
        if (/^(?:utm_|pp$|ref$|ref_$|qid$|sr$|crid$|sprefix$|dib$|dib_tag$|si$|feature$)/i.test(k)) {
          u.searchParams.delete(k);
        }
      }
      u.hash = "";
      return u.origin + u.pathname + (u.search ? u.search : "");
    } catch {
      return rawHref.split("#")[0];
    }
  };

  const extractContext = (el, ownText) => {
    const ownLower = ownText.toLowerCase();
    let container = el.closest('article, li, tr, [role="listitem"], [role="row"], [role="article"]');
    if (!container) {
      let cur = el.parentElement;
      for (let depth = 0; cur && depth < 5; depth++, cur = cur.parentElement) {
        const r = cur.getBoundingClientRect();
        if (r.height >= 28 && r.height <= 460 && r.width >= 180) {
          const txt = cleanText(cur.innerText);
          if (txt.length > ownText.length + 4 && txt.length <= 460) {
            container = cur;
            break;
          }
        }
      }
    }
    if (!container) return "";

    let raw = cleanText(container.innerText);
    // Generic two-row table support (e.g. forums/tables where title is on row N and metadata/comments on row N+1).
    if (container.tagName === "TR" && raw.length < 140 && container.previousElementSibling && container.previousElementSibling.tagName === "TR") {
      const prevTxt = cleanText(container.previousElementSibling.innerText);
      if (prevTxt.length >= 6 && prevTxt.length <= 180) {
        raw = `${prevTxt} | ${raw}`;
      }
    }
    if (!raw) return "";
    if (ownLower.length >= 4) {
      const idx = raw.toLowerCase().indexOf(ownLower);
      if (idx >= 0) {
        raw = cleanText(raw.slice(0, idx) + " " + raw.slice(idx + ownText.length));
      }
    }
    return raw.slice(0, 96);
  };

  const rawItems = [];
  const hrefIndex = new Map();
  const sameTextHrefIndex = new Map();

  for (let order = 0; order < nodes.length; order++) {
    const el = nodes[order];
    const style = window.getComputedStyle(el);
    if (!style || style.display === "none" || style.visibility === "hidden" || parseFloat(style.opacity || "1") === 0) continue;
    const rect = el.getBoundingClientRect();
    if (rect.width < 4 || rect.height < 4) continue;
    if (rect.bottom < -vh * 0.5 || rect.top > vh * 2.5 || rect.right < -vw || rect.left > vw * 2) continue;

    const tag = el.tagName.toLowerCase();
    const role = (el.getAttribute("role") || "").toLowerCase();
    const inputType = (el.getAttribute("type") || "").toLowerCase();
    if (tag === "input" && inputType === "hidden") continue;
    // Only include <th> cells when they look interactive/sortable (cursor:pointer, aria-sort, onclick,
    // or sortable table class) so static non-clickable headers don't clutter normal pages.
    if (tag === "th") {
      const sortableTh =
        el.hasAttribute("aria-sort") ||
        style.cursor === "pointer" ||
        el.hasAttribute("onclick") ||
        el.tabIndex >= 0 ||
        /sort|header/i.test(String(el.className || "")) ||
        Boolean(el.closest("table.tablesorter, table[data-sortable]"));
      if (!sortableTh) continue;
    }

    const labelText = (tag === "input" || tag === "textarea") && el.labels && el.labels.length > 0
      ? cleanText(Array.from(el.labels).map((l) => cleanText(l.innerText || l.textContent)).filter(Boolean).join(" "))
      : "";
    let rawText = cleanText(
      el.getAttribute("aria-label") || el.getAttribute("title") || el.getAttribute("placeholder") || labelText || el.innerText || el.textContent
    );
    if (tag === "select" && el.selectedOptions && el.selectedOptions.length > 0 && !rawText) {
      rawText = cleanText(el.selectedOptions[0].text);
    }
    if (tag === "video" && !rawText) {
      rawText = el.paused ? "video player (paused)" : "video player (playing)";
    }
    const val = (tag === "input" || tag === "textarea" || tag === "select")
      ? cleanText(tag === "select" && el.selectedOptions && el.selectedOptions[0] ? el.selectedOptions[0].text : el.value)
      : "";
    if (!rawText && !val && tag !== "input" && tag !== "textarea" && tag !== "select" && tag !== "video") continue;

    const href = tag === "a" ? (el.getAttribute("href") || "").trim() : "";
    const inOverlay = Boolean(
      role === "menuitem" || role === "menuitemradio" || role === "menuitemcheckbox" || role === "option" ||
      el.closest('[role="dialog"], [role="menu"], [role="listbox"], [aria-modal="true"], [popover]')
    );
    const inMain = inOverlay || Boolean(el.closest('main, [role="main"], article'));
    const inViewport = rect.bottom > 0 && rect.top < vh && rect.right > 0 && rect.left < vw;
    const isFocused = deepActive === el;
    const selected =
      el.getAttribute("aria-selected") === "true" ||
      el.getAttribute("aria-current") === "page" ||
      el.getAttribute("aria-current") === "true" ||
      el.getAttribute("aria-checked") === "true" ||
      Boolean(el.checked);
    const expanded = el.getAttribute("aria-expanded") === "true";
    const isControl =
      tag === "input" || tag === "textarea" || tag === "select" ||
      role === "tab" || role === "combobox" || role === "searchbox" || role === "option" || role === "menuitem" ||
      el.hasAttribute("aria-haspopup");

    const tier =
      (inOverlay || isFocused) ? 0 :
      (isControl && inViewport) ? 1 :
      (inMain && inViewport) ? 2 :
      inViewport ? 3 : 4;

    // Deduplicate identical-target links.
    // 1) Anywhere on the page: identical normalized href AND identical label text always navigate
    //    to the exact same destination (e.g. repeated tag pills / sidebar+card links), so merge globally.
    // 2) Within 260px vertically (e.g. thumbnail <a> + title <a>, or timestamp + "42 comments" on the
    //    same card/row): merge labels so neither cue is lost and thumbnail/title pairs take 1 slot.
    if (tag === "a" && href && !href.startsWith("javascript:")) {
      const hKey = normalizeHrefKey(href);
      const thKey = hKey && rawText ? `${hKey}\0${rawText.toLowerCase()}` : "";
      if (thKey && sameTextHrefIndex.has(thKey)) {
        const existing = rawItems[sameTextHrefIndex.get(thKey)];
        existing.tier = Math.min(existing.tier, tier);
        existing.inMain = existing.inMain || inMain;
        continue;
      }
      if (hKey && hrefIndex.has(hKey)) {
        const existing = rawItems[hrefIndex.get(hKey)];
        const existingLen = existing.text.length;
        const newLen = rawText.length;
        const nearEachOther = Math.abs(existing.y - Math.round(rect.top)) < 260;
        if (nearEachOther) {
          existing.tier = Math.min(existing.tier, tier);
          existing.inMain = existing.inMain || inMain;
          const isTrivial = (s) => !s || /^(?:\d+:\d+(?::\d+)?|\d+)$/.test(s.trim());
          const exLow = existing.text.toLowerCase();
          const nwLow = rawText.toLowerCase();
          const distinctMeaningful =
            !isTrivial(existing.text) && !isTrivial(rawText) &&
            existingLen >= 2 && newLen >= 2 &&
            !exLow.includes(nwLow) && !nwLow.includes(exLow) &&
            existingLen <= 40 && newLen <= 40;
          if (distinctMeaningful) {
            existing.text = `${existing.text} · ${rawText}`.slice(0, 100);
            if (newLen >= existingLen) {
              existing.el = el;
              existing.href = href.slice(0, 140);
            }
            if (!existing.ctx) existing.ctx = extractContext(el, rawText);
          } else if (newLen > existingLen || (isTrivial(existing.text) && !isTrivial(rawText))) {
            existing.el = el;
            existing.text = rawText.slice(0, 100);
            existing.href = href.slice(0, 140);
            existing.x = Math.round(rect.left);
            existing.y = Math.round(rect.top);
            existing.width = Math.round(rect.width);
            existing.height = Math.round(rect.height);
            existing.ctx = extractContext(el, rawText);
          }
          continue;
        }
      }
      if (hKey) hrefIndex.set(hKey, rawItems.length);
      if (thKey) sameTextHrefIndex.set(thKey, rawItems.length);
    }

    const options = tag === "select"
      ? Array.from(el.options).slice(0, 12).map((o) => cleanText(o.text)).filter(Boolean)
      : undefined;

    const ctx = (tag === "a" || tag === "button" || role === "link" || role === "button" || role === "tab")
      ? extractContext(el, rawText)
      : "";

    rawItems.push({
      el,
      order,
      tier,
      tag,
      role,
      type: inputType,
      text: rawText.slice(0, 100),
      value: val.slice(0, 100),
      href: href.slice(0, 140),
      ctx,
      options,
      focused: isFocused,
      selected,
      expanded,
      inMain,
      x: Math.round(rect.left),
      y: Math.round(rect.top),
      width: Math.round(rect.width),
      height: Math.round(rect.height)
    });
  }

  rawItems.sort((a, b) => (a.tier - b.tier) || (a.order - b.order));
  const selectedItems = rawItems.slice(0, max);
  // Restore natural reading order so ranked lists (#1, #2, #3...) stay in exact page order.
  selectedItems.sort((a, b) => a.order - b.order);

  const out = [];
  for (let i = 0; i < selectedItems.length; i++) {
    const item = selectedItems[i];
    const id = i + 1;
    item.el.setAttribute("data-nova-id", String(id));
    const entry = {
      id,
      tag: item.tag,
      role: item.role,
      type: item.type,
      text: item.text,
      value: item.value,
      href: item.href,
      ctx: item.ctx,
      focused: item.focused,
      selected: item.selected,
      expanded: item.expanded,
      inMain: item.inMain,
      x: item.x,
      y: item.y,
      width: item.width,
      height: item.height
    };
    if (item.options && item.options.length > 0) entry.options = item.options;
    out.push(entry);
  }

  const mediaPlaying = queryAllDeep("video, audio").some((m) => {
    if (m.paused || m.ended || m.readyState < 2 || m.currentTime <= 0.3) return false;
    // Ignore muted hover previews, silent promo thumbnails, and background loops.
    if (m.muted || m.volume === 0) return false;
    if (m.tagName === "VIDEO") {
      const r = m.getBoundingClientRect();
      if (r.width < 160 || r.height < 90) return false;
    }
    return true;
  });

  const maxScrollY = Math.max(0, Math.round((document.documentElement.scrollHeight || document.body?.scrollHeight || 0) - vh));
  return {
    success: true,
    url: location.href,
    title: document.title,
    readyState: document.readyState,
    mediaPlaying,
    scrollY: Math.round(window.scrollY || 0),
    maxScrollY,
    viewportWidth: Math.round(vw),
    viewportHeight: Math.round(vh),
    elements: out
  };
}

function domRead(maxChars, selector) {
  let root = null;
  if (selector) {
    try {
      root = document.querySelector(selector);
    } catch (e) {
      return { success: false, error: `Invalid CSS selector '${selector}': ${e.message}` };
    }
    if (!root) {
      return { success: false, error: `No element matched selector '${selector}'.` };
    }
  } else {
    const mainRoot = document.querySelector('main, [role="main"]');
    if (mainRoot) {
      root = mainRoot;
    } else {
      const articles = document.querySelectorAll('article');
      root = articles.length === 1 ? articles[0] : document.body;
    }
  }
  const raw = String((root && root.innerText) || "")
    .replace(/\r/g, "")
    .replace(/[ \t]+/g, " ")
    .replace(/\n[ \t]+/g, "\n")
    .replace(/\n{3,}/g, "\n\n")
    .trim();
  const truncated = raw.length > maxChars;
  const text = truncated ? raw.slice(0, maxChars) : raw;
  return {
    success: true,
    title: document.title || "",
    url: location.href || "",
    text,
    truncated
  };
}

function domClick(wantedId, wantedText, wantedHref) {
  const queryOneDeep = (sel, root = document) => {
    const direct = root.querySelector(sel);
    if (direct) return direct;
    for (const el of root.querySelectorAll("*")) {
      if (el.shadowRoot) {
        const found = queryOneDeep(sel, el.shadowRoot);
        if (found) return found;
      }
    }
    return null;
  };
  const queryAllDeep = (sel, root = document) => {
    const out = [];
    const seen = new Set();
    const visit = (node) => {
      if (!node || typeof node.querySelectorAll !== "function") return;
      for (const m of node.querySelectorAll(sel)) {
        if (!seen.has(m)) { seen.add(m); out.push(m); }
      }
      for (const el of node.querySelectorAll("*")) {
        if (el.shadowRoot) visit(el.shadowRoot);
      }
    };
    visit(root);
    return out;
  };
  const queryText = String(wantedText || "").replace(/\s+/g, " ").trim().toLowerCase();
  const queryHref = String(wantedHref || "").trim();
  const labelOf = (node) => {
    const lbls = (node.tagName === "INPUT" || node.tagName === "TEXTAREA") && node.labels && node.labels.length > 0
      ? Array.from(node.labels).map((l) => l.innerText || l.textContent || "").join(" ")
      : "";
    return (node.getAttribute("aria-label") || node.getAttribute("title") || lbls || node.innerText || node.textContent || node.value || "")
      .replace(/\s+/g, " ")
      .trim()
      .toLowerCase();
  };
  const hrefMatches = (node) => {
    if (!queryHref) return true;
    const h = (node.getAttribute("href") || "").trim();
    return Boolean(h) && (h === queryHref || h.startsWith(queryHref) || queryHref.startsWith(h));
  };
  const textMatches = (node) => {
    if (!queryText) return true;
    const lbl = labelOf(node);
    if (!lbl) return false;
    const parts = queryText.includes(" · ") ? queryText.split(" · ").map((p) => p.trim()).filter(Boolean) : [queryText];
    return parts.some((part) => {
      if (lbl.includes(part) || part.includes(lbl)) return true;
      const prefix = part.slice(0, Math.min(24, part.length));
      return prefix.length >= 4 && lbl.includes(prefix);
    });
  };

  let el = wantedId ? queryOneDeep(`[data-nova-id="${CSS.escape(String(wantedId))}"]`) : null;
  // Never blindly click an element whose href or label drifted since inspection.
  if (el && ((queryHref && !hrefMatches(el)) || (!queryHref && queryText.length >= 3 && !textMatches(el)))) {
    el = null;
  }
  if (!el && (queryHref || queryText)) {
    const candidates = queryAllDeep(
      'a[href], button, input, summary, th, [aria-sort], [role="button"], [role="link"], [role="tab"], [role="menuitem"], [role="option"], [role="checkbox"], [role="radio"], [role="switch"], [role="combobox"], video'
    );
    const visible = candidates.filter((c) => {
      const style = window.getComputedStyle(c);
      if (!style || style.display === "none" || style.visibility === "hidden") return false;
      const r = c.getBoundingClientRect();
      return r.width >= 4 && r.height >= 4;
    });
    if (queryHref) {
      el = visible.find((c) => hrefMatches(c) && textMatches(c)) || visible.find((c) => hrefMatches(c)) || null;
    }
    if (!el && queryText) {
      el = visible.find((c) => labelOf(c) === queryText) || visible.find((c) => textMatches(c)) || null;
    }
  }
  if (!el) return { success: false, error: "No matching DOM element was found to click (element moved or no longer matches)." };
  el.scrollIntoView({ behavior: "instant", block: "center", inline: "center" });
  if (typeof el.focus === "function") el.focus();
  // Dispatch pointer/mouse sequence before native click so React/WebComponents/custom tabs respond reliably.
  const rect = el.getBoundingClientRect();
  const cx = Math.round(rect.left + rect.width / 2);
  const cy = Math.round(rect.top + rect.height / 2);
  const evtOpts = { bubbles: true, cancelable: true, view: window, clientX: cx, clientY: cy, button: 0 };
  try { el.dispatchEvent(new PointerEvent("pointerdown", evtOpts)); } catch { /* ignore */ }
  try { el.dispatchEvent(new MouseEvent("mousedown", evtOpts)); } catch { /* ignore */ }
  try { el.dispatchEvent(new PointerEvent("pointerup", evtOpts)); } catch { /* ignore */ }
  try { el.dispatchEvent(new MouseEvent("mouseup", evtOpts)); } catch { /* ignore */ }
  if (typeof el.click === "function") el.click();
  else el.dispatchEvent(new MouseEvent("click", evtOpts));
  if (el.tagName === "VIDEO" && el.paused) {
    try { el.play().catch(() => {}); } catch { /* ignore */ }
  }
  const label = (el.getAttribute("aria-label") || el.getAttribute("title") || el.innerText || el.tagName).replace(/\s+/g, " ").trim().slice(0, 80);
  return { success: true, clicked: label, href: (el.getAttribute("href") || "").slice(0, 140), url: location.href, title: document.title };
}

function domSelect(wantedId, wantedOption, wantedLabel) {
  const queryOneDeep = (sel, root = document) => {
    const direct = root.querySelector(sel);
    if (direct) return direct;
    for (const n of root.querySelectorAll("*")) {
      if (n.shadowRoot) {
        const found = queryOneDeep(sel, n.shadowRoot);
        if (found) return found;
      }
    }
    return null;
  };
  const queryAllDeep = (sel, root = document) => {
    const out = [];
    const seen = new Set();
    const visit = (node) => {
      if (!node || typeof node.querySelectorAll !== "function") return;
      for (const m of node.querySelectorAll(sel)) {
        if (!seen.has(m)) { seen.add(m); out.push(m); }
      }
      for (const n of node.querySelectorAll("*")) {
        if (n.shadowRoot) visit(n.shadowRoot);
      }
    };
    visit(root);
    return out;
  };
  const optQuery = String(wantedOption || "").replace(/\s+/g, " ").trim().toLowerCase();
  const lblQuery = String(wantedLabel || "").replace(/\s+/g, " ").trim().toLowerCase();
  if (!optQuery) return { success: false, error: "web.select requires an 'option' value." };

  let el = wantedId ? queryOneDeep(`[data-nova-id="${CSS.escape(String(wantedId))}"]`) : null;
  if (el && el.tagName !== "SELECT") {
    el = el.closest("select") || el.querySelector("select");
  }
  if (!el) {
    const selects = queryAllDeep("select").filter((s) => {
      const r = s.getBoundingClientRect();
      return r.width >= 4 && r.height >= 4;
    });
    if (lblQuery) {
      el = selects.find((s) => {
        const l = (s.getAttribute("aria-label") || s.getAttribute("name") || s.id || "").toLowerCase();
        return l.includes(lblQuery);
      }) || null;
    }
    if (!el) {
      el = selects.find((s) => Array.from(s.options).some((o) => o.text.trim().toLowerCase().includes(optQuery))) || null;
    }
  }
  if (!el || el.tagName !== "SELECT") {
    return { success: false, error: "No matching <select> dropdown element was found." };
  }

  const options = Array.from(el.options);
  const match =
    options.find((o) => o.text.replace(/\s+/g, " ").trim().toLowerCase() === optQuery) ||
    options.find((o) => o.text.replace(/\s+/g, " ").trim().toLowerCase().includes(optQuery)) ||
    options.find((o) => String(o.value || "").trim().toLowerCase() === optQuery);

  if (!match) {
    return {
      success: false,
      error: `Option '${wantedOption}' not found. Available: ${options.slice(0, 10).map((o) => o.text.trim()).join(", ")}`
    };
  }

  el.scrollIntoView({ behavior: "instant", block: "center" });
  el.focus();
  el.value = match.value;
  match.selected = true;
  el.dispatchEvent(new Event("input", { bubbles: true }));
  el.dispatchEvent(new Event("change", { bubbles: true }));
  return {
    success: true,
    selected: match.text.replace(/\s+/g, " ").trim(),
    value: match.value,
    url: location.href,
    title: document.title
  };
}

function domType(wantedId, newVal, replace, submit) {
  const queryOneDeep = (sel, root = document) => {
    const direct = root.querySelector(sel);
    if (direct) return direct;
    for (const n of root.querySelectorAll("*")) {
      if (n.shadowRoot) {
        const found = queryOneDeep(sel, n.shadowRoot);
        if (found) return found;
      }
    }
    return null;
  };
  let active = document.activeElement;
  while (active && active.shadowRoot && active.shadowRoot.activeElement) active = active.shadowRoot.activeElement;

  let el = wantedId ? queryOneDeep(`[data-nova-id="${CSS.escape(String(wantedId))}"]`) : active;
  if (!el || (el.tagName !== "INPUT" && el.tagName !== "TEXTAREA" && !el.isContentEditable)) {
    el = queryOneDeep('input[type="search"], input[role="combobox"], input[name*="search" i], input[aria-label*="search" i], input:not([type="hidden"]):not([type="checkbox"]):not([type="radio"]):not([type="submit"]), textarea, [contenteditable="true"]');
  }
  if (!el) return { success: false, error: "No editable DOM input element was found." };

  el.scrollIntoView({ behavior: "instant", block: "center" });
  el.focus();

  if (el.isContentEditable) {
    el.textContent = replace ? newVal : (el.textContent || "") + newVal;
    el.dispatchEvent(new InputEvent("input", { bubbles: true, data: newVal }));
  } else {
    const proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
    const setter = Object.getOwnPropertyDescriptor(proto, "value")?.set;
    const finalVal = replace ? newVal : String(el.value || "") + newVal;
    if (setter) setter.call(el, finalVal);
    else el.value = finalVal;
    el.dispatchEvent(new Event("input", { bubbles: true }));
    el.dispatchEvent(new Event("change", { bubbles: true }));
  }

  if (submit) {
    const opts = { key: "Enter", code: "Enter", keyCode: 13, which: 13, bubbles: true, cancelable: true };
    el.dispatchEvent(new KeyboardEvent("keydown", opts));
    el.dispatchEvent(new KeyboardEvent("keypress", opts));
    el.dispatchEvent(new KeyboardEvent("keyup", opts));
    if (el.form && typeof el.form.requestSubmit === "function") el.form.requestSubmit();
    else if (el.form && typeof el.form.submit === "function") el.form.submit();
  }

  return { success: true, applied: true, value: el.isContentEditable ? el.textContent : el.value, submitted: submit };
}

// Keep MV3 service worker connected to Nova.MacAgent.
chrome.runtime.onInstalled.addListener(() => {
  chrome.alarms.create(KEEPALIVE_ALARM, { periodInMinutes: 0.5 });
  connect();
});

chrome.runtime.onStartup.addListener(() => {
  chrome.alarms.create(KEEPALIVE_ALARM, { periodInMinutes: 0.5 });
  connect();
});

chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name !== KEEPALIVE_ALARM) return;
  if (isConnected()) {
    try { ws.send(JSON.stringify({ type: "ping" })); } catch { /* ignore */ }
  } else {
    connect();
  }
});

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg?.type === "status") {
    sendResponse({ connected: isConnected(), url: BRIDGE_URL });
    return true;
  }
  if (msg?.type === "reconnect") {
    connect();
    sendResponse({ ok: true });
    return true;
  }
});

chrome.alarms.create(KEEPALIVE_ALARM, { periodInMinutes: 0.5 });
connect();
