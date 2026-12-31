using Esi.Platform.Power;
using Microsoft.Data.Sqlite;

namespace Esi.Service;

/// <summary>
/// One scheduled power action as it is stored (fork addition: 定时关机 / 定时重启).
/// </summary>
public sealed class PowerScheduleRow
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "shutdown";
    public string Repeat { get; set; } = "once";
    public long? At { get; set; }
    public int? Hour { get; set; }
    public int? Minute { get; set; }
    public int GraceSeconds { get; set; } = 60;
    public bool Force { get; set; }
    public string? Message { get; set; }
    public long CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public long NextRunAt { get; set; }
    public long? LastRunAt { get; set; }
    public bool Enabled { get; set; } = true;

    public PowerSchedule ToDto() => new()
    {
        Id = Id,
        Kind = Kind,
        Repeat = Repeat,
        At = At,
        Hour = Hour,
        Minute = Minute,
        GraceSeconds = GraceSeconds,
        Force = Force,
        Message = Message,
        CreatedAt = CreatedAt,
        CreatedBy = CreatedBy,
        NextRunAt = NextRunAt,
        LastRunAt = LastRunAt,
    };
}

/// <summary>
/// The clock arithmetic behind the scheduler. Kept pure and separate from the database so
/// the "when does this next fire" question has one answer that can be tested without SQLite.
/// </summary>
public static class PowerScheduleMath
{
    /// <summary>A one-off schedule has to be at least this far in the future to be accepted.</summary>
    public const int MinLeadSeconds = 5;

    /// <summary>
    /// How late a due schedule may still run. Anything older than this was due while the PC
    /// was off or asleep; firing it at boot would shut the machine down the moment it starts,
    /// so it is reported as missed instead and daily schedules simply roll to the next slot.
    /// </summary>
    public const int LatenessToleranceSeconds = 180;

    public const int MaxGraceSeconds = 600;

    /// <summary>
    /// The next time the local wall clock reads <paramref name="hour"/>:<paramref name="minute"/>
    /// strictly after <paramref name="nowUnix"/>. Today if that moment is still ahead, otherwise
    /// tomorrow.
    /// </summary>
    public static long NextDailyRun(long nowUnix, int hour, int minute, TimeZoneInfo zone)
    {
        var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(nowUnix), zone);
        var candidate = new DateTimeOffset(nowLocal.Year, nowLocal.Month, nowLocal.Day, hour, minute, 0, nowLocal.Offset);
        if (candidate.ToUnixTimeSeconds() <= nowUnix)
            candidate = candidate.AddDays(1);
        return candidate.ToUnixTimeSeconds();
    }

    public static bool IsMissed(long nowUnix, long nextRunAtUnix) =>
        nowUnix - nextRunAtUnix > LatenessToleranceSeconds;
}

/// <summary>
/// Persistent scheduled shutdown/restart (fork addition: 定时关机 / 定时重启).
/// <para>
/// Rows live in the agent's SQLite database so a schedule survives service restarts and a
/// reboot. <see cref="PowerScheduleWorker"/> ticks this service a few times a minute; when a
/// row is due the same <see cref="PowerService.Shutdown"/> path the phone button uses is taken,
/// so forced/graceful behaviour, audit and the session-0 routing stay identical.
/// </para>
/// </summary>
public sealed class PowerScheduleService
{
    private readonly ILogger<PowerScheduleService> _log;
    private readonly AgentDatabase _database;
    private readonly NotificationEngine? _notifications;
    private readonly Func<PowerScheduleRow, PowerOutcome> _execute;
    private readonly TimeZoneInfo _zone;
    private readonly Func<long> _now;

    public PowerScheduleService(
        ILogger<PowerScheduleService> log,
        AgentDatabase database,
        PowerService power,
        NotificationEngine notifications)
        : this(
            log,
            database,
            notifications,
            row => power.Shutdown(row.Kind == "restart", row.Force, row.GraceSeconds, row.Message),
            TimeZoneInfo.Local,
            AgentDatabase.NowUnix)
    {
    }

    internal PowerScheduleService(
        ILogger<PowerScheduleService> log,
        AgentDatabase database,
        NotificationEngine? notifications,
        Func<PowerScheduleRow, PowerOutcome> execute,
        TimeZoneInfo? zone = null,
        Func<long>? now = null)
    {
        _log = log;
        _database = database;
        _notifications = notifications;
        _execute = execute;
        _zone = zone ?? TimeZoneInfo.Local;
        _now = now ?? AgentDatabase.NowUnix;
    }

    /// <summary>Active schedules, soonest first.</summary>
    public PowerScheduleListResponse List()
    {
        var now = _now();
        var result = new PowerScheduleListResponse { ServerTime = now, Schedules = [] };

        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, kind, repeat_mode, at, hour, minute, grace_seconds, force, message,
                   created_at, created_by, next_run_at, last_run_at, enabled
            FROM power_schedules
            WHERE enabled = 1
            ORDER BY next_run_at ASC;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Schedules.Add(ReadRow(reader).ToDto());

        return result;
    }

    /// <summary>
    /// Validates and stores a new schedule. Returns either the stored row or a sentence that
    /// says exactly which field was wrong, so the phone can show it as-is.
    /// </summary>
    public (PowerSchedule? Schedule, string? Error) Create(PowerScheduleCreateRequest request, string? createdBy)
    {
        var kind = (request.Kind ?? "").Trim().ToLowerInvariant();
        if (kind != "shutdown" && kind != "restart")
            return (null, "kind must be 'shutdown' or 'restart'.");

        var repeat = (request.Repeat ?? "").Trim().ToLowerInvariant();
        if (repeat != "once" && repeat != "daily")
            return (null, "repeat must be 'once' or 'daily'.");

        var now = _now();
        var grace = Math.Clamp(request.GraceSeconds <= 0 ? 60 : request.GraceSeconds, 0, PowerScheduleMath.MaxGraceSeconds);

        long? at = null;
        int? hour = null;
        int? minute = null;
        long nextRunAt;

        if (repeat == "once")
        {
            if (request.At is null)
                return (null, "at (Unix seconds) is required when repeat is 'once'.");
            if (request.At.Value < now + PowerScheduleMath.MinLeadSeconds)
                return (null, "at must be at least a few seconds in the future; pick a later time.");
            at = request.At.Value;
            nextRunAt = at.Value;
        }
        else
        {
            if (request.Hour is null || request.Minute is null)
                return (null, "hour and minute are required when repeat is 'daily'.");
            if (request.Hour.Value < 0 || request.Hour.Value > 23)
                return (null, "hour must be between 0 and 23.");
            if (request.Minute.Value < 0 || request.Minute.Value > 59)
                return (null, "minute must be between 0 and 59.");

            hour = request.Hour.Value;
            minute = request.Minute.Value;
            nextRunAt = PowerScheduleMath.NextDailyRun(now, hour.Value, minute.Value, _zone);
        }

        var row = new PowerScheduleRow
        {
            Id = EsiCrypto.NewDeviceId(),
            Kind = kind,
            Repeat = repeat,
            At = at,
            Hour = hour,
            Minute = minute,
            GraceSeconds = grace,
            Force = request.Force,
            Message = string.IsNullOrWhiteSpace(request.Message) ? null : request.Message!.Trim(),
            CreatedAt = now,
            CreatedBy = createdBy,
            NextRunAt = nextRunAt,
            LastRunAt = null,
            Enabled = true,
        };

        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO power_schedules
                (id, kind, repeat_mode, at, hour, minute, grace_seconds, force, message,
                 created_at, created_by, next_run_at, last_run_at, enabled)
            VALUES
                ($id, $kind, $repeat, $at, $hour, $minute, $grace, $force, $message,
                 $created, $by, $next, NULL, 1);
            """;
        command.Parameters.AddWithValue("$id", row.Id);
        command.Parameters.AddWithValue("$kind", row.Kind);
        command.Parameters.AddWithValue("$repeat", row.Repeat);
        command.Parameters.AddWithValue("$at", AgentDatabase.DbValue(row.At));
        command.Parameters.AddWithValue("$hour", AgentDatabase.DbValue(row.Hour));
        command.Parameters.AddWithValue("$minute", AgentDatabase.DbValue(row.Minute));
        command.Parameters.AddWithValue("$grace", row.GraceSeconds);
        command.Parameters.AddWithValue("$force", row.Force ? 1 : 0);
        command.Parameters.AddWithValue("$message", AgentDatabase.DbValue(row.Message));
        command.Parameters.AddWithValue("$created", row.CreatedAt);
        command.Parameters.AddWithValue("$by", AgentDatabase.DbValue(row.CreatedBy));
        command.Parameters.AddWithValue("$next", row.NextRunAt);
        command.ExecuteNonQuery();

        return (row.ToDto(), null);
    }

    /// <summary>Removes a schedule. False when the id is unknown (already cancelled or fired).</summary>
    public bool Cancel(string id)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM power_schedules WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// One scheduler pass: fire every schedule that has come due, roll daily ones forward and
    /// retire one-off ones. Returns how many power actions were actually accepted.
    /// </summary>
    public int Tick()
    {
        var now = _now();
        var fired = 0;

        foreach (var row in LoadDue(now))
        {
            if (PowerScheduleMath.IsMissed(now, row.NextRunAt))
            {
                _log.LogWarning(
                    "Power schedule {Id} ({Kind}, {Repeat}) was due at {Due} while the agent was not running; not firing it late",
                    row.Id, row.Kind, row.Repeat, row.NextRunAt);
                Advance(row, now, ran: false);
                continue;
            }

            PowerOutcome outcome;
            try
            {
                outcome = _execute(row);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Power schedule {Id} could not be executed", row.Id);
                continue;
            }

            if (outcome.Accepted)
            {
                fired++;
                _log.LogInformation(
                    "Power schedule {Id} fired: {Kind} with {Grace}s grace", row.Id, row.Kind, row.GraceSeconds);
                _notifications?.RaiseEvent(
                    "power",
                    $"Scheduled {row.Kind} started",
                    outcome.Detail ?? $"Scheduled from {row.CreatedBy ?? "the phone"}.");
                Advance(row, now, ran: true);
            }
            else
            {
                // Leave the row untouched so the next tick retries; if the refusal outlasts the
                // lateness tolerance the branch above retires it rather than retrying forever.
                _log.LogWarning("Power schedule {Id} could not run yet: {Detail}", row.Id, outcome.Detail);
            }
        }

        return fired;
    }

    private List<PowerScheduleRow> LoadDue(long now)
    {
        var rows = new List<PowerScheduleRow>();
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, kind, repeat_mode, at, hour, minute, grace_seconds, force, message,
                   created_at, created_by, next_run_at, last_run_at, enabled
            FROM power_schedules
            WHERE enabled = 1 AND next_run_at <= $now
            ORDER BY next_run_at ASC;
            """;
        command.Parameters.AddWithValue("$now", now);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(ReadRow(reader));
        return rows;
    }

    private void Advance(PowerScheduleRow row, long now, bool ran)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();

        if (row.Repeat == "daily" && row.Hour is int hour && row.Minute is int minute)
        {
            var next = PowerScheduleMath.NextDailyRun(now, hour, minute, _zone);
            command.CommandText = ran
                ? "UPDATE power_schedules SET next_run_at = $next, last_run_at = $last WHERE id = $id;"
                : "UPDATE power_schedules SET next_run_at = $next WHERE id = $id;";
            command.Parameters.AddWithValue("$next", next);
            if (ran) command.Parameters.AddWithValue("$last", now);
        }
        else
        {
            command.CommandText = ran
                ? "UPDATE power_schedules SET enabled = 0, last_run_at = $last WHERE id = $id;"
                : "UPDATE power_schedules SET enabled = 0 WHERE id = $id;";
            if (ran) command.Parameters.AddWithValue("$last", now);
        }

        command.Parameters.AddWithValue("$id", row.Id);
        command.ExecuteNonQuery();
    }

    private static PowerScheduleRow ReadRow(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        Kind = reader.GetString(1),
        Repeat = reader.GetString(2),
        At = reader.IsDBNull(3) ? null : reader.GetInt64(3),
        Hour = reader.IsDBNull(4) ? null : reader.GetInt32(4),
        Minute = reader.IsDBNull(5) ? null : reader.GetInt32(5),
        GraceSeconds = reader.GetInt32(6),
        Force = reader.GetInt32(7) != 0,
        Message = reader.IsDBNull(8) ? null : reader.GetString(8),
        CreatedAt = reader.GetInt64(9),
        CreatedBy = reader.IsDBNull(10) ? null : reader.GetString(10),
        NextRunAt = reader.GetInt64(11),
        LastRunAt = reader.IsDBNull(12) ? null : reader.GetInt64(12),
        Enabled = reader.GetInt32(13) != 0,
    };
}

/// <summary>
/// Drives <see cref="PowerScheduleService.Tick"/> while the agent runs. Five seconds is well
/// inside the one-minute resolution the phone UI offers, and cheap: one indexed SELECT.
/// </summary>
public sealed class PowerScheduleWorker(
    ILogger<PowerScheduleWorker> log,
    PowerScheduleService schedules) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                schedules.Tick();
            }
            catch (Exception ex)
            {
                // A scheduler failure must never take the whole agent down; the next tick retries.
                log.LogError(ex, "Power schedule tick failed");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                    break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
