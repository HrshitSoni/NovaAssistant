using Microsoft.Extensions.Configuration;
using Nova.Server.AI;
using Xunit;

namespace Nova.Tests;

public class VoiceSynthesisServiceTests
{
    private static IConfiguration EmptyConfig() =>
        new ConfigurationBuilder().Build();

    [Fact]
    public void ResolveVoiceForText_UsesDeepIndianGirlDefaultAndSwitchesForDevanagariHindi()
    {
        var (defVoice, defPitch) = VoiceSynthesisService.ResolveVoiceAndPitchForText("Hello there!", null, null);
        Assert.Equal("en-IN-NeerjaNeural", defVoice);
        Assert.Equal("-10Hz", defPitch);

        var (presetVoice, presetPitch) = VoiceSynthesisService.ResolveVoiceAndPitchForText("Hello there!", "neural:en-IN-NeerjaNeural@-10Hz", null);
        Assert.Equal("en-IN-NeerjaNeural", presetVoice);
        Assert.Equal("-10Hz", presetPitch);

        // Devanagari text on non-multilingual en-IN voice auto-switches to hi-IN-SwaraNeural while keeping deeper pitch:
        var (hiVoice, hiPitch) = VoiceSynthesisService.ResolveVoiceAndPitchForText(
            "समझ गया! आज से मेरा नाम Sophie है।",
            "neural:en-IN-NeerjaNeural@-10Hz",
            null);
        Assert.Equal("hi-IN-SwaraNeural", hiVoice);
        Assert.Equal("-8Hz", hiPitch);

        // Multilingual voice handles Devanagari natively without switching:
        Assert.Equal(
            "en-US-AvaMultilingualNeural",
            VoiceSynthesisService.ResolveVoiceForText("समझ गया!", "neural:en-US-AvaMultilingualNeural@-8Hz"));

        // Malformed / injection-like voice IDs and pitches fall back safely:
        var (safeVoice, safePitch) = VoiceSynthesisService.ResolveVoiceAndPitchForText("Hi", "en-IN; rm -rf /", "-10Hz; evil");
        Assert.Equal("en-IN-NeerjaNeural", safeVoice);
        Assert.Equal("+0Hz", safePitch);
    }

    [Fact]
    public void CleanForSpeech_StripsMarkdownCodeAndUrlsAndNormalizesRateAndPitch()
    {
        var cleaned = VoiceSynthesisService.CleanForSpeech(
            "Check **this** out: https://example.com/a/b\n```csharp\nConsole.WriteLine();\n```\nDone!");
        Assert.Equal("Check this out: code snippet omitted. Done!", cleaned);

        Assert.Equal("+0%", VoiceSynthesisService.NormalizeRate(null));
        Assert.Equal("+10%", VoiceSynthesisService.NormalizeRate("10%"));
        Assert.Equal("-5%", VoiceSynthesisService.NormalizeRate("-5%"));
        Assert.Equal("+0%", VoiceSynthesisService.NormalizeRate("fast; evil"));

        Assert.Equal("+0Hz", VoiceSynthesisService.NormalizePitch(null));
        Assert.Equal("-10Hz", VoiceSynthesisService.NormalizePitch("-10Hz"));
        Assert.Equal("+6Hz", VoiceSynthesisService.NormalizePitch("6Hz"));
        Assert.Equal("+0Hz", VoiceSynthesisService.NormalizePitch("deep"));

        // Never leave single asterisks, markdown bullets, headings, or link URLs for TTS to speak aloud:
        var speech = VoiceSynthesisService.CleanForSpeech(
            "### Key Points\n* **First**: read [the guide](https://example.com/guide)\n* *Second*: calculate 2 * 3 = 6\n* ~~old~~ `new`");
        Assert.DoesNotContain("*", speech);
        Assert.DoesNotContain("#", speech);
        Assert.DoesNotContain("https://", speech);
        Assert.Contains("First: read the guide", speech);
        Assert.Contains("2 times 3 = 6", speech);
        Assert.Contains("old new", speech);
    }

    [Fact]
    public void GenericNovaAgent_FormatHumanReplyStripsMarkdownAsterisksButKeepsRequestedCode()
    {
        var prose = Nova.Server.AI.GenericAgent.GenericNovaAgent.FormatHumanReply(
            "### Summary\n* **Main point**: The update is *much* faster.\n* See [release notes](https://example.com/notes).",
            goal: "summarize this article");
        Assert.DoesNotContain("*", prose);
        Assert.DoesNotContain("#", prose);
        Assert.DoesNotContain("https://", prose);
        Assert.Contains("Main point: The update is much faster.", prose);
        Assert.Contains("See release notes.", prose);

        var withCode = Nova.Server.AI.GenericAgent.GenericNovaAgent.FormatHumanReply(
            "Here is a **short** example:\n```python\nfrom collections import Counter\nprint(Counter('aab'))\n```",
            goal: "give me one short example of collections.Counter");
        Assert.DoesNotContain("**", withCode);
        Assert.Contains("```python", withCode);
        Assert.Contains("Counter('aab')", withCode);
    }

    [Fact]
    public async Task SynthesizeMp3Async_StreamsBytesAndHandlesOfflineErrorsGracefully()
    {
        var svc = new VoiceSynthesisService(EmptyConfig())
        {
            PythonPathResolver = () => "/fake/tts-venv/bin/python"
        };

        string? capturedVoice = null;
        string? capturedPitch = null;
        string? capturedText = null;
        var fakeMp3 = new byte[512];
        fakeMp3[0] = 0xFF;
        fakeMp3[1] = 0xFB;

        svc.ProcessRunner = (_, text, voice, _, pitch, _) =>
        {
            capturedText = text;
            capturedVoice = voice;
            capturedPitch = pitch;
            return Task.FromResult((0, fakeMp3, string.Empty));
        };

        var ok = await svc.SynthesizeMp3Async("**Done!** Opened YouTube.", "neural:en-IN-NeerjaNeural@-10Hz");
        Assert.True(ok.Success);
        Assert.Equal("audio/mpeg", ok.ContentType);
        Assert.Equal("en-IN-NeerjaNeural", capturedVoice);
        Assert.Equal("-10Hz", capturedPitch);
        Assert.Equal("Done! Opened YouTube.", capturedText);
        Assert.Equal(512, ok.AudioBytes.Length);

        // Simulate offline/error failure -> returns clean failure so menu bar falls back to macOS TTS:
        svc.ProcessRunner = (_, _, _, _, _, _) =>
            Task.FromResult((1, Array.Empty<byte>(), "ClientConnectorError: network unreachable"));

        var fail = await svc.SynthesizeMp3Async("Hello", "neural:en-IN-NeerjaNeural@-10Hz");
        Assert.False(fail.Success);
        Assert.Contains("network unreachable", fail.Error);
    }
}
