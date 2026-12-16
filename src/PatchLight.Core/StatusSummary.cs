namespace PatchLight.Core;

// The one-glance answer shown in the app header and the tray icon.
public static class StatusSummary
{
    // Paused updates can't hurt the PC, so they don't color the light.
    public static Light Overall(CheckResult result) =>
        result.Verdicts.Where(v => !v.Update.IsHidden).Select(v => v.Light).DefaultIfEmpty(Light.Green).Max();

    // Paused updates with known problems: PatchLight (or the person) is holding them back right now.
    public static int ProtectedCount(CheckResult result) =>
        result.Verdicts.Count(v => v.Update.IsHidden && v.Light == Light.Red);

    public static string Headline(CheckResult result)
    {
        var overall = Overall(result);
        return overall == Light.Green && ProtectedCount(result) > 0 ? "Protected" : Headline(overall);
    }

    public static string Headline(Light light) => light switch
    {
        Light.Green => "All clear",
        Light.Yellow => "Wait a few days",
        _ => "Don't install yet",
    };

    public static string Detail(CheckResult result)
    {
        if (result.Verdicts.Count == 0) return "Nothing is waiting to install. You're up to date.";

        var overall = Overall(result);
        var count = result.Verdicts.Count(v => !v.Update.IsHidden && v.Light == overall);
        return overall switch
        {
            Light.Red when count == 1 => "1 update has known problems. Pause it until Microsoft fixes it.",
            Light.Red => $"{count} updates have known problems. Pause them until Microsoft fixes them.",
            Light.Yellow when count == 1 => "1 update has a known problem with a workaround or is brand new.",
            Light.Yellow => $"{count} updates have a known problem with a workaround or are brand new.",
            _ => ProtectedCount(result) switch
            {
                0 => "No known problems with the updates waiting on this PC.",
                1 => "1 update with known problems is paused until Microsoft fixes it.",
                var paused => $"{paused} updates with known problems are paused until Microsoft fixes them.",
            },
        };
    }

    public static string CheckedText(CheckResult result) =>
        result.Data.FromCache
            ? $"Couldn't reach Microsoft. Using the copy saved {Ago(result.CheckedAt - result.Data.FetchedAt)}."
            : "Checked against Microsoft's known issues just now.";

    // Updates the person removed and PatchLight should pause once Windows offers them again. Only a check with
    // administrator rights (the daily task, also 5 minutes after start-up) can pause them, so say so plainly.
    public static IReadOnlyList<string> WaitingNotes(CheckResult result) =>
        result.ActiveHolds.Where(h => h.IsWaiting).Select(h =>
            result.Verdicts.Any(v => v.Update.Kb == h.Kb && !v.Update.IsHidden)
                ? $"Windows offers {h.Kb} again, which you removed. Press Pause now so it isn't installed."
                : $"You removed {h.Kb}. When Windows offers it again, PatchLight pauses it until Microsoft fixes it " +
                  $"(until {h.ExpiresOn.ToLocalTime():MMM d} at the latest). Windows may install it again first, " +
                  "so check here after restarting.").ToList();

    public static string Ago(TimeSpan age) =>
        age.TotalHours < 1 ? "less than an hour ago"
        : age.TotalHours < 48 ? $"{(int)age.TotalHours} hours ago"
        : $"{(int)age.TotalDays} days ago";
}
