using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Nova.Server.AI;

public sealed record NeuralVoiceOption(
    string Id,
    string DisplayName,
    string Locale,
    string Engine = "neural");

public sealed record VoiceSynthesisResult(
    bool Success,
    byte[] AudioBytes,
    string ContentType,
    string VoiceUsed,
    string Engine,
    string? Error = null);

/// <summary>
/// Synthesizes natural, human-sounding speech (Indian English, Hindi/Hinglish, and multilingual neural female voices)
/// via Microsoft Edge Neural TTS (<c>edge-tts</c>) in a local Python virtualenv (<c>.local/tts-venv</c>),
/// streaming MP3 bytes purely in memory with zero temp files written to disk.
/// </summary>
public sealed class VoiceSynthesisService
{
    public const string DefaultVoice = "en-IN-NeerjaNeural";
    public const string DefaultPitch = "-10Hz";
    public const string HindiFallbackVoice = "hi-IN-SwaraNeural";
    public const string HindiFallbackPitch = "-8Hz";
    private const int MaxSpokenChars = 650;
    private static readonly TimeSpan SynthesisTimeout = TimeSpan.FromSeconds(12);

    private static readonly Regex ValidVoiceIdPattern = new(
        @"^[a-z]{2,3}-[A-Z]{2}-[A-Za-z0-9]+Neural$",
        RegexOptions.Compiled);

    private static readonly Regex ValidRatePattern = new(
        @"^[+-]?\d{1,2}%$",
        RegexOptions.Compiled);

    private static readonly Regex ValidPitchPattern = new(
        @"^[+-]?\d{1,2}Hz$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private const string PythonStreamScript = """
        import asyncio, sys, edge_tts
        async def main():
            text = sys.stdin.read()
            voice = sys.argv[1]
            rate = sys.argv[2]
            pitch = sys.argv[3]
            comm = edge_tts.Communicate(text, voice=voice, rate=rate, pitch=pitch)
            async for chunk in comm.stream():
                if chunk["type"] == "audio":
                    sys.stdout.buffer.write(chunk["data"])
            sys.stdout.buffer.flush()
        asyncio.run(main())
        """;

    public static IReadOnlyList<NeuralVoiceOption> CuratedVoices { get; } = new[]
    {
        new NeuralVoiceOption("en-IN-NeerjaNeural@-10Hz",           "Neerja Calm Deep (Indian Girl · Free) ★", "en-IN"),
        new NeuralVoiceOption("en-IN-NeerjaExpressiveNeural@-10Hz", "Neerja Expressive Deep (Indian Girl · Free)", "en-IN"),
        new NeuralVoiceOption("hi-IN-SwaraNeural@-8Hz",             "Swara Deep (Hindi/Hinglish · Free)", "hi-IN"),
        new NeuralVoiceOption("en-US-AvaMultilingualNeural@-8Hz",   "Ava Multilingual Deep (Free)", "en-US"),
        new NeuralVoiceOption("en-US-MichelleNeural@-6Hz",          "Michelle Deep (US · Free)", "en-US"),
        new NeuralVoiceOption("en-US-AriaNeural@-8Hz",              "Aria Deep (US · Free)", "en-US"),
        new NeuralVoiceOption("en-CA-ClaraNeural@-8Hz",             "Clara Deep (CA · Free)", "en-CA"),
        new NeuralVoiceOption("en-IN-NeerjaExpressiveNeural",       "Neerja Expressive (Standard Pitch · Free)", "en-IN"),
    };

    private readonly IConfiguration _configuration;

    /// <summary>Injectable for deterministic unit tests without launching Python or hitting the network.</summary>
    internal Func<string, string, string, string, string, CancellationToken, Task<(int ExitCode, byte[] Stdout, string Stderr)>> ProcessRunner { get; set; }
        = RunPythonEdgeTtsAsync;

    /// <summary>Injectable path resolver for unit tests.</summary>
    internal Func<string?> PythonPathResolver { get; set; }

    public VoiceSynthesisService(IConfiguration configuration)
    {
        _configuration = configuration;
        PythonPathResolver = ResolvePythonExecutable;
    }

    public bool IsAvailable => !string.IsNullOrWhiteSpace(PythonPathResolver());

    public async Task<VoiceSynthesisResult> SynthesizeMp3Async(
        string? rawText,
        string? requestedVoice = null,
        string? requestedRate = null,
        CancellationToken cancellationToken = default,
        string? requestedPitch = null)
    {
        var cleaned = CleanForSpeech(rawText);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return new VoiceSynthesisResult(
                false,
                Array.Empty<byte>(),
                "audio/mpeg",
                string.Empty,
                "edge-neural",
                "Text is empty after cleaning.");
        }

        var pythonPath = PythonPathResolver();
        if (string.IsNullOrWhiteSpace(pythonPath))
        {
            return new VoiceSynthesisResult(
                false,
                Array.Empty<byte>(),
                "audio/mpeg",
                string.Empty,
                "unconfigured",
                "edge-tts virtualenv not found (.local/tts-venv/bin/python).");
        }

        var (voice, pitch) = ResolveVoiceAndPitchForText(cleaned, requestedVoice, requestedPitch);
        var rate = NormalizeRate(requestedRate);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(SynthesisTimeout);

        try
        {
            var (exitCode, stdout, stderr) = await ProcessRunner(pythonPath, cleaned, voice, rate, pitch, linkedCts.Token);
            if (exitCode != 0 || stdout.Length < 128)
            {
                var detail = string.IsNullOrWhiteSpace(stderr)
                    ? $"edge-tts exited with code {exitCode} ({stdout.Length} bytes)."
                    : stderr.Trim();
                if (detail.Length > 240) detail = detail[..240];
                return new VoiceSynthesisResult(false, Array.Empty<byte>(), "audio/mpeg", voice, "edge-neural", detail);
            }

            return new VoiceSynthesisResult(true, stdout, "audio/mpeg", voice, "edge-neural");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new VoiceSynthesisResult(false, Array.Empty<byte>(), "audio/mpeg", voice, "edge-neural", "Neural TTS timed out.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new VoiceSynthesisResult(false, Array.Empty<byte>(), "audio/mpeg", voice, "edge-neural", ex.Message);
        }
    }

    internal static string ResolveVoiceForText(string text, string? requestedVoice) =>
        ResolveVoiceAndPitchForText(text, requestedVoice, null).Voice;

    internal static (string Voice, string Pitch) ResolveVoiceAndPitchForText(
        string text,
        string? requestedVoice,
        string? requestedPitch)
    {
        var raw = string.IsNullOrWhiteSpace(requestedVoice)
            ? $"{DefaultVoice}@{DefaultPitch}"
            : requestedVoice.Trim();

        // Support menu-bar prefix "neural:" so clients can distinguish neural vs macOS voice IDs cleanly.
        if (raw.StartsWith("neural:", StringComparison.OrdinalIgnoreCase))
            raw = raw["neural:".Length..].Trim();

        string? inlinePitch = null;
        var atIdx = raw.IndexOf('@');
        if (atIdx > 0)
        {
            inlinePitch = raw[(atIdx + 1)..].Trim();
            raw = raw[..atIdx].Trim();
        }

        var candidate = ValidVoiceIdPattern.IsMatch(raw) ? raw : DefaultVoice;
        var pitch = NormalizePitch(requestedPitch ?? inlinePitch);

        // If the reply contains Devanagari Hindi script and the selected voice is a non-multilingual English voice,
        // automatically switch to hi-IN-SwaraNeural (keeping a matching deeper pitch when requested).
        if (ContainsDevanagari(text) &&
            candidate.StartsWith("en-", StringComparison.OrdinalIgnoreCase) &&
            !candidate.Contains("Multilingual", StringComparison.OrdinalIgnoreCase))
        {
            var hindiPitch = pitch.StartsWith('-') ? HindiFallbackPitch : pitch;
            return (HindiFallbackVoice, hindiPitch);
        }

        return (candidate, pitch);
    }

    internal static string NormalizePitch(string? rawPitch)
    {
        if (string.IsNullOrWhiteSpace(rawPitch)) return "+0Hz";
        var trimmed = rawPitch.Trim();
        if (!ValidPitchPattern.IsMatch(trimmed)) return "+0Hz";
        var num = trimmed[..^2];
        if (!num.StartsWith('+') && !num.StartsWith('-'))
            num = "+" + num;
        return num + "Hz";
    }

    internal static bool ContainsDevanagari(string text)
    {
        foreach (var ch in text)
        {
            if (ch >= '\u0900' && ch <= '\u097F')
                return true;
        }
        return false;
    }

    internal static string NormalizeRate(string? rawRate)
    {
        if (string.IsNullOrWhiteSpace(rawRate)) return "+0%";
        var trimmed = rawRate.Trim();
        if (!ValidRatePattern.IsMatch(trimmed)) return "+0%";
        if (!trimmed.StartsWith('+') && !trimmed.StartsWith('-'))
            trimmed = "+" + trimmed;
        return trimmed;
    }

    internal static string CleanForSpeech(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw;
        // Replace fenced code blocks before stripping inline markdown.
        s = Regex.Replace(s, @"```[\s\S]*?```", "code snippet omitted.");
        // Keep readable label from markdown links [Label](https://...) before stripping raw URLs.
        s = Regex.Replace(s, @"\[([^\]]+)\]\((?:https?://|mailto:)[^)]+\)", "$1");
        s = Regex.Replace(s, @"https?://\S+", string.Empty);
        // Speak numeric multiplication naturally ("2 * 3" -> "2 times 3") before stripping asterisks.
        s = Regex.Replace(s, @"(\d)\s*\*\s*(\d)", "$1 times $2");
        // Strip headings, horizontal rules, blockquote markers, and raw bullet symbols.
        s = Regex.Replace(s, @"(?m)^\s*#{1,6}\s+", string.Empty);
        s = Regex.Replace(s, @"(?m)^\s*[-*_]{3,}\s*$", string.Empty);
        s = Regex.Replace(s, @"(?m)^\s*[\*\-•]\s+", string.Empty);
        s = Regex.Replace(s, @"(?m)^\s*>\s?", string.Empty);
        // Strip markdown emphasis/inline code/strikethrough and any stray formatting symbols so TTS never says "asterisk".
        s = Regex.Replace(s, @"\*\*\*([^*\n]+?)\*\*\*", "$1");
        s = Regex.Replace(s, @"\*\*([^*\n]+?)\*\*", "$1");
        s = Regex.Replace(s, @"\*([^*\n]+?)\*", "$1");
        s = Regex.Replace(s, @"__([^_\n]+?)__", "$1");
        s = Regex.Replace(s, @"~~([^~\n]+?)~~", "$1");
        s = Regex.Replace(s, @"`([^`\n]+?)`", "$1");
        foreach (var token in new[] { "**", "__", "~~", "`", "*", "#", "|", "•", @"\(", @"\)", @"\[", @"\]" })
            s = s.Replace(token, string.Empty, StringComparison.Ordinal);
        // Turn line breaks between separate points into smooth spoken pauses (without inserting "." after punctuation + space).
        s = Regex.Replace(s, @"([^\.\!\?।,:;\s])[ \t]*\n+\s*", "$1. ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        if (s.Length > MaxSpokenChars)
        {
            var cut = s[..MaxSpokenChars];
            var lastSentence = cut.LastIndexOfAny(new[] { '.', '!', '?', '।' });
            s = lastSentence > MaxSpokenChars / 2
                ? cut[..(lastSentence + 1)].Trim()
                : cut.TrimEnd() + ".";
        }
        return s;
    }

    private string? ResolvePythonExecutable()
    {
        var configured = _configuration["Voice:TtsPythonPath"]
                         ?? Environment.GetEnvironmentVariable("NOVA_TTS_PYTHON");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (var depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, ".local", "tts-venv", "bin", "python");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static async Task<(int ExitCode, byte[] Stdout, string Stderr)> RunPythonEdgeTtsAsync(
        string pythonPath,
        string text,
        string voice,
        string rate,
        string pitch,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = pythonPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(PythonStreamScript);
        psi.ArgumentList.Add(voice);
        psi.ArgumentList.Add(rate);
        psi.ArgumentList.Add(pitch);

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        await using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        await proc.StandardInput.WriteAsync(text.AsMemory(), ct);
        proc.StandardInput.Close();

        using var ms = new MemoryStream();
        var stdoutTask = proc.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync(ct));
        return (proc.ExitCode, ms.ToArray(), await stderrTask);
    }
}
