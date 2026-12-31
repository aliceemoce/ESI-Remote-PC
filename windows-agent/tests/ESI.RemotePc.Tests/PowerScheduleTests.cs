using Esi.Core;
using Esi.Core.Storage;
using Esi.Platform.Power;
using Esi.Protocol;
using Esi.Service;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Esi.Tests;

/// <summary>
/// Fork addition: scheduled shutdown / restart (定时关机 / 定时重启).
/// <para>
/// The scheduler decides on its own to take the machine down, so the clock arithmetic, the
/// validation and the "do not fire a schedule that was missed while the PC was off" rule are
/// all pinned here rather than trusted. The power action itself is a delegate so the tests
/// never shut anything down.
/// </para>
/// </summary>
public sealed class PowerScheduleTests : IDisposable
{
    private static readonly long Base = new DateTimeOffset(2026, 1, 15, 10, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    private readonly string _dir;
    private readonly AgentDatabase _database;
    private readonly List<PowerScheduleRow> _executed = [];
    private long _now = Base;
    private bool _accept = true;

    public PowerScheduleTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "esi-schedules-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(_dir);

        var options = new AgentOptions { DataDirectory = _dir, Version = "1.0.0" };
        _database = new AgentDatabase(NullLogger<AgentDatabase>.Instance, options);
        _database.EnsureCreated();
    }

    public void Dispose()
    {
        try { _database.Dispose(); } catch { /* best effort */ }
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private PowerScheduleService Service() =>
        new(
            NullLogger<PowerScheduleService>.Instance,
            _database,
            null,
            row =>
            {
                _executed.Add(row);
                return _accept ? PowerOutcome.Ok() : PowerOutcome.Fail("busy");
            },
            TimeZoneInfo.Utc,
            () => _now);

    // -----------------------------------------------------------------------------
    // Clock arithmetic
    // -----------------------------------------------------------------------------

    [Fact]
    public void A_daily_time_still_ahead_today_runs_today()
    {
        var next = PowerScheduleMath.NextDailyRun(Base, 23, 30, TimeZoneInfo.Utc);

        Assert.Equal(new DateTimeOffset(2026, 1, 15, 23, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds(), next);
    }

    [Fact]
    public void A_daily_time_already_passed_runs_tomorrow()
    {
        var next = PowerScheduleMath.NextDailyRun(Base, 9, 0, TimeZoneInfo.Utc);

        Assert.Equal(new DateTimeOffset(2026, 1, 16, 9, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), next);
    }

    [Fact]
    public void A_daily_time_equal_to_now_runs_tomorrow_never_twice_in_one_day()
    {
        var next = PowerScheduleMath.NextDailyRun(Base, 10, 0, TimeZoneInfo.Utc);

        Assert.Equal(new DateTimeOffset(2026, 1, 16, 10, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), next);
    }

    // -----------------------------------------------------------------------------
    // Validation
    // -----------------------------------------------------------------------------

    [Theory]
    [InlineData("sleep", "once")]
    [InlineData("shutdown", "weekly")]
    public void Unknown_kind_or_repeat_is_rejected_with_a_sentence(string kind, string repeat)
    {
        var (schedule, error) = Service().Create(
            new PowerScheduleCreateRequest { Kind = kind, Repeat = repeat, At = Base + 600 }, "phone");

        Assert.Null(schedule);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void A_one_off_schedule_in_the_past_is_rejected()
    {
        var (schedule, error) = Service().Create(
            new PowerScheduleCreateRequest { Kind = "shutdown", Repeat = "once", At = Base - 10 }, "phone");

        Assert.Null(schedule);
        Assert.Contains("future", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(24, 0)]
    [InlineData(-1, 30)]
    [InlineData(12, 60)]
    public void Daily_schedule_rejects_an_impossible_clock_time(int hour, int minute)
    {
        var (schedule, error) = Service().Create(
            new PowerScheduleCreateRequest { Kind = "shutdown", Repeat = "daily", Hour = hour, Minute = minute }, "phone");

        Assert.Null(schedule);
        Assert.NotNull(error);
    }

    // -----------------------------------------------------------------------------
    // One-off schedules
    // -----------------------------------------------------------------------------

    [Fact]
    public void A_one_off_schedule_fires_once_when_due_and_then_disappears()
    {
        var service = Service();
        var (schedule, error) = service.Create(
            new PowerScheduleCreateRequest
            {
                Kind = "shutdown",
                Repeat = "once",
                At = Base + 600,
                GraceSeconds = 45,
                Force = true,
                Message = "晚安",
            }, "20S");

        Assert.Null(error);
        Assert.NotNull(schedule);
        Assert.Equal(Base + 600, schedule!.NextRunAt);
        Assert.Single(service.List().Schedules);

        _now = Base + 599;
        Assert.Equal(0, service.Tick());
        Assert.Empty(_executed);

        _now = Base + 600;
        Assert.Equal(1, service.Tick());
        var fired = Assert.Single(_executed);
        Assert.Equal("shutdown", fired.Kind);
        Assert.Equal(45, fired.GraceSeconds);
        Assert.True(fired.Force);
        Assert.Equal("晚安", fired.Message);
        Assert.Equal("20S", fired.CreatedBy);

        // Retired: a second tick must not fire it again.
        _now = Base + 605;
        Assert.Equal(0, service.Tick());
        Assert.Empty(service.List().Schedules);
    }

    [Fact]
    public void A_refused_power_action_is_retried_on_the_next_tick()
    {
        var service = Service();
        service.Create(new PowerScheduleCreateRequest { Kind = "shutdown", Repeat = "once", At = Base + 60 }, "phone");

        _accept = false;
        _now = Base + 60;
        Assert.Equal(0, service.Tick());
        Assert.Single(_executed);

        _accept = true;
        _now = Base + 65;
        Assert.Equal(1, service.Tick());
        Assert.Equal(2, _executed.Count);
        Assert.Empty(service.List().Schedules);
    }

    [Fact]
    public void A_one_off_schedule_missed_while_the_pc_was_off_is_not_fired_late()
    {
        var service = Service();
        service.Create(new PowerScheduleCreateRequest { Kind = "shutdown", Repeat = "once", At = Base + 60 }, "phone");

        _now = Base + 60 + PowerScheduleMath.LatenessToleranceSeconds + 1;
        Assert.Equal(0, service.Tick());
        Assert.Empty(_executed);
        Assert.Empty(service.List().Schedules);
    }

    // -----------------------------------------------------------------------------
    // Daily schedules
    // -----------------------------------------------------------------------------

    [Fact]
    public void A_daily_schedule_fires_and_rolls_forward_to_the_next_day()
    {
        var service = Service();
        var (schedule, error) = service.Create(
            new PowerScheduleCreateRequest { Kind = "restart", Repeat = "daily", Hour = 23, Minute = 30 }, "phone");

        Assert.Null(error);
        var firstRun = new DateTimeOffset(2026, 1, 15, 23, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Assert.Equal(firstRun, schedule!.NextRunAt);

        _now = firstRun;
        Assert.Equal(1, service.Tick());
        Assert.Equal("restart", Assert.Single(_executed).Kind);

        var active = Assert.Single(service.List().Schedules);
        var tomorrow = new DateTimeOffset(2026, 1, 16, 23, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Assert.Equal(tomorrow, active.NextRunAt);
        Assert.Equal(firstRun, active.LastRunAt);

        // Same instant again: nothing left to do.
        Assert.Equal(0, service.Tick());
    }

    [Fact]
    public void A_daily_schedule_missed_while_the_pc_was_off_rolls_to_the_next_slot_instead_of_firing()
    {
        var service = Service();
        service.Create(new PowerScheduleCreateRequest { Kind = "shutdown", Repeat = "daily", Hour = 23, Minute = 30 }, "phone");

        var firstRun = new DateTimeOffset(2026, 1, 15, 23, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        _now = firstRun + 3600;
        Assert.Equal(0, service.Tick());
        Assert.Empty(_executed);

        var active = Assert.Single(service.List().Schedules);
        Assert.Equal(new DateTimeOffset(2026, 1, 16, 23, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds(), active.NextRunAt);
        Assert.Null(active.LastRunAt);
    }

    // -----------------------------------------------------------------------------
    // Cancelling
    // -----------------------------------------------------------------------------

    [Fact]
    public void Cancelling_removes_the_schedule_and_an_unknown_id_reports_false()
    {
        var service = Service();
        var (schedule, _) = service.Create(
            new PowerScheduleCreateRequest { Kind = "shutdown", Repeat = "once", At = Base + 300 }, "phone");

        Assert.True(service.Cancel(schedule!.Id));
        Assert.Empty(service.List().Schedules);

        _now = Base + 300;
        Assert.Equal(0, service.Tick());
        Assert.Empty(_executed);

        Assert.False(service.Cancel(schedule.Id));
        Assert.False(service.Cancel("does-not-exist"));
    }
}
