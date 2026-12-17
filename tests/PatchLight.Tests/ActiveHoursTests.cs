using Microsoft.Extensions.Time.Testing;
using PatchLight.Core;
using PatchLight.Windows;

namespace PatchLight.Tests;

public sealed class ActiveHoursTests : IDisposable
{
    private sealed class FakeValues : IPolicyValues
    {
        public Dictionary<string, int> Values { get; init; } = [];
        public List<string> Writes { get; } = [];
        public bool Refuse { get; set; }
        public int? Get(string name) => Values.TryGetValue(name, out var v) ? v : null;

        public void Set(string name, int value)
        {
            if (Refuse) throw new UnauthorizedAccessException();
            Writes.Add(name);
            Values[name] = value;
        }

        public void Delete(string name)
        {
            if (Refuse) throw new UnauthorizedAccessException();
            Values.Remove(name);
        }
    }

    // Like a PC where nobody picked hours by hand: Windows adjusts them, and there is no "automatic" value at all.
    private readonly FakeValues values = new() { Values = { [ActiveHours.Start] = 9, [ActiveHours.End] = 2 } };
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 17, 20, 0, 0, TimeSpan.Zero));
    private readonly string dir = Path.Combine(Path.GetTempPath(), "patchlight-hours-" + Guid.NewGuid());
    private readonly List<Alert> alerts = [];
    private bool managed;
    private bool restartPending;
    private TimeSpan uptime = TimeSpan.FromDays(30);

    public ActiveHoursTests() => ErrorLog.Path = Path.Combine(dir, "last-error.txt");

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private AppController Controller()
    {
        var updates = new FakeUpdateClient();
        var service = new PatchLightService(updates, new FakeIssueSource(time), new HoldStore(Path.Combine(dir, "holds.json")), time, "25H2");
        var controller = new AppController(() => new Backend
        {
            Service = service,
            Actions = null!,
            GetDailyCheckAsync = () => Task.FromResult(DailyCheckState.Off),
            GetStartWithWindows = () => false,
            SetStartWithWindows = _ => { },
            ActiveHours = new ActiveHoursAccess(values, () => managed, () => 18, () => restartPending, () => uptime),
        }, new AppStateStore(Path.Combine(dir, "app-state.json")), time);
        controller.AlertRaised += alerts.Add;
        return controller;
    }

    [Theory]
    [InlineData(12, 18, 3, 21)]
    [InlineData(0, 18, 15, 9)]
    [InlineData(20, 18, 11, 5)]
    [InlineData(12, 8, 8, 16)]
    [InlineData(23, 9, 19, 4)]
    public void The_window_surrounds_the_current_hour(int hour, int range, int start, int end) =>
        Assert.Equal((start, end), ActiveHours.Window(hour, range));

    [Fact]
    public void The_current_hour_is_well_inside_for_every_hour_and_range()
    {
        for (var range = 8; range <= 18; range++)
            for (var hour = 0; hour < 24; hour++)
            {
                var (start, end) = ActiveHours.Window(hour, range);
                Assert.Equal(range, (end - start + 24) % 24);
                Assert.True((hour - start + 24) % 24 >= 4);
                Assert.True((end - hour + 24) % 24 >= 4);
            }
    }

    [Theory]
    [InlineData(null, null, 18)]
    [InlineData(null, 10, 18)]
    [InlineData(1, 10, 10)]
    [InlineData(1, 3, 8)]
    [InlineData(1, 24, 18)]
    [InlineData(1, null, 18)]
    public void A_company_can_allow_fewer_hours(int? set, int? range, int expected) =>
        Assert.Equal(expected, ActiveHours.RangeFrom(set, range));

    [Fact]
    public void Turning_it_on_stops_windows_adjusting_the_hours_first()
    {
        var controller = Controller();
        Assert.True(controller.SetFewerRestarts(true).Succeeded);

        Assert.True(controller.FewerRestarts);
        Assert.Equal(ActiveHours.Automatic, values.Writes[0]);
        Assert.Equal(0, values.Get(ActiveHours.Automatic));
        var (start, end) = ActiveHours.Window(time.GetLocalNow().Hour, 18);
        Assert.Equal((start, end), (values.Get(ActiveHours.Start), values.Get(ActiveHours.End)));
    }

    [Fact]
    public void Never_writes_what_the_person_chose_in_windows()
    {
        values.Values[ActiveHours.ChosenStart] = 8;
        values.Values[ActiveHours.ChosenEnd] = 17;
        var controller = Controller();
        controller.SetFewerRestarts(true);
        time.Advance(TimeSpan.FromHours(5));
        controller.KeepActiveHours();
        controller.SetFewerRestarts(false);
        Assert.DoesNotContain(ActiveHours.ChosenStart, values.Writes);
        Assert.DoesNotContain(ActiveHours.ChosenEnd, values.Writes);
    }

    [Fact]
    public void Follows_the_clock_and_writes_only_when_the_hour_changes()
    {
        var controller = Controller();
        controller.SetFewerRestarts(true);
        values.Writes.Clear();

        time.Advance(TimeSpan.FromMinutes(5));
        controller.KeepActiveHours();
        Assert.Empty(values.Writes);

        time.Advance(TimeSpan.FromHours(10));
        controller.KeepActiveHours();
        Assert.Equal(ActiveHours.Window(time.GetLocalNow().Hour, 18), (values.Get(ActiveHours.Start)!.Value, values.Get(ActiveHours.End)!.Value));
    }

    [Fact]
    public void Turning_it_off_after_a_restart_puts_everything_back()
    {
        Controller().SetFewerRestarts(true);
        time.Advance(TimeSpan.FromHours(7));

        var next = Controller();   // PatchLight was closed and opened again
        next.KeepActiveHours();
        Assert.True(next.SetFewerRestarts(false).Succeeded);

        Assert.False(next.FewerRestarts);
        Assert.Equal(new Dictionary<string, int> { [ActiveHours.Start] = 9, [ActiveHours.End] = 2 }, values.Values);
        Assert.False(Controller().FewerRestarts);
    }

    [Fact]
    public void Hours_picked_in_windows_meanwhile_are_the_ones_that_come_back()
    {
        var controller = Controller();
        controller.SetFewerRestarts(true);
        foreach (var (name, value) in new[] { (ActiveHours.ChosenStart, 7), (ActiveHours.ChosenEnd, 16), (ActiveHours.Start, 7), (ActiveHours.End, 16) })
            values.Values[name] = value;
        controller.KeepActiveHours();
        controller.SetFewerRestarts(false);
        Assert.Equal((7, 16), (values.Get(ActiveHours.Start), values.Get(ActiveHours.End)));
    }

    [Fact]
    public void Automatic_hours_turned_back_on_in_windows_stay_on_afterwards()
    {
        values.Values[ActiveHours.Automatic] = 0;
        var controller = Controller();
        controller.SetFewerRestarts(true);
        values.Values[ActiveHours.Automatic] = 1;
        controller.KeepActiveHours();
        Assert.Equal(0, values.Get(ActiveHours.Automatic));
        controller.SetFewerRestarts(false);
        Assert.Equal(1, values.Get(ActiveHours.Automatic));
    }

    [Fact]
    public void A_nonsense_backup_is_not_written()
    {
        ActiveHours.Restore(values, new ActiveHoursBackup(99, 5, null, null, null));
        Assert.Equal((9, 2), (values.Get(ActiveHours.Start), values.Get(ActiveHours.End)));
    }

    [Fact]
    public void Does_nothing_while_off()
    {
        restartPending = true;
        var controller = Controller();
        controller.KeepActiveHours();
        time.Advance(TimeSpan.FromDays(5));
        controller.KeepActiveHours();
        Assert.Empty(values.Writes);
        Assert.Empty(alerts);
        Assert.False(controller.RestartOverdue);
    }

    [Fact]
    public void Company_hours_are_left_alone()
    {
        managed = true;
        var controller = Controller();
        var result = controller.SetFewerRestarts(true);
        Assert.False(result.Succeeded);
        Assert.Contains("organization", result.Message);
        Assert.False(controller.FewerRestarts);
        Assert.Empty(values.Writes);
    }

    [Fact]
    public void A_company_taking_over_later_stops_it_and_it_can_still_be_turned_off()
    {
        var controller = Controller();
        controller.SetFewerRestarts(true);
        managed = true;
        values.Writes.Clear();
        time.Advance(TimeSpan.FromHours(6));
        controller.KeepActiveHours();
        Assert.Empty(values.Writes);
        Assert.True(controller.SetFewerRestarts(false).Succeeded);
        Assert.Equal((9, 2), (values.Get(ActiveHours.Start), values.Get(ActiveHours.End)));
    }

    [Fact]
    public void Stays_off_when_windows_refuses()
    {
        values.Refuse = true;
        var controller = Controller();
        var result = controller.SetFewerRestarts(true);
        Assert.False(result.Succeeded);
        Assert.False(controller.FewerRestarts);
        Assert.False(Controller().FewerRestarts);
    }

    [Fact]
    public void Says_so_when_windows_starts_refusing_and_recovers()
    {
        var controller = Controller();
        controller.SetFewerRestarts(true);
        time.Advance(TimeSpan.FromHours(2));
        values.Refuse = true;
        controller.KeepActiveHours();
        Assert.False(controller.ActiveHoursWorking);
        Assert.False(controller.SetFewerRestarts(false).Succeeded);
        Assert.True(controller.FewerRestarts);   // the backup must survive

        values.Refuse = false;
        controller.KeepActiveHours();
        Assert.True(controller.ActiveHoursWorking);
    }

    [Fact]
    public void Reminds_once_when_a_restart_waits_three_days()
    {
        restartPending = true;
        var controller = Controller();
        controller.SetFewerRestarts(true);
        time.Advance(TimeSpan.FromDays(3) - TimeSpan.FromMinutes(1));
        controller.KeepActiveHours();
        Assert.Empty(alerts);

        time.Advance(TimeSpan.FromMinutes(1));
        controller.KeepActiveHours();
        controller.KeepActiveHours();
        Assert.Single(alerts);
        Assert.True(controller.RestartOverdue);

        restartPending = false;
        controller.KeepActiveHours();
        Assert.False(controller.RestartOverdue);
    }

    [Fact]
    public void A_restart_resets_the_wait()
    {
        restartPending = true;
        var controller = Controller();
        controller.SetFewerRestarts(true);
        time.Advance(TimeSpan.FromDays(4));
        uptime = TimeSpan.FromHours(1);   // restarted, and another update already waits
        controller.KeepActiveHours();
        Assert.Empty(alerts);
        Assert.False(controller.RestartOverdue);
    }
}
