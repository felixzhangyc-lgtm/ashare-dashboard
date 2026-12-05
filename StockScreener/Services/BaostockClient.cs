using System.Globalization;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using StockScreener.Models;

namespace StockScreener.Services;

/// <summary>
/// 纯 C# 原生 Baostock (证券宝 public-api.baostock.com:10030) TCP 量化行情客户端。
/// 面向全市场量化回填设计，支持沪市主板/科创板/深市主板/创业板 5 年不复权原始 OHLCV + 官方前收 + 成交额 + 换手率，
/// 单股单次 ZLib 压缩传输，无 HTTP 456/501/503 反爬限流。
/// </summary>
public sealed class BaostockClient : IDisposable
{
    private const string Host = "public-api.baostock.com";
    private const int Port = 10030;
    private const string ClientVersion = "00.9.40";
    private static readonly byte[] EndMarker = Encoding.ASCII.GetBytes("<![CDATA[]]>\n");
    private static readonly uint[] CrcTable = BuildCrc32Table();

    private readonly int _poolSize;
    private readonly SessionSlot[] _slots;
    private int _rrIndex;

    public BaostockClient(int poolSize = 4)
    {
        _poolSize = Math.Max(1, poolSize);
        _slots = Enumerable.Range(0, _poolSize).Select(_ => new SessionSlot()).ToArray();
    }

    public async Task<List<DailyBar>> FetchDailyBarsRawAsync(
        string secucode, string symbol, string exchange,
        DateOnly startDate, DateOnly maxDate, CancellationToken ct = default)
    {
        if (exchange is not ("SH" or "SZ"))
            return [];

        string bsCode = (exchange == "SH" ? "sh." : "sz.") + symbol;
        var slot = _slots[Math.Abs(Interlocked.Increment(ref _rrIndex)) % _poolSize];

        await slot.Lock.WaitAsync(ct);
        try
        {
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    await slot.EnsureConnectedAndLoggedInAsync(ct);
                    return await QueryBarsOnSlotAsync(slot, secucode, bsCode, startDate, maxDate, ct);
                }
                catch (Exception ex) when (attempt == 1 && ex is not OperationCanceledException)
                {
                    slot.Reset();
                }
            }
            return [];
        }
        finally
        {
            slot.Lock.Release();
        }
    }

    private static async Task<List<DailyBar>> QueryBarsOnSlotAsync(
        SessionSlot slot, string secucode, string bsCode,
        DateOnly startDate, DateOnly maxDate, CancellationToken ct)
    {
        var bars = new List<DailyBar>(1300);
        const int perPage = 2000;
        const string fields = "date,open,high,low,close,preclose,volume,amount,turn";

        for (int page = 1; page <= 5; page++)
        {
            string body = string.Join('\x01',
                "query_history_k_data_plus", "anonymous",
                page.ToString(), perPage.ToString(), bsCode, fields,
                startDate.ToString("yyyy-MM-dd"), maxDate.ToString("yyyy-MM-dd"),
                "d", "3"); // adjustflag=3 => 不复权原始价

            var (_, respBody) = await slot.SendReceiveAsync("95", body, ct);
            string[] parts = respBody.Split('\x01');
            if (parts.Length < 7 || parts[0] != "0")
            {
                string errCode = parts.Length > 0 ? parts[0] : "unknown";
                string errMsg = parts.Length > 1 ? parts[1] : "empty";
                // Session expired -> throw to trigger reconnect
                if (errCode.StartsWith("10001") || errCode.StartsWith("10002"))
                    throw new IOException($"Baostock 会话失效 ({errCode}: {errMsg})");
                return bars;
            }

            string jsonPayload = parts[6];
            if (string.IsNullOrWhiteSpace(jsonPayload))
                break;

            int pageCount = 0;
            using var doc = JsonDocument.Parse(jsonPayload);
            if (doc.RootElement.TryGetProperty("record", out var rec) && rec.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in rec.EnumerateArray())
                {
                    if (row.GetArrayLength() < 9) continue;
                    pageCount++;
                    if (!DateOnly.TryParse(row[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                        continue;
                    if (dt < startDate || dt > maxDate) continue;

                    decimal open = ParseDec(row[1].GetString());
                    decimal high = ParseDec(row[2].GetString());
                    decimal low = ParseDec(row[3].GetString());
                    decimal close = ParseDec(row[4].GetString());
                    decimal? preClose = TryParseDec(row[5].GetString());
                    long volShares = (long)Math.Round(ParseDec(row[6].GetString()));
                    decimal amount = ParseDec(row[7].GetString());
                    decimal? turn = TryParseDec(row[8].GetString());

                    if (close <= 0 || open <= 0) continue;
                    bars.Add(new DailyBar(
                        secucode, dt, open, high, low, close,
                        preClose is > 0 ? preClose : null,
                        volShares, amount, turn, 1.0));
                }
            }

            if (pageCount < perPage)
                break;
        }

        return bars;
    }

    private sealed class SessionSlot : IDisposable
    {
        public SemaphoreSlim Lock { get; } = new(1, 1);
        private TcpClient? _tcp;
        private NetworkStream? _stream;
        private bool _loggedIn;

        public async Task EnsureConnectedAndLoggedInAsync(CancellationToken ct)
        {
            if (_tcp is { Connected: true } && _stream is not null && _loggedIn)
                return;

            Reset();
            _tcp = new TcpClient { NoDelay = true };
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));
            await _tcp.ConnectAsync(Host, Port, connectCts.Token);
            _stream = _tcp.GetStream();

            var (_, resp) = await SendReceiveAsync("00", "login\x01anonymous\x01123456\x010", ct);
            string[] arr = resp.Split('\x01');
            if (arr.Length < 2 || arr[0] != "0")
                throw new IOException($"Baostock 登录失败：{resp}");
            _loggedIn = true;
        }

        public async Task<(string MsgType, string Body)> SendReceiveAsync(string msgType, string body, CancellationToken ct)
        {
            if (_stream is null) throw new IOException("Baostock socket not connected");

            int bodyByteLen = Encoding.UTF8.GetByteCount(body);
            string headBody = $"{ClientVersion}\x01{msgType}\x01{bodyByteLen:D10}{body}";
            byte[] hbBytes = Encoding.UTF8.GetBytes(headBody);
            uint crc = ComputeCrc32(hbBytes);
            byte[] fullPacket = Encoding.UTF8.GetBytes($"{headBody}\x01{crc}\n");

            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(TimeSpan.FromSeconds(25));

            await _stream.WriteAsync(fullPacket, ioCts.Token);
            await _stream.FlushAsync(ioCts.Token);

            using var ms = new MemoryStream(32768);
            byte[] chunk = new byte[16384];
            while (true)
            {
                int read = await _stream.ReadAsync(chunk, ioCts.Token);
                if (read == 0)
                    throw new IOException("Baostock 连接被远端关闭");
                ms.Write(chunk, 0, read);
                if (EndsWithMarker(ms))
                    break;
            }

            byte[] raw = ms.ToArray();
            if (raw.Length < 21)
                throw new IOException("Baostock 响应头长度异常");

            string headStr = Encoding.ASCII.GetString(raw, 0, 21);
            string[] headParts = headStr.Split('\x01');
            string respType = headParts.Length > 1 ? headParts[1] : "";

            if (respType is "96" or "99")
            {
                int compLen = int.Parse(headParts[2], CultureInfo.InvariantCulture);
                using var compMs = new MemoryStream(raw, 21, compLen);
                using var zlib = new ZLibStream(compMs, CompressionMode.Decompress);
                using var reader = new StreamReader(zlib, Encoding.UTF8);
                return (respType, await reader.ReadToEndAsync(ct));
            }

            return (respType, Encoding.UTF8.GetString(raw, 21, raw.Length - 21));
        }

        private static bool EndsWithMarker(MemoryStream ms)
        {
            if (ms.Length < EndMarker.Length) return false;
            var buf = ms.GetBuffer();
            long start = ms.Length - EndMarker.Length;
            for (int i = 0; i < EndMarker.Length; i++)
                if (buf[start + i] != EndMarker[i]) return false;
            return true;
        }

        public void Reset()
        {
            _loggedIn = false;
            try { _stream?.Dispose(); } catch { }
            try { _tcp?.Dispose(); } catch { }
            _stream = null;
            _tcp = null;
        }

        public void Dispose()
        {
            Reset();
            Lock.Dispose();
        }
    }

    private static decimal ParseDec(string? s) => TryParseDec(s) ?? 0m;

    private static decimal? TryParseDec(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return decimal.TryParse(s.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[i] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    public void Dispose()
    {
        foreach (var s in _slots) s.Dispose();
    }
}
