namespace PatchLight.Core;

// The person's own active hours before PatchLight started moving them. Null = the value didn't exist.
public sealed record ActiveHoursBackup(int? Start, int? End, int? ChosenStart, int? ChosenEnd, int? Automatic);

// With fewer automatic restarts, updates could stay half installed for weeks: say so after a few days.
public static class RestartReminder
{
    public static readonly TimeSpan After = TimeSpan.FromDays(3);

    // When the restart that is needed now was first seen. Anything from before the last start-up is an older one.
    public static DateTimeOffset? Since(DateTimeOffset? known, bool pending, DateTimeOffset now, DateTimeOffset startedAt) =>
        !pending ? null
        : known is { } since && since >= startedAt && since <= now ? since
        : now;

    public static bool IsDue(DateTimeOffset? since, DateTimeOffset now) => since is { } seen && now - seen >= After;
}
