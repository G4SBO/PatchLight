using static PatchLight.Core.Text;

namespace PatchLight.Core;

public static class VerdictEngine
{
    public const int NewUpdateWaitDays = 3;

    public static UpdateVerdict Judge(PendingUpdate update, IReadOnlyList<KnownIssue> issues, DateOnly today,
        bool countBusinessIssues = true)
    {
        var open = issues
            .Where(i => i.Status != IssueStatus.Resolved && Affects(i, update.Kb, update.Build))
            .ToList();
        var setAside = countBusinessIssues ? [] : open.Where(i => i.LikelyBusinessOnly).ToList();
        var affecting = open.Except(setAside).ToList();
        var fixes = update.Kb is null
            ? []
            : issues.Where(i => i.ResolvedByKb == update.Kb).ToList();

        var serious = affecting.Where(i => i.Status is IssueStatus.Confirmed or IssueStatus.Investigating).ToList();
        if (serious.Count > 0)
            return new(update, Light.Red, Describe(L("Known problem"), serious, affecting.Count), affecting, fixes, setAside);

        if (affecting.Count > 0)
            return new(update, Light.Yellow, Describe(L("Known problem with a workaround"), affecting, affecting.Count),
                affecting, fixes, setAside);

        if (update.IsOsUpdate && update.Released is { } released)
        {
            var age = today.DayNumber - released.DayNumber;
            if (age < NewUpdateWaitDays)
            {
                var reason = age <= 0 ? L("Released today. Wait a few days in case problems show up.")
                    : age == 1 ? L("Released 1 day ago. Wait a few days in case problems show up.")
                    : L("Released {0} days ago. Wait a few days in case problems show up.", age);
                return new(update, Light.Yellow, reason, affecting, fixes, setAside);
            }
        }

        var safe = setAside.Count switch
        {
            0 => L("No known problems."),
            1 => L("No known problems for home PCs. 1 problem usually only affects business PCs."),
            _ => L("No known problems for home PCs. {0} problems usually only affect business PCs.", setAside.Count),
        };
        return new(update, Light.Green, safe, affecting, fixes, setAside);
    }

    // News reports are unconfirmed, so they can make a safe update "wait" but never "problems".
    public static UpdateVerdict WithNews(UpdateVerdict verdict, IReadOnlyList<NewsArticle> reports)
    {
        if (reports.Count == 0) return verdict;
        if (verdict.Light != Light.Green) return verdict with { News = reports };
                return verdict with
        {
            Light = Light.Yellow,
            Reason = reports.Count > 1
                ? L("Problems reported in the news, not confirmed by Microsoft yet: {0} (+{1} more)", reports[0].Title, reports.Count - 1)
                : L("Problems reported in the news, not confirmed by Microsoft yet: {0}", reports[0].Title),
            News = reports,
        };
    }

    // An upgrade brings the newest build of that version, so every open problem on its page applies.
    public static UpdateVerdict JudgeUpgrade(PendingUpdate update, IReadOnlyList<KnownIssue> issues, bool countBusinessIssues)
    {
        var name = L("Windows 11, version {0}", update.TargetVersion);
        var open = issues.Where(i => i.Status != IssueStatus.Resolved).ToList();
        var setAside = countBusinessIssues ? [] : open.Where(i => i.LikelyBusinessOnly).ToList();
        var affecting = open.Except(setAside).ToList();

        var serious = affecting.Where(i => i.Status is IssueStatus.Confirmed or IssueStatus.Investigating).ToList();
        if (serious.Count > 0)
            return new(update, Light.Red, Describe(L("{0} has a known problem", name), serious, affecting.Count), affecting, [], setAside);
        if (affecting.Count > 0)
            return new(update, Light.Yellow, Describe(L("{0} has a known problem with a workaround", name), affecting, affecting.Count),
                affecting, [], setAside);
        return new(update, Light.Green, L("No known problems in {0}.", name), affecting, [], setAside);
    }

    public static UpdateVerdict UpgradeUnknown(PendingUpdate update) =>
        new(update, Light.Yellow,
            L("Couldn't read Microsoft's known problems for Windows 11, version {0}. Wait before upgrading.", update.TargetVersion), [], []);

    // Cumulative OS updates carry every change from earlier builds on the same line,
    // so an open issue from build 26200.9550 also affects 26200.9711.
    public static bool Affects(KnownIssue issue, string? kb, Version? build)
    {
        if (kb is not null && issue.OriginatingKb == kb) return true;
        return build is not null
            && issue.OriginatingBuild is not null
            && build.Major == issue.OriginatingBuild.Major
            && build >= issue.OriginatingBuild;
    }

    private static string Describe(string label, List<KnownIssue> lead, int total) =>
        total > 1 ? L("{0}: {1} (+{2} more)", label, lead[0].Title, total - 1) : L("{0}: {1}", label, lead[0].Title);
}
