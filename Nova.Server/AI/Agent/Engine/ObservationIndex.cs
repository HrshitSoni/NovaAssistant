using System.Security.Cryptography;
using System.Text;
using Nova.Core.Computer;

namespace Nova.Server.AI.Agent.Engine;

/// <summary>
/// An immutable, indexed view of one accessibility observation. The index of an
/// element in <see cref="Elements"/> is its stable id for the planner during the
/// turn that observation was current. Hierarchy is derived from the inspector's
/// pre-order traversal plus depth.
/// </summary>
public sealed class ObservationIndex
{
    public AccessibilityObservation Observation { get; }
    public IReadOnlyList<AccessibilityElement> Elements { get; }
    public int[] Parent { get; }
    public string[] Identity { get; }
    public string Fingerprint { get; }
    public int Generation { get; }
    public DateTime CapturedAtUtc { get; }

    /// <summary>Element budget used for this inspection.</summary>
    public int RequestedMax { get; }

    /// <summary>True when the inspector returned as many elements as it was allowed to, so more may exist.</summary>
    public bool Truncated => Elements.Count >= RequestedMax;

    private readonly HashSet<string> _identityWithFlags;

    private ObservationIndex(AccessibilityObservation observation, int generation, int requestedMax)
    {
        Observation = observation;
        Elements = observation.Elements;
        Generation = generation;
        RequestedMax = requestedMax;
        CapturedAtUtc = observation.CapturedAt;

        var count = Elements.Count;
        Parent = new int[count];
        Identity = new string[count];
        var stack = new Stack<int>();
        for (var i = 0; i < count; i++)
        {
            var element = Elements[i];
            while (stack.Count > 0 && Elements[stack.Peek()].Depth >= element.Depth)
                stack.Pop();
            Parent[i] = stack.Count > 0 ? stack.Peek() : -1;
            stack.Push(i);
            Identity[i] = IdentityOf(element);
        }

        _identityWithFlags = new HashSet<string>(
            Enumerable.Range(0, count).Select(i => FlaggedIdentity(i)), StringComparer.Ordinal);
        Fingerprint = Hash(string.Join("\n", Enumerable.Range(0, count).Select(i => FlaggedIdentity(i))));
    }

    public static ObservationIndex Create(AccessibilityObservation observation, int generation, int requestedMax) =>
        new(observation, generation, requestedMax);

    public static string IdentityOf(AccessibilityElement e) =>
        string.Join("\u001f", e.Depth, e.Role, e.SubRole,
            TextNormalizer.Fold(e.Title), TextNormalizer.Fold(e.Description), TextNormalizer.Fold(e.Value));

    /// <summary>Identity ignoring depth and value: "the same logical control or row".</summary>
    public static string LogicalIdentityOf(AccessibilityElement e) =>
        string.Join("\u001f", e.Role, TextNormalizer.Fold(e.Title), TextNormalizer.Fold(e.Description));

    private string FlaggedIdentity(int i)
    {
        var e = Elements[i];
        return Identity[i] + "\u001f" + (e.Enabled ? "1" : "0") + (e.Focused ? "1" : "0") + (e.Selected ? "1" : "0");
    }

    public static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }

    public string LabelOf(int index)
    {
        var e = Elements[index];
        var label = !string.IsNullOrWhiteSpace(e.Title) ? e.Title
            : !string.IsNullOrWhiteSpace(e.Description) ? e.Description
            : e.Value;
        label = TextNormalizer.Compact(label, 48);
        return string.IsNullOrEmpty(label) ? e.Role : $"{e.Role} '{label}'";
    }

    public bool IsUnderMenuBar(int index)
    {
        for (var p = index; p >= 0; p = Parent[p])
        {
            var role = Elements[p].Role;
            if (role.Equals("AXMenuBar", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Nearest labelled ancestor, to disambiguate otherwise identical controls.</summary>
    public string AncestorLabel(int index)
    {
        for (var p = Parent[index]; p >= 0; p = Parent[p])
        {
            var e = Elements[p];
            if (!string.IsNullOrWhiteSpace(e.Title) || !string.IsNullOrWhiteSpace(e.Description))
                return LabelOf(p);
        }
        return string.Empty;
    }

    /// <summary>Indexes of elements that are new, or changed in value/focus/selection/enabled state, relative to <paramref name="baseline"/>.</summary>
    public HashSet<int> NewOrChangedSince(ObservationIndex? baseline)
    {
        var result = new HashSet<int>();
        if (baseline is null) return result;
        for (var i = 0; i < Elements.Count; i++)
        {
            if (!baseline._identityWithFlags.Contains(FlaggedIdentity(i)))
                result.Add(i);
        }
        return result;
    }

    public int IndexOfIdentity(string identity)
    {
        for (var i = 0; i < Identity.Length; i++)
            if (string.Equals(Identity[i], identity, StringComparison.Ordinal)) return i;
        return -1;
    }
}
