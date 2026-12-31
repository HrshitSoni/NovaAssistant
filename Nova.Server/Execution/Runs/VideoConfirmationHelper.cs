using System.Text.RegularExpressions;

namespace Nova.Server.Execution.Runs;

/// <summary>
/// Detects when a user explicitly asks Nova to record a video of a task / send a video
/// confirmation (e.g. "open Calculator and record it", "compose an email ... and send me
/// a video confirmation"). Standalone recording commands ("record my screen for 20 seconds")
/// are NOT stripped here so they route directly to the <c>screen.record</c> recipe.
/// </summary>
public static class VideoConfirmationHelper
{
    private static readonly Regex TrailingVideoRequest = new(
        @"(?:,?\s*\band\s+(?:also\s+)?(?:send\s+me\s+(?:a\s+)?(?:(?<sec>\d{1,3})\s*(?:s|sec|secs|second|seconds)[-\s]+)?video(?:\s+confirmation)?|record\s+(?:it|this|that|(?:a\s+)?(?:(?<sec>\d{1,3})\s*(?:s|sec|secs|second|seconds)[-\s]+)?video(?:\s+confirmation)?|the\s+screen)(?:\s+for\s+(?<sec2>\d{1,3})\s*(?:s|sec|secs|second|seconds))?)|" +
        @",?\s*\bwith\s+(?:a\s+)?(?:(?<sec>\d{1,3})\s*(?:s|sec|secs|second|seconds)[-\s]+)?video\s+confirmation|" +
        @",?\s*\bthen\s+send\s+me\s+(?:a\s+)?(?:(?<sec>\d{1,3})\s*(?:s|sec|secs|second|seconds)[-\s]+)?video(?:\s+confirmation)?)\s*[\.\!]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingVideoRequest = new(
        @"^\s*(?:please\s+)?record\s+(?:a\s+(?:(?<sec>\d{1,3})\s*(?:s|sec|secs|second|seconds)[-\s]+)?video\s+(?:while|as)\s+(?:you\s+)?|the\s+screen\s+(?:while|as)\s+(?:you\s+)?)(?<rest>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryExtract(string? goal, out string cleanGoal) =>
        TryExtract(goal, out cleanGoal, out _);

    public static bool TryExtract(string? goal, out string cleanGoal, out int? requestedSeconds)
    {
        cleanGoal = (goal ?? string.Empty).Trim();
        requestedSeconds = null;
        if (cleanGoal.Length == 0) return false;

        var lead = LeadingVideoRequest.Match(cleanGoal);
        if (lead.Success)
        {
            var rest = lead.Groups["rest"].Value.Trim();
            if (rest.Length >= 3)
            {
                cleanGoal = rest;
                if (int.TryParse(lead.Groups["sec"].Value, out var secs) && secs > 0)
                    requestedSeconds = Math.Clamp(secs, 3, 60);
                return true;
            }
            return false;
        }

        var trail = TrailingVideoRequest.Match(cleanGoal);
        if (trail.Success)
        {
            var stripped = cleanGoal[..trail.Index].Trim().TrimEnd(',', ';');
            // Avoid stripping standalone "record ..." commands.
            if (stripped.Length >= 3)
            {
                cleanGoal = stripped;
                var secText = !string.IsNullOrWhiteSpace(trail.Groups["sec"].Value)
                    ? trail.Groups["sec"].Value
                    : trail.Groups["sec2"].Value;
                if (int.TryParse(secText, out var secs) && secs > 0)
                    requestedSeconds = Math.Clamp(secs, 3, 60);
                return true;
            }
        }

        return false;
    }
}
