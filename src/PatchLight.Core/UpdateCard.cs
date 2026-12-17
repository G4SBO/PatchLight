using static PatchLight.Core.Text;

namespace PatchLight.Core;

// One row in the app's update list, with everything the UI needs already decided.
public sealed record UpdateCard(
    string UpdateId,
    string? Kb,
    string Title,
    Light Light,
    string Badge,
    string Reason,
    IReadOnlyList<KnownIssue> Issues,
    int FixCount,
    string? PausedText,
    bool CanPause,
    bool CanResume,
    IReadOnlyList<KnownIssue> SetAside,
    string? PauseKey,
    IReadOnlyList<NewsArticle> News,
    string? HiddenNote = null)
{
    public static IReadOnlyList<UpdateCard> Build(CheckResult result)
    {
        // An update that is ready to resume is still hidden until someone resumes it.
        var holds = result.ActiveHolds.Select(h => (Hold: h, Ended: false))
            .Concat(result.Released.Select(r => (r.Hold, Ended: r.Reason == ReleaseReason.Expired)))
            .ToList();
        bool Untracked(UpdateVerdict v) => result.Untracked.Any(u => u.UpdateId == v.Update.UpdateId);
        // Paused updates can't hurt the PC, so they go last. A monthly update that nothing will resume goes first:
        // the PC is missing its security fixes.
        return result.Verdicts
            .OrderByDescending(v => v.Update.IsOsUpdate && Untracked(v))
            .ThenBy(v => v.Update.IsHidden)
            .ThenByDescending(v => v.Light)
            .ThenBy(v => v.Update.Title, StringComparer.CurrentCultureIgnoreCase)
            .Select(v => From(v, holds.FirstOrDefault(h => h.Hold.UpdateId == v.Update.UpdateId), Untracked(v)))
            .ToList();
    }

    public static string BadgeText(Light light) => light switch
    {
        Light.Green => L("Safe"),
        Light.Yellow => L("Wait"),
        _ => L("Problems"),
    };

    private static UpdateCard From(UpdateVerdict verdict, (Hold Hold, bool Ended) match, bool untracked)
    {
        var update = verdict.Update;
        var hold = match.Hold;
        var pausedText = !update.IsHidden ? null
            : hold is null ? L("Hidden in Windows Update")
            : match.Ended ? L("Pause ended, press Resume")
            : L("Paused until {0:MMM d}", hold.ExpiresOn.ToLocalTime());
        var canRecover = untracked && update.PauseKey is not null;
        return new UpdateCard(
            update.UpdateId,
            update.Kb,
            update.Title,
            verdict.Light,
            BadgeText(verdict.Light),
            verdict.Reason,
            verdict.Issues,
            verdict.Fixes.Count,
            pausedText,
            CanPause: update.PauseKey is not null && !update.IsHidden && verdict.Light != Light.Green,
            CanResume: update.IsHidden && (hold is not null || canRecover),
            SetAside: verdict.SetAside,
            PauseKey: update.PauseKey,
            News: verdict.News,
            HiddenNote: canRecover ? L("Hidden, and nothing resumes it on its own. Press Resume to let Windows install it.") : null);
    }
}
