using System.Diagnostics;

namespace Nova.Server.Knowledge.Applications;

public class MacApplicationRegistry : IMacApplicationRegistry
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    private IReadOnlyList<InstalledApplication>? _cache;

    public async Task<IReadOnlyList<InstalledApplication>> GetApplicationsAsync(
        CancellationToken cancellationToken = default)
    {
        if (_cache is not null)
            return _cache;

        await _lock.WaitAsync(cancellationToken);

        try
        {
            if (_cache is not null)
                return _cache;

            var applications =
                new Dictionary<string, InstalledApplication>(
                    StringComparer.OrdinalIgnoreCase);

            foreach (var root in GetApplicationRoots())
            {
                if (!Directory.Exists(root))
                    continue;

                foreach (var appPath in Directory.EnumerateDirectories(
                    root,
                    "*.app",
                    SearchOption.TopDirectoryOnly))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var application =
                        ReadApplication(appPath);

                    if (application is null)
                        continue;

                    var key =
                        string.IsNullOrWhiteSpace(application.BundleId)
                            ? application.Name
                            : application.BundleId;

                    if (!applications.ContainsKey(key))
                        applications[key] = application;
                }
            }

            _cache =
                applications.Values
                    .OrderBy(a => a.Name)
                    .ToList();

            return _cache;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<InstalledApplication?> FindApplicationAsync(
        string application,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(application))
            return null;

        var applications =
            await GetApplicationsAsync(cancellationToken);

        return applications.FirstOrDefault(
            app =>
                app.Name.Equals(
                    application,
                    StringComparison.OrdinalIgnoreCase)
                ||
                app.BundleId.Equals(
                    application,
                    StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> GetApplicationRoots()
    {
        yield return "/Applications";
        yield return "/System/Applications";
        yield return "/System/Library/CoreServices";

        var home =
            Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile);

        if (!string.IsNullOrWhiteSpace(home))
            yield return Path.Combine(home, "Applications");
    }

    private static InstalledApplication? ReadApplication(
        string appPath)
    {
        try
        {
            var plistPath =
                Path.Combine(
                    appPath,
                    "Contents",
                    "Info.plist");

            if (!File.Exists(plistPath))
                return null;

            var bundleId =
                ReadPlistValue(
                    plistPath,
                    "CFBundleIdentifier");

            var name =
                ReadPlistValue(
                    plistPath,
                    "CFBundleDisplayName");

            if (string.IsNullOrWhiteSpace(name))
            {
                name =
                    ReadPlistValue(
                        plistPath,
                        "CFBundleName");
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                name =
                    Path.GetFileNameWithoutExtension(
                        appPath);
            }

            var version =
                ReadPlistValue(
                    plistPath,
                    "CFBundleShortVersionString");

            return new InstalledApplication
            {
                Name = name ?? string.Empty,
                BundleId = bundleId ?? string.Empty,
                Path = appPath,
                Version = version ?? string.Empty
            };
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadPlistValue(
        string plistPath,
        string key)
    {
        var process =
            new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "/usr/libexec/PlistBuddy",
                    ArgumentList =
                    {
                        "-c",
                        $"Print :{key}",
                        plistPath
                    },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

        process.Start();

        var output =
            process.StandardOutput
                .ReadToEnd()
                .Trim();

        process.WaitForExit();

        return process.ExitCode == 0
            ? output
            : null;
    }
}
