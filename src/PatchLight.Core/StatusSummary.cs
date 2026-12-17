using static PatchLight.Core.Text;

namespace PatchLight.Core;

// The one-glance answer shown in the app header and the tray icon.
public static class StatusSummary
{
    // Paused updates can't hurt the PC, so they don't color the light.
    public static Light Overall(CheckResult result) =>
        result.Verdicts.Where(v => !v.Update.IsHidden).Select(v => v.Light).DefaultIfEmpty(Light.Green).Max();

    // Paused updates with known problems: PatchLight (or the person) is holding them back right now.
    public static int ProtectedCount(CheckResult result) =>
        result.Verdicts.Count(v => v.Update.IsHidden && v.Light == Light.Red
            && !result.Untracked.Any(u => u.UpdateId == v.Update.UpdateId));

    public static string Headline(CheckResult result)
    {
        var overall = Overall(result);
        return overall == Light.Green && ProtectedCount(result) > 0 ? L("Protected") : Headline(overall);
    }

    public static string Headline(Light light) => light switch
    {
        Light.Green => L("All clear"),
        Light.Yellow => L("Wait a few days"),
        _ => L("Don't install yet"),
    };

    public static string Detail(CheckResult result)
    {
        if (result.Verdicts.Count == 0) return L("Nothing is waiting to install. You're up to date.");

        var overall = Overall(result);
        var count = result.Verdicts.Count(v => !v.Update.IsHidden && v.Light == overall);
        return overall switch
        {
            Light.Red when count == 1 => L("1 update has known problems. Pause it until Microsoft fixes it."),
            Light.Red => L("{0} updates have known problems. Pause them until Microsoft fixes them.", count),
            Light.Yellow when count == 1 => L("1 update has a known problem with a workaround or is brand new."),
            Light.Yellow => L("{0} updates have a known problem with a workaround or are brand new.", count),
            _ => ProtectedCount(result) switch
            {
                0 => L("No known problems with the updates waiting on this PC."),
                1 => L("1 update with known problems is paused until Microsoft fixes it."),
                var paused => L("{0} updates with known problems are paused until Microsoft fixes them.", paused),
            },
        };
    }

    public static string CheckedText(CheckResult result) =>
        result.Data.FromCache
            ? L("Couldn't reach Microsoft. Using the copy saved {0}.", Ago(result.CheckedAt - result.Data.FetchedAt))
            : L("Checked against Microsoft's known issues just now.");

    // Updates the person removed and PatchLight should pause once Windows offers them again. Only a check with
    // administrator rights (the daily task, also 5 minutes after start-up) can pause them, so say so plainly.
    public static IReadOnlyList<string> WaitingNotes(CheckResult result) =>
        result.ActiveHolds.Where(h => h.IsWaiting).Select(h =>
            result.Verdicts.Any(v => v.Update.Kb == h.Kb && !v.Update.IsHidden)
                ? L("Windows offers {0} again, which you removed. Press Pause now so it isn't installed.", h.Kb)
                : L("You removed {0}. When Windows offers it again, PatchLight pauses it until Microsoft fixes it (until {1:MMM d} at the latest). Windows may install it again first, so check here after restarting.", h.Kb, h.ExpiresOn.ToLocalTime())).ToList();

    public static string Ago(TimeSpan age) =>
        age.TotalHours < 1 ? L("less than an hour ago")
        : age.TotalHours < 48 ? L("{0} hours ago", (int)age.TotalHours)
        : L("{0} days ago", (int)age.TotalDays);
}
