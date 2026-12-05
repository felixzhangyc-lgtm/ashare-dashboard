using System.Diagnostics;

namespace StockScreener.Services;

/// <summary>
/// 零配置 macOS 本地桌面通知服务：后台定时同步完成后，若当日出现高优先级新信号或持仓触发止盈/宽止损线，自动弹出桌面提醒。
/// </summary>
public sealed class MacNotifier
{
    public async Task<(bool Ok, string Message)> SendAsync(string title, string subtitle, string body, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsMacOS())
            return (false, "仅 macOS 支持本地桌面通知");

        static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        string script = $"display notification \"{Esc(body)}\" with title \"{Esc(title)}\" subtitle \"{Esc(subtitle)}\" sound name \"Glass\"";

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "/usr/bin/osascript",
                    ArgumentList = { "-e", script },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
            await proc.WaitForExitAsync(timeoutCts.Token);
            if (proc.ExitCode == 0)
                return (true, "macOS 桌面通知已发送");
            string err = await proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            return (false, $"osascript 返回 {proc.ExitCode}: {err.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, $"通知发送异常：{ex.Message}");
        }
    }

    public async Task<(bool Sent, string Summary)> NotifyPostSyncAsync(
        ScreenerService screener,
        WatchlistService watchlist,
        MacroDataService macro,
        CancellationToken ct = default)
    {
        var parts = new List<string>();
        var gate = await macro.GetMacroRegimeBadgeFromDbAsync(ct);

        // 1. Check watchlist urgent alerts (stop-loss / take-profit / overheat)
        var wl = await watchlist.GetAllAsync(ct);
        var urgent = wl.Items
            .Where(x => x.Status == "HOLDING" && x.AlertLevel is "DANGER" or "TAKE_PROFIT" or "WARNING")
            .ToList();
        if (urgent.Count > 0)
        {
            string top = string.Join("、", urgent.Take(3).Select(x => $"{x.Name}({x.AlertLabel})"));
            parts.Add($"持仓预警 {urgent.Count} 项：{top}");
        }

        // 2. Check today's fresh signals (lookbackDays = 1) when macro gate is not red
        var sop = await screener.ScanSopPoolsAsync(lookbackDays: 1, ct);
        var c2c3 = sop.Pools.FirstOrDefault(p => p.Key == "C2_C3");
        var c2 = sop.Pools.FirstOrDefault(p => p.Key == "C2");
        var c3 = sop.Pools.FirstOrDefault(p => p.Key == "C3");
        int freshCount = (c2?.TotalMatched ?? 0) + (c3?.TotalMatched ?? 0);
        if (freshCount > 0 && gate.GateStatus != "RED_OVERHEAT")
        {
            var names = (c2c3?.Rows ?? [])
                .Concat(c2?.Rows ?? [])
                .Concat(c3?.Rows ?? [])
                .Select(r => r.Name)
                .Distinct()
                .Take(4)
                .ToList();
            parts.Add($"今日新信号({string.Join("、", names)})");
        }

        if (parts.Count == 0)
            return (false, "当日无新信号且无持仓预警，静默跳过桌面通知");

        string body = string.Join("；", parts);
        string subtitle = $"{gate.GateLabel} · 景气分 {gate.Score?.ToString("F1") ?? "-"}";
        var (ok, msg) = await SendAsync("🐻 小笨熊选股系统", subtitle, body, ct);
        return (ok, ok ? $"已推送桌面通知：{body}" : msg);
    }
}
