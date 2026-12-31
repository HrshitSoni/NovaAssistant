using System.Reflection;

namespace Nova.Server.Diagnostics;

/// <summary>Identifies the running server binary so a stale process can be detected.</summary>
public static class BuildInfo
{
    private static readonly string AssemblyPath = typeof(BuildInfo).Assembly.Location;

    public static string Version { get; } =
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(BuildInfo).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    /// <summary>Write time of the server assembly when this process loaded it.</summary>
    public static DateTime BuiltAtUtc { get; } = SafeWriteTime(AssemblyPath) ?? DateTime.MinValue;

    public static DateTime StartedAtUtc { get; } = DateTime.UtcNow;

    public static string Describe() => $"{Version} (built {BuiltAtUtc:yyyy-MM-dd HH:mm:ss}Z)";

    /// <summary>
    /// True when the server assembly on disk was rebuilt after this process loaded it, i.e.
    /// the running server is serving an old binary.
    /// </summary>
    public static bool IsStale(out DateTime onDiskUtc)
    {
        onDiskUtc = SafeWriteTime(AssemblyPath) ?? BuiltAtUtc;
        return onDiskUtc > BuiltAtUtc.AddSeconds(1);
    }

    private static DateTime? SafeWriteTime(string path)
    {
        try
        {
            return string.IsNullOrWhiteSpace(path) || !File.Exists(path) ? null : File.GetLastWriteTimeUtc(path);
        }
        catch (IOException)
        {
            return null;
        }
    }
}
