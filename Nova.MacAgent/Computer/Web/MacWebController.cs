using System.Text.Json;

namespace Nova.MacAgent.Computer.Web;

/// <summary>
/// Generic web.* DOM controller over Chrome DevTools Protocol (CDP).
/// Operates on standard HTML/ARIA elements (links, buttons, inputs, media) on any website,
/// with zero site-specific selectors or hardcoding.
/// </summary>
public sealed class MacWebController
{
    private readonly CdpClient _cdp;
    private readonly WebExtensionBridge? _bridge;

    public MacWebController(CdpClient? cdp = null, WebExtensionBridge? bridge = null)
    {
        _cdp = cdp ?? new CdpClient();
        _bridge = bridge;
    }

    public async Task<(bool Ok, string Payload)> ExecuteAsync(
        string commandType,
        IReadOnlyDictionary<string, string> arguments,
        CancellationToken cancellationToken = default)
    {
        // Priority 1: Nova Browser Extension (works in normal logged-in browser tabs, zero CLI flags).
        if (_bridge is { IsConnected: true })
            return await _bridge.SendAsync(commandType, arguments, cancellationToken);

        // Priority 2: CDP (--remote-debugging-port=9222).
        try
        {
            return commandType.ToLowerInvariant() switch
            {
                "web.status" => await StatusAsync(cancellationToken),
                "web.navigate" => await NavigateAsync(arguments, cancellationToken),
                "web.inspect" => await InspectAsync(arguments, cancellationToken),
                "web.click" => await ClickAsync(arguments, cancellationToken),
                "web.select" => await SelectAsync(arguments, cancellationToken),
                "web.type" => await TypeAsync(arguments, cancellationToken),
                "web.read" => await ReadAsync(arguments, cancellationToken),
                "web.switch_tab" => await SwitchTabAsync(arguments, cancellationToken),
                "web.back" => await HistoryNavigateAsync(-1, arguments, cancellationToken),
                "web.forward" => await HistoryNavigateAsync(1, arguments, cancellationToken),
                "web.scroll" => await ScrollAsync(arguments, cancellationToken),
                _ => (false, Json(new { success = false, error = $"Unknown web command '{commandType}'." }))
            };
        }
        catch (HttpRequestException)
        {
            return (false, Json(new
            {
                success = false,
                available = false,
                port = _cdp.Port,
                bridgePort = _bridge?.Port ?? 5065,
                error = $"Neither the Nova Browser Extension (ws://127.0.0.1:{_bridge?.Port ?? 5065}/ws) nor CDP (port {_cdp.Port}) is connected. " +
                        "Load Nova.BrowserExtension in your browser for DOM inspection, or Nova will use Accessibility fallback."
            }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Json(new { success = false, error = ex.Message }));
        }
    }

    private async Task<(bool Ok, string Payload)> StatusAsync(CancellationToken ct)
    {
        var targets = await _cdp.ListTargetsAsync(ct);
        return (true, Json(new
        {
            success = true,
            available = true,
            port = _cdp.Port,
            tabCount = targets.Count,
            tabs = targets.Take(10).Select(t => new { t.Id, t.Title, t.Url }).ToArray()
        }));
    }

    private async Task<(bool Ok, string Payload)> NavigateAsync(IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        var url = Get(args, "url");
        if (string.IsNullOrWhiteSpace(url))
            return (false, Json(new { success = false, error = "web.navigate requires a 'url' argument." }));

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url;

        var target = await RequireTargetAsync(args, ct);
        await _cdp.SendAsync(target, "Page.navigate", new { url }, ct);
        await Task.Delay(400, ct);

        var meta = await _cdp.EvaluateJsonAsync(
            target,
            "({ url: location.href, title: document.title, readyState: document.readyState })",
            ct);
        return (true, Json(new { success = true, navigated = url, page = meta }));
    }

    private async Task<(bool Ok, string Payload)> InspectAsync(IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        var max = int.TryParse(Get(args, "maxElements"), out var parsed) ? Math.Clamp(parsed, 10, 300) : 80;
        var target = await RequireTargetAsync(args, ct);

        var script = $$"""
            (() => {
              const queryAllDeep = (sel, root = document) => {
                const res = [];
                const seen = new Set();
                const visit = node => {
                  if (!node || typeof node.querySelectorAll !== 'function') return;
                  for (const m of node.querySelectorAll(sel)) { if (!seen.has(m)) { seen.add(m); res.push(m); } }
                  for (const n of node.querySelectorAll('*')) { if (n.shadowRoot) visit(n.shadowRoot); }
                };
                visit(root);
                return res;
              };
              let deepActive = document.activeElement;
              while (deepActive && deepActive.shadowRoot && deepActive.shadowRoot.activeElement) deepActive = deepActive.shadowRoot.activeElement;
              for (const old of queryAllDeep('[data-nova-id]')) old.removeAttribute('data-nova-id');
              const selector = 'a[href], button, input, textarea, select, [role="button"], [role="link"], [role="textbox"], [role="searchbox"], [role="tab"], [role="menuitem"], [contenteditable="true"], video';
              const nodes = queryAllDeep(selector);
              const vh = window.innerHeight || 900;
              const vw = window.innerWidth || 1440;
              const out = [];
              let nextId = 1;
              for (const el of nodes) {
                if (out.length >= {{max}}) break;
                const style = window.getComputedStyle(el);
                if (!style || style.display === 'none' || style.visibility === 'hidden' || parseFloat(style.opacity || '1') === 0) continue;
                const rect = el.getBoundingClientRect();
                if (rect.width < 4 || rect.height < 4) continue;
                if (rect.bottom < -vh || rect.top > vh * 2.5 || rect.right < -vw || rect.left > vw * 2) continue;
                const tag = el.tagName.toLowerCase();
                const role = el.getAttribute('role') || '';
                const inputType = (el.getAttribute('type') || '').toLowerCase();
                if (tag === 'input' && inputType === 'hidden') continue;
                const labelText = (tag === 'input' || tag === 'textarea') && el.labels && el.labels.length > 0
                  ? Array.from(el.labels).map(l => (l.innerText || l.textContent || '').replace(/\s+/g, ' ').trim()).filter(Boolean).join(' ')
                  : '';
                const rawText = (el.getAttribute('aria-label') || el.getAttribute('title') || el.getAttribute('placeholder') || labelText || el.innerText || el.textContent || '').replace(/\s+/g, ' ').trim();
                const val = (tag === 'input' || tag === 'textarea' || tag === 'select') ? String(el.value || '').trim() : '';
                if (!rawText && !val && tag !== 'input' && tag !== 'textarea' && tag !== 'video') continue;
                const id = nextId++;
                el.setAttribute('data-nova-id', String(id));
                out.push({
                  id,
                  tag,
                  role,
                  type: inputType,
                  text: rawText.slice(0, 100),
                  value: val.slice(0, 100),
                  href: (el.getAttribute('href') || '').slice(0, 120),
                  focused: deepActive === el,
                  x: Math.round(rect.left),
                  y: Math.round(rect.top),
                  width: Math.round(rect.width),
                  height: Math.round(rect.height)
                });
              }
              const mediaPlaying = Array.from(document.querySelectorAll('video, audio')).some(m => {
                if (m.paused || m.ended || m.readyState < 2 || m.currentTime <= 0.3) return false;
                if (m.muted || m.volume === 0) return false;
                if (m.tagName === 'VIDEO') {
                  const r = m.getBoundingClientRect();
                  if (r.width < 160 || r.height < 90) return false;
                }
                return true;
              });
              return {
                success: true,
                url: location.href,
                title: document.title,
                readyState: document.readyState,
                mediaPlaying,
                elements: out
              };
            })()
            """;

        var result = await _cdp.EvaluateJsonAsync(target, script, ct);
        return (true, result.ValueKind == JsonValueKind.Undefined
            ? Json(new { success = false, error = "DOM inspection returned no data." })
            : result.GetRawText());
    }

    private async Task<(bool Ok, string Payload)> ClickAsync(IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        var idStr = Get(args, "id");
        var text = Get(args, "text");
        var href = Get(args, "href");
        if (string.IsNullOrWhiteSpace(idStr) && string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(href))
            return (false, Json(new { success = false, error = "web.click requires 'id', 'text', or 'href'." }));

        var target = await RequireTargetAsync(args, ct);
        var idJson = JsonSerializer.Serialize(idStr);
        var textJson = JsonSerializer.Serialize(text);
        var hrefJson = JsonSerializer.Serialize(href);

        var script = $$"""
            (() => {
              const wantedId = {{idJson}};
              const wantedText = {{textJson}}.replace(/\s+/g, ' ').trim().toLowerCase();
              const wantedHref = {{hrefJson}}.trim();
              const labelOf = node => (node.getAttribute('aria-label') || node.getAttribute('title') || node.innerText || node.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase();
              const hrefMatches = node => {
                if (!wantedHref) return true;
                const h = (node.getAttribute('href') || '').trim();
                return Boolean(h) && (h === wantedHref || h.startsWith(wantedHref) || wantedHref.startsWith(h));
              };
              const textMatches = node => {
                if (!wantedText) return true;
                const lbl = labelOf(node);
                if (!lbl) return false;
                if (lbl.includes(wantedText) || wantedText.includes(lbl)) return true;
                const prefix = wantedText.slice(0, Math.min(24, wantedText.length));
                return prefix.length >= 4 && lbl.includes(prefix);
              };

              let el = wantedId ? document.querySelector(`[data-nova-id="${CSS.escape(wantedId)}"]`) : null;
              if (el && ((wantedHref && !hrefMatches(el)) || (!wantedHref && wantedText.length >= 3 && !textMatches(el)))) {
                el = null;
              }
              if (!el && (wantedHref || wantedText)) {
                const candidates = Array.from(document.querySelectorAll('a[href], button, [role="button"], [role="link"], [role="tab"], input[type="submit"], video'));
                const visible = candidates.filter(c => {
                  const style = window.getComputedStyle(c);
                  if (!style || style.display === 'none' || style.visibility === 'hidden') return false;
                  const r = c.getBoundingClientRect();
                  return r.width >= 4 && r.height >= 4;
                });
                if (wantedHref) {
                  el = visible.find(c => hrefMatches(c) && textMatches(c)) || visible.find(c => hrefMatches(c)) || null;
                }
                if (!el && wantedText) {
                  el = visible.find(c => labelOf(c) === wantedText) || visible.find(c => textMatches(c)) || null;
                }
              }
              if (!el) return { success: false, error: 'No matching DOM element was found to click (element moved or no longer matches).' };
              el.scrollIntoView({ behavior: 'instant', block: 'center', inline: 'center' });
              if (typeof el.focus === 'function') el.focus();
              const rect = el.getBoundingClientRect();
              const evtOpts = { bubbles: true, cancelable: true, view: window, clientX: Math.round(rect.left + rect.width / 2), clientY: Math.round(rect.top + rect.height / 2), button: 0 };
              try { el.dispatchEvent(new PointerEvent('pointerdown', evtOpts)); } catch {}
              try { el.dispatchEvent(new MouseEvent('mousedown', evtOpts)); } catch {}
              try { el.dispatchEvent(new PointerEvent('pointerup', evtOpts)); } catch {}
              try { el.dispatchEvent(new MouseEvent('mouseup', evtOpts)); } catch {}
              el.click();
              const label = (el.getAttribute('aria-label') || el.getAttribute('title') || el.innerText || el.tagName).replace(/\s+/g, ' ').trim().slice(0, 80);
              return { success: true, clicked: label, href: (el.getAttribute('href') || '').slice(0, 140), url: location.href, title: document.title };
            })()
            """;

        var result = await _cdp.EvaluateJsonAsync(target, script, ct);
        var ok = result.ValueKind == JsonValueKind.Object &&
                 result.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
        return (ok, result.GetRawText());
    }

    private async Task<(bool Ok, string Payload)> SelectAsync(IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        var idStr = Get(args, "id");
        var option = Get(args, "option");
        if (string.IsNullOrWhiteSpace(option)) option = Get(args, "value");
        var label = Get(args, "label");
        if (string.IsNullOrWhiteSpace(option))
            return (false, Json(new { success = false, error = "web.select requires an 'option' value." }));

        var target = await RequireTargetAsync(args, ct);
        var idJson = JsonSerializer.Serialize(idStr);
        var optJson = JsonSerializer.Serialize(option);
        var lblJson = JsonSerializer.Serialize(label);

        var script = $$"""
            (() => {
              const wantedId = {{idJson}};
              const optQuery = {{optJson}}.replace(/\s+/g, ' ').trim().toLowerCase();
              const lblQuery = {{lblJson}}.replace(/\s+/g, ' ').trim().toLowerCase();
              let el = wantedId ? document.querySelector(`[data-nova-id="${CSS.escape(wantedId)}"]`) : null;
              if (el && el.tagName !== 'SELECT') el = el.closest('select') || el.querySelector('select');
              if (!el) {
                const selects = Array.from(document.querySelectorAll('select')).filter(s => { const r = s.getBoundingClientRect(); return r.width >= 4 && r.height >= 4; });
                if (lblQuery) el = selects.find(s => (s.getAttribute('aria-label') || s.getAttribute('name') || s.id || '').toLowerCase().includes(lblQuery)) || null;
                if (!el) el = selects.find(s => Array.from(s.options).some(o => o.text.trim().toLowerCase().includes(optQuery))) || null;
              }
              if (!el || el.tagName !== 'SELECT') return { success: false, error: 'No matching <select> dropdown element was found.' };
              const options = Array.from(el.options);
              const match =
                options.find(o => o.text.replace(/\s+/g, ' ').trim().toLowerCase() === optQuery) ||
                options.find(o => o.text.replace(/\s+/g, ' ').trim().toLowerCase().includes(optQuery)) ||
                options.find(o => String(o.value || '').trim().toLowerCase() === optQuery);
              if (!match) return { success: false, error: `Option '${optQuery}' not found. Available: ${options.slice(0, 10).map(o => o.text.trim()).join(', ')}` };
              el.scrollIntoView({ behavior: 'instant', block: 'center' });
              el.focus();
              el.value = match.value;
              match.selected = true;
              el.dispatchEvent(new Event('input', { bubbles: true }));
              el.dispatchEvent(new Event('change', { bubbles: true }));
              return { success: true, selected: match.text.replace(/\s+/g, ' ').trim(), value: match.value, url: location.href, title: document.title };
            })()
            """;

        var result = await _cdp.EvaluateJsonAsync(target, script, ct);
        var ok = result.ValueKind == JsonValueKind.Object &&
                 result.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
        return (ok, result.GetRawText());
    }

    private async Task<(bool Ok, string Payload)> TypeAsync(IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        var value = Get(args, "value");
        if (string.IsNullOrEmpty(value)) value = Get(args, "text");
        var idStr = Get(args, "id");
        var replace = !string.Equals(Get(args, "replace"), "false", StringComparison.OrdinalIgnoreCase);
        var submit = string.Equals(Get(args, "submit"), "true", StringComparison.OrdinalIgnoreCase);

        var target = await RequireTargetAsync(args, ct);
        var idJson = JsonSerializer.Serialize(idStr);
        var valJson = JsonSerializer.Serialize(value);

        var script = $$"""
            (() => {
              const wantedId = {{idJson}};
              const newVal = {{valJson}};
              const replace = {{(replace ? "true" : "false")}};
              const submit = {{(submit ? "true" : "false")}};
              let el = wantedId ? document.querySelector(`[data-nova-id="${CSS.escape(wantedId)}"]`) : document.activeElement;
              if (!el || (el.tagName !== 'INPUT' && el.tagName !== 'TEXTAREA' && !el.isContentEditable)) {
                el = document.querySelector('input[type="search"], input[role="combobox"], input[name*="search" i], input[aria-label*="search" i], input:not([type="hidden"]):not([type="checkbox"]):not([type="radio"]):not([type="submit"]), textarea, [contenteditable="true"]');
              }
              if (!el) return { success: false, error: 'No editable DOM input element was found.' };
              el.scrollIntoView({ behavior: 'instant', block: 'center' });
              el.focus();
              if (el.isContentEditable) {
                el.textContent = replace ? newVal : (el.textContent || '') + newVal;
                el.dispatchEvent(new InputEvent('input', { bubbles: true, data: newVal }));
              } else {
                const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
                const finalVal = replace ? newVal : String(el.value || '') + newVal;
                if (setter) setter.call(el, finalVal);
                else el.value = finalVal;
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('change', { bubbles: true }));
              }
              if (submit) {
                const opts = { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true, cancelable: true };
                el.dispatchEvent(new KeyboardEvent('keydown', opts));
                el.dispatchEvent(new KeyboardEvent('keypress', opts));
                el.dispatchEvent(new KeyboardEvent('keyup', opts));
                if (el.form && typeof el.form.requestSubmit === 'function') el.form.requestSubmit();
                else if (el.form && typeof el.form.submit === 'function') el.form.submit();
              }
              return { success: true, applied: true, value: el.isContentEditable ? el.textContent : el.value, submitted: submit };
            })()
            """;

        var result = await _cdp.EvaluateJsonAsync(target, script, ct);
        var ok = result.ValueKind == JsonValueKind.Object &&
                 result.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
        return (ok, result.GetRawText());
    }

    private async Task<(bool Ok, string Payload)> ReadAsync(IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        var maxChars = int.TryParse(Get(args, "maxChars"), out var parsed) ? Math.Clamp(parsed, 200, 50000) : 8000;
        var selector = Get(args, "selector").Trim();
        var target = await RequireTargetAsync(args, ct);
        var selJson = JsonSerializer.Serialize(selector);

        var script = $$"""
            (() => {
              const sel = {{selJson}};
              const maxChars = {{maxChars}};
              let root = null;
              if (sel) {
                try { root = document.querySelector(sel); }
                catch (e) { return { success: false, error: `Invalid CSS selector '${sel}': ${e.message}` }; }
                if (!root) return { success: false, error: `No element matched selector '${sel}'.` };
              } else {
                const mainRoot = document.querySelector('main, [role="main"]');
                if (mainRoot) {
                  root = mainRoot;
                } else {
                  const articles = document.querySelectorAll('article');
                  root = articles.length === 1 ? articles[0] : document.body;
                }
              }
              const raw = String((root && root.innerText) || '').replace(/\r/g, '').replace(/[ \t]+/g, ' ').replace(/\n[ \t]+/g, '\n').replace(/\n{3,}/g, '\n\n').trim();
              const truncated = raw.length > maxChars;
              const text = truncated ? raw.slice(0, maxChars) : raw;
              return { success: true, title: document.title || '', url: location.href || '', text, truncated };
            })()
            """;

        var result = await _cdp.EvaluateJsonAsync(target, script, ct);
        var ok = result.ValueKind == JsonValueKind.Object &&
                 result.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
        return (ok, result.GetRawText());
    }

    private async Task<(bool Ok, string Payload)> SwitchTabAsync(IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        var wantedId = Get(args, "id").Trim();
        var wantedUrl = Get(args, "url").Trim();
        var wantedTitle = Get(args, "title").Trim();
        if (wantedId.Length == 0 && wantedUrl.Length == 0 && wantedTitle.Length == 0)
            return (false, Json(new { success = false, error = "web.switch_tab requires 'id', 'url', or 'title'." }));

        var targets = await _cdp.ListTargetsAsync(ct);
        CdpTarget? match = null;
        if (wantedId.Length > 0)
            match = targets.FirstOrDefault(t => t.Id.Equals(wantedId, StringComparison.OrdinalIgnoreCase));
        if (match is null && wantedUrl.Length > 0)
            match = targets.FirstOrDefault(t => t.Url.Contains(wantedUrl, StringComparison.OrdinalIgnoreCase));
        if (match is null && wantedTitle.Length > 0)
            match = targets.FirstOrDefault(t => t.Title.Contains(wantedTitle, StringComparison.OrdinalIgnoreCase));

        if (match is null)
            return (false, Json(new { success = false, error = "No matching browser tab was found." }));

        await _cdp.ActivateTargetAsync(match.Id, ct);
        return (true, Json(new { success = true, tabId = match.Id, url = match.Url, title = match.Title }));
    }

    internal static (string Text, bool Truncated) CapReadableText(string? raw, int maxChars)
    {
        var limit = Math.Clamp(maxChars, 200, 50000);
        var normalized = System.Text.RegularExpressions.Regex.Replace(raw ?? string.Empty, @"\s+", " ").Trim();
        if (normalized.Length <= limit) return (normalized, false);
        return (normalized[..limit], true);
    }

    private async Task<(bool Ok, string Payload)> HistoryNavigateAsync(int delta, IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        var direction = delta < 0 ? "back" : "forward";
        var target = await RequireTargetAsync(args, ct);
        var history = await _cdp.SendAsync(target, "Page.getNavigationHistory", null, ct);

        if (history.ValueKind != JsonValueKind.Object ||
            !history.TryGetProperty("currentIndex", out var idxProp) || !idxProp.TryGetInt32(out var currentIndex) ||
            !history.TryGetProperty("entries", out var entriesProp) || entriesProp.ValueKind != JsonValueKind.Array)
        {
            return (false, Json(new { success = false, error = "Could not read browser navigation history." }));
        }

        var entries = entriesProp.EnumerateArray().ToList();
        var nextIndex = currentIndex + delta;
        if (nextIndex < 0 || nextIndex >= entries.Count)
        {
            return (false, Json(new
            {
                success = false,
                error = delta < 0
                    ? "Cannot go back: already at the start of this tab's history."
                    : "Cannot go forward: already at the end of this tab's history."
            }));
        }

        var previousUrl = currentIndex >= 0 && currentIndex < entries.Count && entries[currentIndex].TryGetProperty("url", out var pu)
            ? pu.GetString() ?? string.Empty
            : string.Empty;
        var nextEntry = entries[nextIndex];
        var entryId = nextEntry.GetProperty("id").GetInt32();
        var nextUrl = nextEntry.TryGetProperty("url", out var nu) ? nu.GetString() ?? string.Empty : string.Empty;
        var nextTitle = nextEntry.TryGetProperty("title", out var nt) ? nt.GetString() ?? string.Empty : string.Empty;

        await _cdp.SendAsync(target, "Page.navigateToHistoryEntry", new { entryId }, ct);
        await Task.Delay(300, ct);

        return (true, Json(new
        {
            success = true,
            direction,
            previousUrl,
            url = nextUrl,
            title = nextTitle,
            tabId = target.Id
        }));
    }

    private async Task<(bool Ok, string Payload)> ScrollAsync(IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        var amount = int.TryParse(Get(args, "amount"), out var parsed) ? parsed : 500;
        if (string.Equals(Get(args, "direction"), "up", StringComparison.OrdinalIgnoreCase))
            amount = -Math.Abs(amount);
        var target = await RequireTargetAsync(args, ct);
        var result = await _cdp.EvaluateJsonAsync(
            target,
            $"(() => {{ window.scrollBy(0, {amount}); return {{ success: true, scrollY: Math.round(window.scrollY) }}; }})()",
            ct);
        return (true, result.GetRawText());
    }

    private async Task<CdpTarget> RequireTargetAsync(IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        var target = await _cdp.FindActivePageAsync(Get(args, "urlContains"), Get(args, "titleContains"), ct);
        return target ?? throw new InvalidOperationException("No open browser tab was found over CDP.");
    }

    private static string Get(IReadOnlyDictionary<string, string> args, string key) =>
        args.TryGetValue(key, out var value) ? value ?? string.Empty : string.Empty;

    private static string Json(object value) => JsonSerializer.Serialize(value);
}
