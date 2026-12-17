using static PatchLight.Core.Text;

namespace PatchLight.Core;

public sealed class PatchLightService(
    IUpdateClient updates,
    IIssueSource issues,
    HoldStore holds,
    TimeProvider time,
    string windowsVersion)
{
    // Off on home PCs: problems that usually only hit business PCs are listed but don't color the light.
    public bool CountBusinessIssues { get; set; } = true;

    // Optional tech-news reports. Only the app and the command line use them; they never decide when a pause ends.
    public INewsSource? News { get; set; }

    public async Task<CheckResult> CheckAsync(bool applyAutoRelease, CancellationToken ct)
    {
        var data = await issues.GetAsync(windowsVersion, ct);
        // Another copy of PatchLight may pause or resume something while this one asks Windows.
        var before = holds.Load();
        var pending = await updates.GetPendingAsync(ct);
        var now = time.GetUtcNow();
        var upgrades = await UpgradeIssuesAsync(pending, ct);
        var news = await NewsAsync(ct);
        var verdicts = pending
            .Select(u => VerdictEngine.WithNews(Judge(u, data.Issues, upgrades), NewsMatcher.ReportsFor(news, u)))
            .ToList();
        // Each pause is judged by the problems of its own Windows version: the same issue id can be fixed on
        // this version's page and still open on the next version's.
        var openNow = OpenIds(data.Issues);
        var openIn = upgrades.ToDictionary(u => u.Key, u => OpenIds(u.Value ?? []), StringComparer.OrdinalIgnoreCase);

        var active = new List<Hold>();
        var released = new List<ReleasedHold>();
        var attached = new List<(Hold From, Hold To)>();
        var stored = holds.Load();
        foreach (var saved in stored)
        {
            var hold = saved;
            if (hold.IsWaiting)
            {
                if (now >= hold.ExpiresOn)
                {
                    released.Add(new ReleasedHold(hold, ReleaseReason.Expired));
                    continue;
                }
                var offered = verdicts.FindIndex(v => !v.Update.IsFeatureUpdate && v.Update.Kb == hold.Kb);
                if (offered >= 0 && applyAutoRelease)
                {
                    var update = verdicts[offered].Update;
                    if (!update.IsHidden) await updates.SetHiddenAsync(update.UpdateId, true, ct);
                    verdicts[offered] = verdicts[offered] with { Update = update with { IsHidden = true } };
                    hold = hold with { UpdateId = update.UpdateId };
                    attached.Add((saved, hold));
                }
                active.Add(hold);
                continue;
            }

            var verdict = verdicts.FirstOrDefault(v => v.Update.UpdateId == hold.UpdateId);
            if (verdict is null)
            {
                // Windows doesn't list it right now: it was replaced or installed, or it's only missing from this
                // answer. It would still be hidden when it comes back, so the pause isn't forgotten yet.
                if (now < hold.ExpiresOn) active.Add(hold);
                else if (IsForgotten(hold, now)) released.Add(new ReleasedHold(hold, ReleaseReason.Gone));
                continue;
            }

            // Without the new version's page we can't tell whether its problems were fixed.
            var unknown = verdict.Update.IsFeatureUpdate && upgrades[verdict.Update.TargetVersion!] is null;
            ReleaseReason? reason =
                now >= hold.ExpiresOn ? ReleaseReason.Expired
                : unknown ? null
                // Decided by the problems recorded with the pause, not by the light, so the business setting
                // (which the app and the daily check may see differently) can't end a pause early.
                : hold.IssueIds.Count > 0
                  && !hold.IssueIds.Any((hold.IsUpgrade ? openIn.GetValueOrDefault(hold.Kb, []) : openNow).Contains)
                  && verdict.Light != Light.Red ? ReleaseReason.Fixed
                : null;

            if (reason is null)
            {
                active.Add(hold);
                continue;
            }
            if (applyAutoRelease)
                await updates.SetHiddenAsync(hold.UpdateId, false, ct);
            released.Add(new ReleasedHold(hold, reason.Value));
        }

        if (applyAutoRelease)
            Update(remove: [.. released.Select(r => r.Hold), .. attached.Select(a => a.From)], add: attached.Select(a => a.To));

        var tracked = before.Concat(stored).Concat(active).Select(h => h.UpdateId).ToHashSet();
        return new CheckResult(verdicts, active, released, applyAutoRelease, data, now)
        {
            Untracked = verdicts.Select(v => v.Update).Where(u => u.IsHidden && !tracked.Contains(u.UpdateId)).ToList(),
        };
    }

    private static bool IsForgotten(Hold hold, DateTimeOffset now) => now >= hold.ExpiresOn.AddDays(HoldPolicy.RememberDays);

    // Changes only these pauses in the saved list, so one that was added meanwhile (the app and the hourly check run
    // side by side) isn't lost.
    private void Update(IReadOnlyList<Hold> remove, IEnumerable<Hold> add)
    {
        var added = add.ToList();
        if (remove.Count == 0 && added.Count == 0) return;
        holds.Save([.. holds.Load().Where(h => !remove.Contains(h)), .. added]);
    }

    // What a check does that doesn't need Microsoft's list: end pauses whose time ran out, and pause updates
    // the person removed as soon as Windows offers them again. Used when a full check can't run.
    // Returns the pauses it ended.
    public async Task<IReadOnlyList<Hold>> ReleaseExpiredAsync(CancellationToken ct)
    {
        var all = holds.Load();
        var now = time.GetUtcNow();
        var expired = all.Where(h => now >= h.ExpiresOn).ToList();
        var waiting = all.Where(h => h.IsWaiting && now < h.ExpiresOn).ToList();
        if (expired.Count == 0 && waiting.Count == 0) return [];

        var pending = await updates.GetPendingAsync(ct);
        var ended = new List<Hold>();
        foreach (var hold in expired)
        {
            // Not listed right now: remembered, so it's resumed when it comes back.
            if (!hold.IsWaiting && !pending.Any(u => u.UpdateId == hold.UpdateId)) continue;
            if (!hold.IsWaiting) await updates.SetHiddenAsync(hold.UpdateId, false, ct);
            ended.Add(hold);
        }

        var attached = new List<(Hold From, Hold To)>();
        foreach (var hold in waiting)
        {
            var offered = pending.FirstOrDefault(u => !u.IsFeatureUpdate && u.Kb == hold.Kb);
            if (offered is null) continue;
            if (!offered.IsHidden) await updates.SetHiddenAsync(offered.UpdateId, true, ct);
            attached.Add((hold, hold with { UpdateId = offered.UpdateId }));
        }
        Update(remove: [.. ended, .. attached.Select(a => a.From)], add: attached.Select(a => a.To));
        return ended;
    }

    // Used when PatchLight is uninstalled: nothing it paused may stay hidden once it's gone.
    public async Task<IReadOnlyList<Hold>> ReleaseAllAsync(CancellationToken ct)
    {
        var all = holds.Load();
        if (all.Count == 0) return [];

        var pending = await updates.GetPendingAsync(ct);
        foreach (var hold in all.Where(h => pending.Any(u => u.UpdateId == h.UpdateId)))
            await updates.SetHiddenAsync(hold.UpdateId, false, ct);
        holds.Save([]);
        return all;
    }

    // After PatchLight removes an update, Windows offers it again. This records a pause that is applied
    // as soon as that happens (by the next check that runs as administrator), and that ends on time like any pause.
    public Task<Hold> PlanHoldAsync(string kbText, int days, IReadOnlyList<string> issueIds, CancellationToken ct)
    {
        var kb = RequireKb(kbText);
        var now = time.GetUtcNow();
        var hold = new Hold(kb, "", now, now.AddDays(Math.Clamp(days, 1, HoldPolicy.MaxDays)), "Removed by you", issueIds);
        holds.Save([.. holds.Load().Where(h => h.Kb != kb), hold]);
        return Task.FromResult(hold);
    }

    public async Task<Hold> HoldAsync(string kbText, int days, string reason, CancellationToken ct)
    {
        var kb = RequireKey(kbText);
        var update = (await updates.GetPendingAsync(ct)).FirstOrDefault(u => u.PauseKey == kb)
            ?? throw new PatchLightException(L("{0} isn't waiting to be installed on this PC, so there is nothing to pause.", kb));

        var issueIds = await IssueIdsAsync(update, ct);
        var now = time.GetUtcNow();
        return await PlaceHoldAsync(update, now.AddDays(Math.Clamp(days, 1, HoldPolicy.MaxDays)), reason, issueIds, ct);
    }

    // The problems an update has now; none when Microsoft's list can't be read.
    private async Task<IReadOnlyList<string>> IssueIdsAsync(PendingUpdate update, CancellationToken ct)
    {
        try
        {
            var data = await issues.GetAsync(update.TargetVersion ?? windowsVersion, ct);
            var verdict = update.IsFeatureUpdate
                ? VerdictEngine.JudgeUpgrade(update, data.Issues, CountBusinessIssues)
                : VerdictEngine.Judge(update, data.Issues, Today(), CountBusinessIssues);
            return verdict.Issues.Concat(verdict.SetAside).Select(i => i.Id).ToList();
        }
        catch (PatchLightException)
        {
            return [];
        }
    }

    public const string AutoReason = "Paused automatically";
    public const string WaitReason = "Waiting after release";

    // Enough to remember every update somebody let through, without growing forever.
    private const int MaxLetThrough = 50;

    // Paused: the pauses this run started. LetThrough: the settings' list to keep, with pauses that just ran out added.
    // An update Windows doesn't list right now stays on it, or it would be paused again when it comes back.
    public sealed record ProtectionOutcome(IReadOnlyList<Hold> Paused, IReadOnlyList<LetThrough> LetThrough);

    // What the background check does after a check: pause red updates (if turned on) and, when Windows' own
    // deferral isn't available (Home), pause OS updates that are younger than the wait.
    public async Task<ProtectionOutcome> ProtectAsync(CheckResult result, ProtectionSettings settings, bool waitWithHolds,
        CancellationToken ct)
    {
        var letThrough = settings.LetThrough.ToList();
        // A pause that ran out must not start again by itself, or a security update could stay paused forever.
        foreach (var ended in result.Released.Where(r => r.Reason == ReleaseReason.Expired && r.Hold.Reason != WaitReason))
        {
            letThrough.RemoveAll(l => l.Kb == ended.Hold.Kb);
            letThrough.Add(new LetThrough(ended.Hold.Kb, ended.Hold.IssueIds));
        }
        letThrough = letThrough.TakeLast(MaxLetThrough).ToList();

        var justReleased = result.Released.Select(r => r.Hold.UpdateId).ToHashSet();
        var paused = new List<Hold>();
        var today = Today();
        foreach (var verdict in result.Verdicts)
        {
            var update = verdict.Update;
            if (update.PauseKey is not { } key) continue;
            // By id: a new revision of a paused update has the same KB but isn't hidden yet.
            if (result.ActiveHolds.Any(h => h.IsWaiting ? h.Kb == key : h.UpdateId == update.UpdateId)
                || paused.Any(h => h.UpdateId == update.UpdateId)) continue;
            // Hidden by something other than PatchLight: not ours to touch.
            if (update.IsHidden && !justReleased.Contains(update.UpdateId)) continue;

            if (settings.AutoPauseRed && verdict.Light == Light.Red)
            {
                var ids = verdict.Issues.Select(i => i.Id).ToList();
                var allowed = letThrough.FirstOrDefault(l => l.Kb == key);
                if (allowed is null || !ids.All(allowed.IssueIds.Contains))
                {
                    var now = time.GetUtcNow();
                    paused.Add(await PlaceHoldAsync(update, now.AddDays(settings.PauseDays), AutoReason, ids, ct));
                    continue;
                }
            }

            // An update the person let through doesn't wait again.
            if (waitWithHolds && settings.WaitDays > 0 && update.IsOsUpdate && !update.IsFeatureUpdate
                && !letThrough.Any(l => l.Kb == key)
                && update.Released is { } released && today < released.AddDays(settings.WaitDays))
            {
                var until = new DateTimeOffset(released.AddDays(settings.WaitDays).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                paused.Add(await PlaceHoldAsync(update, until, WaitReason, [], ct));
            }
        }
        return new ProtectionOutcome(paused, letThrough);
    }

    private async Task<Hold> PlaceHoldAsync(PendingUpdate update, DateTimeOffset expires, string reason,
        IReadOnlyList<string> issueIds, CancellationToken ct)
    {
        var kb = update.PauseKey!;
        await updates.SetHiddenAsync(update.UpdateId, true, ct);

        var hold = new Hold(kb, update.UpdateId, time.GetUtcNow(), expires, reason, issueIds);
        try
        {
            // An older revision with the same KB keeps its own pause: it is hidden too.
            holds.Save([.. holds.Load().Where(h => h.IsWaiting ? h.Kb != kb : h.UpdateId != hold.UpdateId), hold]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without a saved pause nothing would ever resume it, so put the update back.
            try { await updates.SetHiddenAsync(update.UpdateId, false, CancellationToken.None); }
            catch (Exception) { }
            throw new PatchLightException(L("Couldn't save the pause, so the update was left as it was. Try again."));
        }
        return hold;
    }

    public async Task<ReleasedHold> ReleaseAsync(string kbText, CancellationToken ct)
    {
        var kb = RequireKey(kbText);
        var paused = holds.Load().Where(h => h.Kb == kb).ToList();
        var pending = await updates.GetPendingAsync(ct);
        var hidden = pending.Where(u => u.IsHidden && (u.PauseKey == kb || paused.Any(h => h.UpdateId == u.UpdateId))).ToList();
        if (paused.Count == 0 && hidden.Count == 0)
            throw new PatchLightException(L("{0} isn't paused by PatchLight.", kb));

        // The newest pause speaks for all. Without one (hidden elsewhere, or a pause an older PatchLight lost) the
        // problems it has now are noted, so automatic pausing doesn't start again for them.
        var now = time.GetUtcNow();
        var hold = paused.MaxBy(h => h.HeldOn)
            ?? new Hold(kb, hidden[0].UpdateId, now, now, "Hidden in Windows Update", await IssueIdsAsync(hidden[0], ct));

        foreach (var update in hidden) await updates.SetHiddenAsync(update.UpdateId, false, ct);

        // One that Windows doesn't list right now is still hidden: end its pause, so it's resumed when it comes back.
        var missing = paused.Where(h => !h.IsWaiting && h.ExpiresOn > now && !pending.Any(u => u.UpdateId == h.UpdateId)).ToList();
        var remove = paused.Where(h => h.IsWaiting || h.ExpiresOn > now || pending.Any(u => u.UpdateId == h.UpdateId)).ToList();
        Update(remove, missing.Select(h => h with { ExpiresOn = now }));
        return new ReleasedHold(hold, ReleaseReason.Manual);
    }

    public async Task<InstalledUpdate> GetInstalledAsync(string kbText, CancellationToken ct)
    {
        var kb = RequireKb(kbText);
        return (await updates.GetHistoryAsync(500, ct)).Where(u => u.Kb == kb).MaxBy(u => u.InstalledOn)
            ?? throw new PatchLightException(L("{0} isn't installed on this PC.", kb));
    }

    public async Task<IReadOnlyList<HistoryItem>> HistoryAsync(int days, CancellationToken ct)
    {
        var data = await issues.GetAsync(windowsVersion, ct);
        var cutoff = time.GetUtcNow().AddDays(-days);
        var installed = (await updates.GetHistoryAsync(500, ct))
            .Where(u => u.Kb is not null && u.InstalledOn >= cutoff)
            .GroupBy(u => u.Kb)
            .Select(g => g.MaxBy(u => u.InstalledOn)!)
            .OrderBy(u => u.InstalledOn)
            .ToList();

        // Blame the update that brought each open problem: the exact KB if installed,
        // otherwise the first later update on the same build line.
        var blame = new Dictionary<string, List<KnownIssue>>();
        foreach (var issue in data.Issues.Where(i => i.Status != IssueStatus.Resolved))
        {
            var culprit = installed.FirstOrDefault(u => u.Kb == issue.OriginatingKb)
                ?? installed.FirstOrDefault(u => VerdictEngine.Affects(issue, kb: null, u.Build));
            if (culprit is null) continue;
            if (!blame.TryGetValue(culprit.Kb!, out var list)) blame[culprit.Kb!] = list = [];
            list.Add(issue);
        }

        return installed
            .OrderByDescending(u => u.InstalledOn)
            .Select(u => new HistoryItem(u, blame.GetValueOrDefault(u.Kb!) ?? []))
            .ToList();
    }

    private DateOnly Today() => DateOnly.FromDateTime(time.GetLocalNow().DateTime);

    private static HashSet<string> OpenIds(IEnumerable<KnownIssue> issues) =>
        issues.Where(i => i.Status != IssueStatus.Resolved).Select(i => i.Id).ToHashSet();

    private UpdateVerdict Judge(PendingUpdate update, IReadOnlyList<KnownIssue> current,
        Dictionary<string, IReadOnlyList<KnownIssue>?> upgrades) =>
        !update.IsFeatureUpdate ? VerdictEngine.Judge(update, current, Today(), CountBusinessIssues)
        : upgrades[update.TargetVersion!] is { } target ? VerdictEngine.JudgeUpgrade(update, target, CountBusinessIssues)
        : VerdictEngine.UpgradeUnknown(update);

    private async Task<IReadOnlyList<NewsArticle>> NewsAsync(CancellationToken ct)
    {
        if (News is null) return [];
        try
        {
            return await News.GetAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return [];
        }
    }

    // Each offered upgrade is judged against its own version's page. One that can't be read becomes "wait",
    // not a failed check.
    private async Task<Dictionary<string, IReadOnlyList<KnownIssue>?>> UpgradeIssuesAsync(
        IReadOnlyList<PendingUpdate> pending, CancellationToken ct)
    {
        var result = new Dictionary<string, IReadOnlyList<KnownIssue>?>(StringComparer.OrdinalIgnoreCase);
        foreach (var version in pending.Where(u => u.IsFeatureUpdate).Select(u => u.TargetVersion!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                result[version] = (await issues.GetAsync(version, ct)).Issues;
            }
            catch (PatchLightException)
            {
                result[version] = null;
            }
        }
        return result;
    }

    // A KB number, or a Windows version like 26H2 for an upgrade.
    private static string RequireKey(string text) =>
        KbNumber.Normalize(text)
        ?? (System.Text.RegularExpressions.Regex.IsMatch(text.Trim(), @"^\d{2}[Hh]\d$") ? text.Trim().ToUpperInvariant() : null)
        ?? throw new PatchLightException(L("'{0}' isn't an update number. Use one like KB5127648, or a Windows version like 26H2.", text));

    private static string RequireKb(string text) =>
        KbNumber.Normalize(text)
        ?? throw new PatchLightException(L("'{0}' isn't an update number. Use one like KB5127648.", text));
}
