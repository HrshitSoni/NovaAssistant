using System.Text.Json;
using System.Text.RegularExpressions;
using Nova.Core.Commands;
using Nova.Core.Computer;
using Nova.Server.Knowledge.Applications;

namespace Nova.Server.AI.Agent.Engine;

/// <summary>
/// Translates generic web.* DOM observations (from CDP) into Nova's unified
/// AccessibilityObservation / NovaCommand model so the planner, ActionGate,
/// SubgoalVerifier, and NavigationEvidence work identically over DOM or AX.
/// </summary>
public static class WebDomAdapter
{
    public const string DomSubRolePrefix = "dom:";

    public static bool TryParseObservation(
        string? json,
        InstalledApplication app,
        DateTime capturedAtUtc,
        out AccessibilityObservation observation)
    {
        observation = new AccessibilityObservation();
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True) return false;

            var url = GetString(root, "url");
            var title = GetString(root, "title");
            var mediaPlaying = root.TryGetProperty("mediaPlaying", out var mp) && mp.ValueKind == JsonValueKind.True;
            var scrollY = GetInt(root, "scrollY");
            var maxScrollY = GetInt(root, "maxScrollY");

            var elements = new List<AccessibilityElement>
            {
                new()
                {
                    Role = "AXWindow",
                    Title = string.IsNullOrWhiteSpace(title) ? app.Name : $"{title} - {app.Name}",
                    Value = url,
                    Description = mediaPlaying ? "media playing" : string.Empty,
                    Enabled = true,
                    Depth = 0
                },
                new()
                {
                    Role = "AXTextField",
                    SubRole = "dom:url",
                    Title = "Address and search bar",
                    Value = url,
                    Enabled = true,
                    Depth = 1
                }
            };

            if (root.TryGetProperty("elements", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var id = item.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var idNum) ? idNum : 0;
                    if (id <= 0) continue;

                    var tag = GetString(item, "tag");
                    var ariaRole = GetString(item, "role");
                    var inputType = GetString(item, "type");
                    var text = GetString(item, "text");
                    var value = GetString(item, "value");
                    var href = GetString(item, "href");
                    var ctx = GetString(item, "ctx");
                    var focused = item.TryGetProperty("focused", out var f) && f.ValueKind == JsonValueKind.True;
                    var selected = item.TryGetProperty("selected", out var sel) && sel.ValueKind == JsonValueKind.True;
                    var inMain = item.TryGetProperty("inMain", out var im) && im.ValueKind == JsonValueKind.True;

                    if (item.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                    {
                        var optList = new List<string>();
                        foreach (var o in opts.EnumerateArray())
                        {
                            if (o.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(o.GetString()))
                                optList.Add(o.GetString()!.Trim());
                        }
                        if (optList.Count > 0)
                        {
                            var optsSummary = "options: " + string.Join(" | ", optList.Take(10));
                            ctx = string.IsNullOrWhiteSpace(ctx) ? optsSummary : $"{optsSummary}; {ctx}";
                        }
                    }

                    var mappedRole = MapRole(tag, ariaRole, inputType);
                    elements.Add(new AccessibilityElement
                    {
                        Role = mappedRole,
                        SubRole = DomSubRolePrefix + id,
                        Title = text,
                        Description = !string.IsNullOrWhiteSpace(href)
                            ? href
                            : tag.Equals("video", StringComparison.OrdinalIgnoreCase)
                                ? (mediaPlaying ? "video playing" : "video player")
                                : string.Empty,
                        Value = value,
                        Context = ctx,
                        InMainContent = inMain,
                        Enabled = true,
                        Focused = focused,
                        Selected = selected,
                        Actions = new List<string> { "AXPress" },
                        Depth = 2,
                        X = GetInt(item, "x"),
                        Y = GetInt(item, "y"),
                        Width = GetInt(item, "width"),
                        Height = GetInt(item, "height")
                    });
                }
            }

            observation = new AccessibilityObservation
            {
                Application = app.Name,
                BundleId = app.BundleId,
                CapturedAt = capturedAtUtc,
                ScrollY = scrollY,
                MaxScrollY = maxScrollY,
                Elements = elements
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryBuildWebCommand(
        NovaAgentAction action,
        AccessibilityElement? targetElement,
        string subgoalGoal,
        out NovaCommand command)
    {
        command = new NovaCommand();
        var type = action.Type ?? string.Empty;

        var domId = ExtractDomId(targetElement);

        if (SelectorQuery.IsSelectOption(type) && domId is not null)
        {
            var option = ReadArg(action, "option");
            if (string.IsNullOrWhiteSpace(option)) option = ReadArg(action, "value");
            command = new NovaCommand
            {
                Type = "web.select",
                Arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["id"] = domId,
                    ["option"] = option,
                    ["label"] = targetElement?.Title ?? string.Empty
                }
            };
            return true;
        }

        if (SelectorQuery.IsPress(type) && domId is not null)
        {
            var clickArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = domId,
                ["text"] = targetElement?.Title ?? string.Empty
            };
            var desc = targetElement?.Description?.Trim() ?? string.Empty;
            if (desc.StartsWith("/", StringComparison.Ordinal) ||
                desc.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                desc.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                clickArgs["href"] = desc;
            }
            command = new NovaCommand
            {
                Type = "web.click",
                Arguments = clickArgs
            };
            return true;
        }

        if (SelectorQuery.IsValueAction(type))
        {
            // Address bar navigation goes via web.navigate ONLY when the value actually looks
            // like a URL or domain. Never turn plain search terms like "San Francisco" into
            // "https://San Francisco".
            if (string.Equals(targetElement?.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase))
            {
                var url = ReadArg(action, "value");
                if (string.IsNullOrWhiteSpace(url)) url = ReadArg(action, "text");
                if (LooksLikeNavigableUrl(url))
                {
                    command = new NovaCommand
                    {
                        Type = "web.navigate",
                        Arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["url"] = url.Trim(),
                            ["newTab"] = "true"
                        }
                    };
                    return true;
                }
            }

            if (domId is not null)
            {
                var value = ReadArg(action, "value");
                if (string.IsNullOrEmpty(value)) value = ReadArg(action, "text");
                command = new NovaCommand
                {
                    Type = "web.type",
                    Arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["id"] = domId,
                        ["value"] = value,
                        ["replace"] = ShouldReplaceField(subgoalGoal) ? "true" : "false",
                        ["submit"] = (IsSearchGoal(subgoalGoal) || IsSearchField(targetElement)) ? "true" : "false"
                    }
                };
                return true;
            }
        }

        if (type.Equals("computer.type", StringComparison.OrdinalIgnoreCase))
        {
            var text = ReadArg(action, "text");
            command = new NovaCommand
            {
                Type = "web.type",
                Arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["value"] = text,
                    ["replace"] = ShouldReplaceField(subgoalGoal) ? "true" : "false",
                    ["submit"] = "false"
                }
            };
            return true;
        }

        if (type.Equals("computer.scroll", StringComparison.OrdinalIgnoreCase))
        {
            var rawAmount = ReadScalarArg(action, "amount");
            var direction = ReadArg(action, "direction");
            var pixels = 500;
            if (int.TryParse(rawAmount, out var n) && n != 0)
            {
                if (n < 0 && string.IsNullOrWhiteSpace(direction))
                    direction = "up";
                var abs = Math.Abs(n);
                // Planner scroll uses line units (-10..10); convert small values to comfortable pixels.
                pixels = abs <= 20 ? Math.Clamp(abs * 60, 120, 1200) : Math.Clamp(abs, 60, 2000);
            }
            command = new NovaCommand
            {
                Type = "web.scroll",
                Arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["amount"] = pixels.ToString(),
                    ["direction"] = string.IsNullOrWhiteSpace(direction) ? "down" : direction.Trim().ToLowerInvariant()
                }
            };
            return true;
        }

        return false;
    }

    public static bool ShouldReplaceField(string? subgoalGoal) =>
        string.IsNullOrWhiteSpace(subgoalGoal) ||
        !Regex.IsMatch(subgoalGoal, @"\b(?:append|add\s+to|after\s+existing|at\s+the\s+end)\b", RegexOptions.IgnoreCase);

    private static bool IsSearchField(AccessibilityElement? element) =>
        element is not null &&
        !string.Equals(element.SubRole, "dom:url", StringComparison.OrdinalIgnoreCase) &&
        (element.Role.Equals("AXSearchField", StringComparison.OrdinalIgnoreCase) ||
         element.Title.Contains("search", StringComparison.OrdinalIgnoreCase) ||
         element.Description.Contains("search", StringComparison.OrdinalIgnoreCase));

    private static bool IsSearchGoal(string? subgoalGoal) =>
        !string.IsNullOrWhiteSpace(subgoalGoal) &&
        Regex.IsMatch(subgoalGoal, @"\b(?:search|find|look\s+up|query)\b", RegexOptions.IgnoreCase);

    internal static bool LooksLikeNavigableUrl(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Any(char.IsWhiteSpace)) return false;
        if (Regex.IsMatch(trimmed, @"^localhost(?::\d+)?(?:/\S*)?$", RegexOptions.IgnoreCase))
            return true;
        return NovaAgent.TryNormalizeHttpUrl(trimmed, out _);
    }

    private static string? ExtractDomId(AccessibilityElement? element)
    {
        var subRole = element?.SubRole ?? string.Empty;
        if (!subRole.StartsWith(DomSubRolePrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = subRole[DomSubRolePrefix.Length..];
        return int.TryParse(rest, out _) ? rest : null;
    }

    private static string MapRole(string tag, string ariaRole, string inputType)
    {
        if (ariaRole.Equals("searchbox", StringComparison.OrdinalIgnoreCase) ||
            inputType.Equals("search", StringComparison.OrdinalIgnoreCase))
            return "AXSearchField";
        if (tag.Equals("select", StringComparison.OrdinalIgnoreCase))
            return "AXPopUpButton";
        if (ariaRole.Equals("combobox", StringComparison.OrdinalIgnoreCase))
            return "AXComboBox";
        if (tag.Equals("input", StringComparison.OrdinalIgnoreCase))
        {
            if (inputType.Equals("checkbox", StringComparison.OrdinalIgnoreCase)) return "AXCheckBox";
            if (inputType.Equals("radio", StringComparison.OrdinalIgnoreCase)) return "AXRadioButton";
            if (inputType.Equals("submit", StringComparison.OrdinalIgnoreCase) ||
                inputType.Equals("button", StringComparison.OrdinalIgnoreCase)) return "AXButton";
            return "AXTextField";
        }
        if (tag.Equals("textarea", StringComparison.OrdinalIgnoreCase) ||
            ariaRole.Equals("textbox", StringComparison.OrdinalIgnoreCase))
            return "AXTextField";
        if (ariaRole.Equals("tab", StringComparison.OrdinalIgnoreCase))
            return "AXTab";
        if (ariaRole.Equals("checkbox", StringComparison.OrdinalIgnoreCase) ||
            ariaRole.Equals("switch", StringComparison.OrdinalIgnoreCase))
            return "AXCheckBox";
        if (ariaRole.Equals("radio", StringComparison.OrdinalIgnoreCase))
            return "AXRadioButton";
        if (ariaRole.Equals("option", StringComparison.OrdinalIgnoreCase) ||
            ariaRole.Equals("menuitem", StringComparison.OrdinalIgnoreCase))
            return "AXMenuItem";
        if (tag.Equals("a", StringComparison.OrdinalIgnoreCase) ||
            ariaRole.Equals("link", StringComparison.OrdinalIgnoreCase))
            return "AXLink";
        if (tag.Equals("button", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("summary", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("th", StringComparison.OrdinalIgnoreCase) ||
            ariaRole.Equals("button", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("video", StringComparison.OrdinalIgnoreCase))
            return "AXButton";
        return "AXGroup";
    }

    private static string ReadArg(NovaAgentAction action, string key) =>
        action.Arguments.TryGetValue(key, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() ?? string.Empty
            : string.Empty;

    private static string ReadScalarArg(NovaAgentAction action, string key)
    {
        if (!action.Arguments.TryGetValue(key, out var val)) return string.Empty;
        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString() ?? string.Empty,
            JsonValueKind.Number => val.GetRawText(),
            _ => string.Empty
        };
    }

    private static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;

    private static int GetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v)
            ? v
            : 0;
}
