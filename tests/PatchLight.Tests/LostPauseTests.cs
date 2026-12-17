using Microsoft.Extensions.Time.Testing;
using PatchLight.Core;
using static PatchLight.Tests.StatusSummaryTests;
using static PatchLight.Tests.VerdictEngineTests;

namespace PatchLight.Tests;

// A pause must always end. Windows sometimes leaves an update out of its list for a while, and the app and the hourly
// check run side by side: neither may leave an update hidden with nothing to resume it.
public sealed class LostPauseTests : IDisposable
{
    private const string Kb = "KB5127648";
    private readonly string dir = Path.Combine(Path.GetTempPath(), "patchlight-lost-" + Guid.NewGuid());
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 10, 13, 17, 0, 0, TimeSpan.Zero));
    private readonly FakeUpdateClient updates = new();
    private readonly FakeIssueSource issues;
    private readonly HoldStore holds;
    private readonly PatchLightService service;
    private ProtectionSettings settings = new();

    public LostPauseTests()
    {
        issues = new FakeIssueSource(time);
        issues.Issues.Add(Issue(IssueStatus.Confirmed, kb: Kb));
        updates.Pending.Add(Update());
        holds = new HoldStore(Path.Combine(dir, "holds.json"));
        service = new PatchLightService(updates, issues, holds, time, "25H2");
    }

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private async Task<CheckResult> Hourly()
    {
        time.Advance(TimeSpan.FromHours(1));
        var result = await service.CheckAsync(true, CancellationToken.None);
        settings = settings with { LetThrough = (await service.ProtectAsync(result, settings, false, CancellationToken.None)).LetThrough };
        return result;
    }

    private PendingUpdate Missing()
    {
        var update = updates.Pending.Single();
        updates.Pending.Clear();
        return update;
    }

    [Fact]
    public async Task Pause_survives_a_check_where_windows_leaves_the_update_out_and_still_ends()
    {
        await Hourly();
        var update = Missing();
        Assert.True(update.IsHidden);
        await Hourly();
        updates.Pending.Add(update);
        Assert.Single((await Hourly()).ActiveHolds);

        time.Advance(TimeSpan.FromDays(14));
        await Hourly();
        Assert.False(updates.Pending.Single().IsHidden);
        await Hourly();
        Assert.False(updates.Pending.Single().IsHidden);   // and it isn't paused again for the same problem
    }

    [Fact]
    public async Task Update_that_was_missing_when_microsoft_fixed_it_is_resumed_when_it_returns()
    {
        await Hourly();
        var update = Missing();
        issues.Issues.Clear();
        await Hourly();
        updates.Pending.Add(update);
        Assert.Equal(ReleaseReason.Fixed, Assert.Single((await Hourly()).Released).Reason);
        Assert.False(updates.Pending.Single().IsHidden);
    }

    [Fact]
    public async Task Update_that_returns_after_its_pause_ended_is_resumed()
    {
        await Hourly();
        var update = Missing();
        time.Advance(TimeSpan.FromDays(30));
        var away = await Hourly();
        Assert.Empty(away.ActiveHolds);
        Assert.Empty(away.Released);
        updates.Pending.Add(update);
        await Hourly();
        Assert.False(updates.Pending.Single().IsHidden);
    }

    [Fact]
    public async Task Offline_check_remembers_an_ended_pause_whose_update_is_missing()
    {
        await service.HoldAsync(Kb, 14, "Paused by you", CancellationToken.None);
        var update = Missing();
        time.Advance(TimeSpan.FromDays(15));
        Assert.Empty(await service.ReleaseExpiredAsync(CancellationToken.None));
        updates.Pending.Add(update);
        Assert.Single(await service.ReleaseExpiredAsync(CancellationToken.None));
        Assert.False(updates.Pending.Single().IsHidden);
        Assert.Empty(holds.Load());
    }

    [Fact]
    public async Task Pause_added_while_a_check_runs_is_kept()
    {
        await service.HoldAsync(Kb, 14, "Paused by you", CancellationToken.None);
        time.Advance(TimeSpan.FromDays(14));
        var other = new Hold("KB5000001", "id-other", time.GetUtcNow(), time.GetUtcNow().AddDays(14), "Paused by you");
        // The app saves its pause while the hourly check is busy resuming this one.
        var slow = new MeanwhileClient(updates, () => holds.Save([.. holds.Load(), other]));
        await new PatchLightService(slow, issues, holds, time, "25H2").CheckAsync(true, CancellationToken.None);
        Assert.Equal([other], holds.Load());
    }

    [Fact]
    public async Task New_revision_of_a_paused_update_is_paused_too_and_both_resume()
    {
        await Hourly();
        var old = Missing();
        updates.Pending.Add(old with { UpdateId = "id-new", IsHidden = false });
        await Hourly();
        Assert.True(updates.Pending.Single().IsHidden);
        Assert.Equal(2, holds.Load().Count);

        updates.Pending.Add(old);
        await service.ReleaseAsync(Kb, CancellationToken.None);
        Assert.All(updates.Pending, u => Assert.False(u.IsHidden));
        Assert.Empty(holds.Load());
    }

    [Fact]
    public async Task Resuming_an_update_windows_does_not_list_works_when_it_returns()
    {
        await service.HoldAsync(Kb, 14, "Paused by you", CancellationToken.None);
        var update = Missing();
        await service.ReleaseAsync(Kb, CancellationToken.None);
        updates.Pending.Add(update);
        await Hourly();
        Assert.False(updates.Pending.Single().IsHidden);
    }

    // What PatchLight 0.7.0 and older could leave behind.
    [Fact]
    public async Task Hidden_update_without_a_pause_is_shown_and_can_be_resumed_for_good()
    {
        updates.Pending[0] = updates.Pending[0] with { IsHidden = true };
        var result = await Hourly();
        Assert.True(updates.Pending.Single().IsHidden);   // it may have been hidden on purpose, so it's only reported
        Assert.Equal(Kb, Assert.Single(result.Untracked).Kb);
        Assert.Equal(0, StatusSummary.ProtectedCount(result));
        var card = Assert.Single(UpdateCard.Build(result));
        Assert.True(card.CanResume);
        Assert.Contains("Press Resume", card.HiddenNote);

        var released = await service.ReleaseAsync(Kb, CancellationToken.None);
        settings = settings.WithLetThrough(released.Hold.Kb, released.Hold.IssueIds);
        Assert.Empty((await Hourly()).Untracked);
        Assert.False(updates.Pending.Single().IsHidden);
    }

    [Fact]
    public async Task Hidden_update_nothing_resumes_comes_first_and_paused_ones_last()
    {
        updates.Pending[0] = updates.Pending[0] with { IsHidden = true };
        updates.Pending.Insert(0, Update("KB5000002"));
        updates.Pending.Insert(0, Update("KB5000003"));
        await service.HoldAsync("KB5000003", 14, "Paused by you", CancellationToken.None);
        var cards = UpdateCard.Build(await service.CheckAsync(true, CancellationToken.None));
        Assert.Equal([Kb, "KB5000002", "KB5000003"], cards.Select(c => c.Kb));
        Assert.Null(cards[2].HiddenNote);
    }

    [Fact]
    public async Task Tells_once_about_a_hidden_update_and_never_about_paused_ones()
    {
        updates.Pending[0] = updates.Pending[0] with { IsHidden = true };
        var (alerts, next) = AlertPlanner.Plan(new AppState(), await Hourly());
        Assert.Equal("KB5127648 is hidden and won't install", Assert.Single(alerts).Title);
        Assert.Empty(AlertPlanner.Plan(next, await Hourly()).Alerts);

        await service.ReleaseAsync(Kb, CancellationToken.None);
        await Hourly();
        Assert.Empty(AlertPlanner.Plan(new AppState(), await Hourly()).Alerts);
    }

    [Fact]
    public async Task Update_resumed_while_the_app_checks_is_not_reported_as_hidden()
    {
        await service.HoldAsync(Kb, 14, "Paused by you", CancellationToken.None);
        var racing = new MeanwhileClient(updates, () => { }, afterList: () => holds.Save([]));
        var result = await new PatchLightService(racing, issues, holds, time, "25H2").CheckAsync(false, CancellationToken.None);
        Assert.Empty(result.Untracked);
    }

    private sealed class MeanwhileClient(FakeUpdateClient inner, Action whileHiding, Action? afterList = null) : IUpdateClient
    {
        public async Task<IReadOnlyList<PendingUpdate>> GetPendingAsync(CancellationToken ct)
        {
            var list = await inner.GetPendingAsync(ct);
            afterList?.Invoke();
            return list;
        }

        public async Task SetHiddenAsync(string updateId, bool hidden, CancellationToken ct)
        {
            await inner.SetHiddenAsync(updateId, hidden, ct);
            whileHiding();
        }

        public Task<IReadOnlyList<InstalledUpdate>> GetHistoryAsync(int max, CancellationToken ct) => inner.GetHistoryAsync(max, ct);
    }
}
