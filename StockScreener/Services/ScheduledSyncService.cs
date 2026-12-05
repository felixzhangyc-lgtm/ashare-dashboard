using Npgsql;
using StockScreener.Models;

namespace StockScreener.Services;

/// <summary>
/// 后台自动定时调度服务：严格沿用原 Cloudflare Cron + GitHub Actions 的 5 个交易日北京时间档位
/// 09:15 / 09:40（T+1 两融与市值校准：四维牛熊）
/// 15:10 / 17:30 / 23:00（收盘快报、交易所官方终版、夜间兜底：四维牛熊 + 个股增量）
/// </summary>
public sealed class ScheduledSyncService : BackgroundService
{
    private static readonly TimeZoneInfo BeijingTz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

    public static readonly List<SchedulerSlotInfo> ScheduleSlots =
    [
        new("09:15", "MACRO_UPDATE", "四维牛熊", "拉取前一交易日 T+1 两融全行业披露与官方流通市值校准"),
        new("09:40", "MACRO_UPDATE", "四维牛熊", "T+1 两融数据二次补齐校准并入库 PostgreSQL"),
        new("15:10", "FULL_DAILY_BOTH", "四维牛熊 + 个股增量", "15:00 收盘后第一时间快报，同步宏观看板与全市场当日收盘日线"),
        new("17:30", "FULL_DAILY_BOTH", "四维牛熊 + 个股增量", "沪深交易所盘后官方流通市值落地后最终校准 + 分红财报增量"),
        new("23:00", "FULL_DAILY_BOTH", "四维牛熊 + 个股增量", "夜间兜底档位（沿用原 GitHub Actions 夜间补齐机制）"),
    ];

    private readonly DatabaseService _db;
    private readonly SyncCoordinator _sync;
    private readonly ILogger<ScheduledSyncService> _logger;
    private readonly HashSet<string> _firedToday = new();

    public ScheduledSyncService(DatabaseService db, SyncCoordinator sync, ILogger<ScheduledSyncService> logger)
    {
        _db = db;
        _sync = sync;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Brief startup wait so DB schema is initialized
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckAndTriggerAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "后台定时检查异常");
            }
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        }
    }

    private async Task CheckAndTriggerAsync(CancellationToken ct)
    {
        var (enabled, lastDate, lastSlot) = await ReadConfigFlagsAsync(ct);
        if (!enabled) return;

        var nowBj = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, BeijingTz);
        if (nowBj.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return;

        var today = DateOnly.FromDateTime(nowBj.DateTime);
        string hhmm = nowBj.ToString("HH:mm");

        var matched = ScheduleSlots.FirstOrDefault(s => s.TimeBeijing == hhmm);
        if (matched is null) return;

        string fireKey = $"{today:yyyy-MM-dd}_{matched.TimeBeijing}";
        if (_firedToday.Contains(fireKey) || (lastDate == today && lastSlot == matched.TimeBeijing))
            return;

        _firedToday.Add(fireKey);
        var (started, msg, _) = _sync.TryStart(new SyncStartRequest(matched.JobType, FullMode: false));
        string status = started ? "TRIGGERED" : "SKIPPED_BUSY";
        await UpdateLastRunAsync(today, matched.TimeBeijing, matched.JobType, status,
            started ? $"定时档位 {matched.TimeBeijing} 自动触发成功" : $"定时档位 {matched.TimeBeijing} 跳过：{msg}", ct);
        _logger.LogInformation("[定时调度] 北京时间 {Time} 触发 {JobType} -> {Status}", matched.TimeBeijing, matched.JobType, status);
    }

    public async Task<SchedulerStatusResponse> GetStatusAsync(CancellationToken ct = default)
    {
        bool enabled = true;
        DateTimeOffset? lastRunAt = null;
        string? lastSlot = null, lastJob = null, lastStatus = null, lastMsg = null;

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using (var cmd = new NpgsqlCommand("""
            SELECT enabled, last_run_at, last_triggered_slot, last_run_job_type, last_run_status, last_run_message
            FROM scheduler_config WHERE id = 1
            """, conn))
        await using (var rdr = await cmd.ExecuteReaderAsync(ct))
        {
            if (await rdr.ReadAsync(ct))
            {
                enabled = rdr.GetBoolean(0);
                if (!rdr.IsDBNull(1)) lastRunAt = rdr.GetFieldValue<DateTimeOffset>(1);
                if (!rdr.IsDBNull(2)) lastSlot = rdr.GetString(2);
                if (!rdr.IsDBNull(3)) lastJob = rdr.GetString(3);
                if (!rdr.IsDBNull(4)) lastStatus = rdr.GetString(4);
                if (!rdr.IsDBNull(5)) lastMsg = rdr.GetString(5);
            }
        }

        var (nextSlot, nextTime, countdown) = ComputeNextRun();
        return new SchedulerStatusResponse(
            enabled,
            nextSlot,
            nextTime?.ToString("yyyy-MM-dd HH:mm (ddd)"),
            countdown,
            lastRunAt,
            lastSlot,
            lastJob,
            lastStatus,
            lastMsg,
            ScheduleSlots);
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "UPDATE scheduler_config SET enabled = @e, updated_at = NOW() WHERE id = 1", conn);
        cmd.Parameters.AddWithValue("e", enabled);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<(bool Enabled, DateOnly? LastDate, string? LastSlot)> ReadConfigFlagsAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT enabled, last_triggered_date, last_triggered_slot FROM scheduler_config WHERE id = 1", conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (await rdr.ReadAsync(ct))
        {
            return (
                rdr.GetBoolean(0),
                rdr.IsDBNull(1) ? null : rdr.GetFieldValue<DateOnly>(1),
                rdr.IsDBNull(2) ? null : rdr.GetString(2));
        }
        return (true, null, null);
    }

    private async Task UpdateLastRunAsync(DateOnly date, string slot, string jobType, string status, string message, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE scheduler_config SET
                last_triggered_date = @d,
                last_triggered_slot = @slot,
                last_run_at = NOW(),
                last_run_job_type = @jt,
                last_run_status = @st,
                last_run_message = @msg,
                updated_at = NOW()
            WHERE id = 1
            """, conn);
        cmd.Parameters.AddWithValue("d", date);
        cmd.Parameters.AddWithValue("slot", slot);
        cmd.Parameters.AddWithValue("jt", jobType);
        cmd.Parameters.AddWithValue("st", status);
        cmd.Parameters.AddWithValue("msg", message);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static (string? Slot, DateTime? NextBj, string? Countdown) ComputeNextRun()
    {
        var nowBj = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, BeijingTz).DateTime;
        for (int dayOffset = 0; dayOffset <= 7; dayOffset++)
        {
            var day = nowBj.Date.AddDays(dayOffset);
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            foreach (var slot in ScheduleSlots)
            {
                var parts = slot.TimeBeijing.Split(':');
                var candidate = day.AddHours(int.Parse(parts[0])).AddMinutes(int.Parse(parts[1]));
                if (candidate > nowBj)
                {
                    var diff = candidate - nowBj;
                    string cd = diff.TotalHours >= 24
                        ? $"{(int)diff.TotalDays}天{diff.Hours}小时{diff.Minutes}分"
                        : diff.TotalHours >= 1
                            ? $"{(int)diff.TotalHours}小时{diff.Minutes}分"
                            : $"{Math.Max(1, (int)diff.TotalMinutes)}分钟";
                    return (slot.TimeBeijing, candidate, cd);
                }
            }
        }
        return (null, null, null);
    }
}
