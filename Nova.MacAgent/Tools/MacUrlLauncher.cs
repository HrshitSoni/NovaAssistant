using System.Diagnostics;

namespace Nova.MacAgent.Tools;

public class MacUrlLauncher
{
    public void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException(
                "URL cannot be empty.");
        }

        if (!Uri.TryCreate(
                url,
                UriKind.Absolute,
                out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp &&
             uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException(
                "Only HTTP and HTTPS URLs are allowed.");
        }

        var process = new Process();

        process.StartInfo = new ProcessStartInfo
        {
            FileName = "open",
            Arguments = $"\"{uri}\"",
            UseShellExecute = false
        };

        process.Start();

        Console.WriteLine($"Opening URL: {uri}");
    }
}