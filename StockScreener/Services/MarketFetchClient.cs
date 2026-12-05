using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using StockScreener.Models;

namespace StockScreener.Services;

public sealed class MarketFetchClient : IDisposable
{
    private const string DataCenterUrl = "https://datacenter-web.eastmoney.com/api/data/v1/get";
    private const string EmAllStocksFs = "m:0+t:6,m:0+t:80,m:1+t:2,m:1+t:23,m:0+t:81+s:2048";

    private readonly HttpClient _http;
    private readonly HttpClient _emPushHttp;
    private readonly BaostockClient _baostock = new(poolSize: 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _providerCooldown = new();
    private readonly ConcurrentDictionary<string, int> _providerConsecErrors = new();

    public MarketFetchClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, // 国内行情接口直连，避免被本机代理池限流触发 503
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            MaxConnectionsPerServer = 12
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };

        // Dedicated HTTP/1.1 non-keepalive handler for Eastmoney push2/push2his which resets idle pooled sockets.
        var emHandler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            MaxConnectionsPerServer = 4
        };
        _emPushHttp = new HttpClient(emHandler) { Timeout = TimeSpan.FromSeconds(25) };
    }

    public static DateOnly GetMaxClosedTradeDate()
    {
        var nowShanghai = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "Asia/Shanghai").DateTime;
        var today = DateOnly.FromDateTime(nowShanghai);
        return nowShanghai.TimeOfDay < new TimeSpan(15, 5, 0) ? today.AddDays(-1) : today;
    }

    /// <summary>
    /// 探测 A 股真实最新已收盘交易日（严格遵循 15:05 收盘线，自动跳过周末与法定节假日）。
    /// 优先用轻量级腾讯上证指数快照探测真实交易日；离线/超时则自动回退到最近工作日。
    /// </summary>
    public async Task<DateOnly> GetLatestClosedTradeDateAsync(CancellationToken ct = default)
    {
        var cutoff = GetMaxClosedTradeDate();
        var fallback = cutoff;
        while (fallback.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            fallback = fallback.AddDays(-1);

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(4));
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://qt.gtimg.cn/q=sh000001");
            req.Headers.TryAddWithoutValidation("Referer", "https://gu.qq.com/");
            using var resp = await _http.SendAsync(req, probeCts.Token);
            if (resp.IsSuccessStatusCode)
            {
                var bytes = await resp.Content.ReadAsByteArrayAsync(probeCts.Token);
                string text = Encoding.ASCII.GetString(bytes);
                int q1 = text.IndexOf('"');
                int q2 = text.LastIndexOf('"');
                if (q1 >= 0 && q2 > q1)
                {
                    var parts = text[(q1 + 1)..q2].Split('~');
                    if (parts.Length > 30 && parts[30].Length >= 8 &&
                        DateOnly.TryParseExact(parts[30][..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exchangeDate))
                    {
                        if (exchangeDate <= cutoff)
                            return exchangeDate;
                    }
                }
            }
        }
        catch
        {
            // Offline or timeout: use weekday-adjusted cutoff
        }

        return fallback;
    }

    public static (string Exchange, string Board, string Secucode)? ClassifyAShare(string symbol, int? emMarket = null)
    {
        symbol = symbol.Trim();
        if (symbol.Length != 6 || !symbol.All(char.IsDigit))
            return null;

        if (symbol.StartsWith("688") || symbol.StartsWith("689"))
            return ("SH", "STAR", $"{symbol}.SH");
        if (symbol.StartsWith("60"))
            return ("SH", "SH_MAIN", $"{symbol}.SH");
        if (symbol.StartsWith("30"))
            return ("SZ", "CHINEXT", $"{symbol}.SZ");
        if (symbol.StartsWith("00"))
            return ("SZ", "SZ_MAIN", $"{symbol}.SZ");
        if (symbol.StartsWith("920") || symbol.StartsWith("83") || symbol.StartsWith("87") || symbol.StartsWith("88") || symbol.StartsWith("43"))
            return ("BJ", "BSE", $"{symbol}.BJ");

        if (emMarket == 1 && symbol.StartsWith('6'))
            return ("SH", "SH_MAIN", $"{symbol}.SH");
        return null;
    }

    public static string ToTencentSymbol(string symbol, string exchange) => exchange switch
    {
        "SH" => "sh" + symbol,
        "SZ" => "sz" + symbol,
        "BJ" => "bj" + symbol,
        _ => "sz" + symbol
    };

    public async Task<List<StockInfo>> FetchAllStocksAsync(
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        try
        {
            return await FetchStocksViaEastmoneyClistAsync(onProgress, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            onProgress?.Invoke(0, 0, $"东财快照列表接口波动({ex.Message})，自动切换至东财数据中心主表...");
            return await FetchStocksViaDataCenterAsync(onProgress, ct);
        }
    }

    private async Task<List<StockInfo>> FetchStocksViaEastmoneyClistAsync(
        Action<int, int, string>? onProgress, CancellationToken ct)
    {
        var result = new Dictionary<string, StockInfo>(StringComparer.OrdinalIgnoreCase);
        const int pageSize = 100;
        int totalPages = 1;

        for (int page = 1; page <= totalPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var payload = await GetJsonAsync(_emPushHttp, "https://push2.eastmoney.com/api/qt/clist/get",
                "https://quote.eastmoney.com/", ct,
                ("pn", page.ToString()), ("pz", pageSize.ToString()), ("po", "1"), ("np", "1"),
                ("fltt", "2"), ("invt", "2"), ("fid", "f12"), ("fs", EmAllStocksFs),
                ("fields", "f12,f13,f14,f2,f9,f20,f21,f23,f26,f100"));

            if (!payload.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                break;

            if (page == 1 && data.TryGetProperty("total", out var totalProp))
            {
                int total = totalProp.GetInt32();
                totalPages = Math.Max(1, (total + pageSize - 1) / pageSize);
            }

            if (data.TryGetProperty("diff", out var diff) && diff.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in diff.EnumerateArray())
                {
                    string? sym = GetStr(item, "f12");
                    string? name = GetStr(item, "f14");
                    int? mkt = GetInt(item, "f13");
                    if (string.IsNullOrWhiteSpace(sym) || string.IsNullOrWhiteSpace(name))
                        continue;

                    var classified = ClassifyAShare(sym, mkt);
                    if (classified is null)
                        continue;

                    // Skip delisted / no-price ghosts that have neither close nor total cap and name contains 退
                    decimal? close = GetDec(item, "f2");
                    decimal? totalCap = GetDec(item, "f20");
                    if (close is null && totalCap is null && name.Contains('退'))
                        continue;

                    var (exchange, board, secucode) = classified.Value;
                    bool isSt = name.Contains("ST", StringComparison.OrdinalIgnoreCase);
                    DateOnly? listDate = ParseCompactDate(GetStr(item, "f26"));
                    string? industry = GetStr(item, "f100");
                    if (industry == "-") industry = null;

                    result[secucode] = new StockInfo(
                        secucode, sym, exchange, board, name.Trim(), industry, listDate,
                        isSt, true, close, totalCap, GetDec(item, "f21"), GetDec(item, "f9"), GetDec(item, "f23"));
                }
            }

            onProgress?.Invoke(page, totalPages, $"正在拉取全市场 A 股清单：第 {page}/{totalPages} 页（已收集 {result.Count} 只）");
            if (page < totalPages)
                await Task.Delay(220, ct);
        }

        if (result.Count < 4500)
            throw new InvalidDataException($"东财列表仅返回 {result.Count} 只 A 股，数量异常。");

        return result.Values.ToList();
    }

    private async Task<List<StockInfo>> FetchStocksViaDataCenterAsync(
        Action<int, int, string>? onProgress, CancellationToken ct)
    {
        // Reliable fallback: RPT_F10_BASIC_ORGINFO (datacenter-web)
        var result = new Dictionary<string, StockInfo>(StringComparer.OrdinalIgnoreCase);
        var rows = await FetchDataCenterPagesAsync(
            "RPT_F10_BASIC_ORGINFO",
            "SECUCODE,SECURITY_CODE,SECURITY_NAME_ABBR,SECURITY_TYPE,EM2016,INDUSTRYCSRC1",
            "SECUCODE", "1", null, 500,
            (p, tp) => onProgress?.Invoke(p, tp, $"正在从数据中心拉取股票清单：第 {p}/{tp} 页"),
            ct);

        foreach (var row in rows)
        {
            string? secucodeRaw = GetStr(row, "SECUCODE");
            string? sym = GetStr(row, "SECURITY_CODE");
            string? name = GetStr(row, "SECURITY_NAME_ABBR");
            string? secType = GetStr(row, "SECURITY_TYPE");
            if (string.IsNullOrWhiteSpace(sym) || string.IsNullOrWhiteSpace(name))
                continue;
            if (secType is not null && !secType.Contains("A股") && secucodeRaw?.EndsWith(".BJ") != true)
                continue;

            var classified = ClassifyAShare(sym);
            if (classified is null) continue;
            var (exchange, board, secucode) = classified.Value;
            string? industry = GetStr(row, "EM2016") ?? GetStr(row, "INDUSTRYCSRC1");
            if (industry is not null && industry.Contains('-'))
                industry = industry.Split('-')[0];

            result[secucode] = new StockInfo(
                secucode, sym, exchange, board, name.Trim(), industry, null,
                name.Contains("ST", StringComparison.OrdinalIgnoreCase), true, null, null, null, null, null);
        }

        return result.Values.ToList();
    }

    private bool IsInCooldown(string provider) =>
        _providerCooldown.TryGetValue(provider, out var until) && DateTimeOffset.UtcNow < until;

    private void RecordProviderSuccess(string provider) => _providerConsecErrors[provider] = 0;

    private void RecordProviderFailure(string provider, Exception ex, int cooldownSeconds = 180)
    {
        if (ex is HttpRequestException hre && hre.StatusCode is HttpStatusCode.Forbidden
            or HttpStatusCode.TooManyRequests or HttpStatusCode.NotImplemented or (HttpStatusCode)456)
        {
            _providerCooldown[provider] = DateTimeOffset.UtcNow.AddSeconds(cooldownSeconds);
            return;
        }
        // Sohu returns single-stock 500 on some SH/SZ Main stocks without IP banning; don't globally trip on 500
        if (provider == "sohu" && ex is HttpRequestException { StatusCode: HttpStatusCode.InternalServerError })
            return;

        int n = _providerConsecErrors.AddOrUpdate(provider, 1, (_, old) => old + 1);
        if (n >= 5)
        {
            _providerCooldown[provider] = DateTimeOffset.UtcNow.AddSeconds(cooldownSeconds);
            _providerConsecErrors[provider] = 0;
        }
    }

    public async Task<List<DailyBar>> FetchStockHistoryRawAsync(
        string secucode, string symbol, string exchange, string board,
        DateOnly startDate, DateOnly maxDate, CancellationToken ct = default)
    {
        // Primary: Sina (100% coverage across ALL 5 boards incl. STAR & BSE, unadjusted raw OHLCV + exact shares)
        // Backups: Sohu (unadjusted + amount + turn), Tencent, Baidu, Eastmoney
        string[] order = exchange == "BJ"
            ? ["sina", "sohu", "baidu", "eastmoney"]
            : ["sina", "sohu", "tencent", "baidu", "eastmoney"];

        Exception? lastErr = null;
        for (int pass = 0; pass < 2; pass++)
        {
            bool triedAny = false;
            foreach (string provider in order)
            {
                if (pass == 0 && IsInCooldown(provider))
                    continue;
                triedAny = true;
                try
                {
                    var bars = provider switch
                    {
                        "sina" => await FetchSinaKlineRawAsync(secucode, symbol, exchange, startDate, maxDate, ct),
                        "sohu" => await FetchSohuKlineRawAsync(secucode, symbol, startDate, maxDate, ct),
                        "tencent" => await FetchTencentKlineRawAsync(secucode, symbol, exchange, board, startDate, maxDate, ct),
                        "eastmoney" => await FetchEastmoneyKlineRawAsync(secucode, symbol, exchange, startDate, maxDate, ct),
                        "baidu" => await FetchBaiduKlineFallbackAsync(secucode, symbol, startDate, maxDate, ct),
                        "baostock" => await _baostock.FetchDailyBarsRawAsync(secucode, symbol, exchange, startDate, maxDate, ct),
                        _ => []
                    };
                    RecordProviderSuccess(provider);
                    if (bars.Count > 0 || provider == order[^1])
                        return bars;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastErr = ex;
                    RecordProviderFailure(provider, ex, provider == "sina" ? 120 : 180);
                }
            }

            if (!triedAny)
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            else if (pass == 0)
                break;
        }

        throw lastErr ?? new InvalidDataException($"所有数据源均未能拉取 {secucode} 日线");
    }

    private async Task<List<DailyBar>> FetchSinaKlineRawAsync(
        string secucode, string symbol, string exchange,
        DateOnly startDate, DateOnly maxDate, CancellationToken ct)
    {
        string sym = ToTencentSymbol(symbol, exchange);
        string url = $"https://money.finance.sina.com.cn/quotes_service/api/json_v2.php/CN_MarketData.getKLineData?symbol={sym}&scale=240&ma=no&datalen=1350";
        string text = await GetUtf8TextAsync(_http, url, "https://finance.sina.com.cn/", ct, maxAttempts: 2);
        string trimmed = text.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "null")
            return [];

        using var doc = JsonDocument.Parse(trimmed);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var bars = new List<DailyBar>(doc.RootElement.GetArrayLength());
        decimal? prevClose = null;
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            string? dayStr = GetStr(row, "day");
            if (dayStr is null || !DateOnly.TryParse(dayStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;
            if (date < startDate || date > maxDate) continue;

            decimal open = GetDec(row, "open") ?? 0m;
            decimal high = GetDec(row, "high") ?? 0m;
            decimal low = GetDec(row, "low") ?? 0m;
            decimal close = GetDec(row, "close") ?? 0m;
            long volShares = GetLong(row, "volume") ?? 0L;
            if (close <= 0 || open <= 0) continue;

            decimal estAmount = Math.Round(close * volShares, 2);
            bars.Add(new DailyBar(secucode, date, open, high, low, close, prevClose, volShares, estAmount, null, 1.0));
            prevClose = close;
        }
        return bars;
    }

    private async Task<List<DailyBar>> FetchSohuKlineRawAsync(
        string secucode, string symbol, DateOnly startDate, DateOnly maxDate, CancellationToken ct)
    {
        string url = $"https://q.stock.sohu.com/hisHq?code=cn_{symbol}&start={startDate:yyyyMMdd}&end={maxDate:yyyyMMdd}&stat=1&order=A&period=d";
        string text = await GetLatin1TextAsync(_http, url, "https://q.stock.sohu.com/", ct, maxAttempts: 2);
        string trimmed = text.Trim();
        if (!trimmed.StartsWith('['))
            return [];

        using var doc = JsonDocument.Parse(trimmed);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return [];

        var first = doc.RootElement[0];
        if (!first.TryGetProperty("status", out var st) || st.GetInt32() != 0
            || !first.TryGetProperty("hq", out var hq) || hq.ValueKind != JsonValueKind.Array)
            return [];

        var bars = new List<DailyBar>(hq.GetArrayLength());
        foreach (var row in hq.EnumerateArray())
        {
            if (row.GetArrayLength() < 10) continue;
            if (!DateOnly.TryParse(row[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;
            if (date < startDate || date > maxDate) continue;

            decimal open = ParseDecStr(row[1].GetString());
            decimal close = ParseDecStr(row[2].GetString());
            decimal change = ParseDecStr(row[3].GetString());
            decimal low = ParseDecStr(row[5].GetString());
            decimal high = ParseDecStr(row[6].GetString());
            long lots = (long)Math.Round(ParseDecStr(row[7].GetString()));
            decimal amtWan = ParseDecStr(row[8].GetString());
            string? turnStr = row[9].GetString()?.TrimEnd('%');
            decimal? turnover = TryParseDecStr(turnStr);
            if (close <= 0 || open <= 0) continue;

            decimal amountYuan = Math.Round(amtWan * 10_000m, 2);
            long volShares = lots * 100L;
            if (amountYuan > 0 && lots > 0)
            {
                decimal ratio = amountYuan / (close * lots);
                if (ratio is > 0.5m and < 2.0m) volShares = lots;
            }
            decimal? preClose = close - change > 0 ? close - change : null;
            bars.Add(new DailyBar(secucode, date, open, high, low, close, preClose, volShares, amountYuan, turnover, 1.0));
        }
        return bars;
    }

    private async Task<List<DailyBar>> FetchTencentKlineRawAsync(
        string secucode, string symbol, string exchange, string board,
        DateOnly startDate, DateOnly maxDate, CancellationToken ct)
    {
        string txSym = ToTencentSymbol(symbol, exchange);
        var payload = await GetJsonAsync(_http, "https://web.ifzq.gtimg.cn/appstock/app/fqkline/get", null, ct,
            ("param", $"{txSym},day,{startDate:yyyy-MM-dd},{maxDate:yyyy-MM-dd},1600,"));

        if (!payload.TryGetProperty("code", out var codeProp) || codeProp.GetInt32() != 0)
            throw new InvalidDataException($"腾讯日线接口异常({txSym})");

        if (!payload.TryGetProperty("data", out var data) || !data.TryGetProperty(txSym, out var item)
            || item.ValueKind != JsonValueKind.Object)
            return [];

        if (!item.TryGetProperty("day", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var bars = new List<DailyBar>(arr.GetArrayLength());
        decimal? prevClose = null;
        foreach (var row in arr.EnumerateArray())
        {
            if (row.GetArrayLength() < 6) continue;
            if (!DateOnly.TryParse(row[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;
            if (date < startDate || date > maxDate) continue;

            decimal open = ParseDec(row[1]);
            decimal close = ParseDec(row[2]);
            decimal high = ParseDec(row[3]);
            decimal low = ParseDec(row[4]);
            decimal rawVol = ParseDec(row[5]);
            if (close <= 0 || open <= 0) continue;

            // Tencent fqkline day: STAR (688) returns shares; Main/ChiNext return lots (100 shares).
            long volShares = board == "STAR" ? (long)Math.Round(rawVol) : (long)Math.Round(rawVol * 100m);
            decimal estAmount = Math.Round(close * volShares, 2);

            bars.Add(new DailyBar(secucode, date, open, high, low, close, prevClose, volShares, estAmount, null, 1.0));
            prevClose = close;
        }
        return bars;
    }

    private async Task<List<DailyBar>> FetchEastmoneyKlineRawAsync(
        string secucode, string symbol, string exchange,
        DateOnly startDate, DateOnly maxDate, CancellationToken ct)
    {
        string emSecId = (exchange == "SH" ? "1." : "0.") + symbol;
        var payload = await GetJsonAsync(_emPushHttp, "https://push2his.eastmoney.com/api/qt/stock/kline/get",
            "https://quote.eastmoney.com/", ct,
            ("secid", emSecId), ("fields1", "f1,f2,f3,f4,f5,f6"),
            ("fields2", "f51,f52,f53,f54,f55,f56,f57,f58,f59,f60,f61"),
            ("klt", "101"), ("fqt", "0"),
            ("beg", startDate.ToString("yyyyMMdd")), ("end", maxDate.ToString("yyyyMMdd")));

        if (!payload.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("klines", out var klines) || klines.ValueKind != JsonValueKind.Array)
            return [];

        var bars = new List<DailyBar>(klines.GetArrayLength());
        foreach (var row in klines.EnumerateArray())
        {
            string[] parts = (row.GetString() ?? "").Split(',');
            if (parts.Length < 11) continue;
            if (!DateOnly.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;
            if (date < startDate || date > maxDate) continue;

            decimal open = ParseDecStr(parts[1]);
            decimal close = ParseDecStr(parts[2]);
            decimal high = ParseDecStr(parts[3]);
            decimal low = ParseDecStr(parts[4]);
            long lots = (long)Math.Round(ParseDecStr(parts[5]));
            decimal amount = ParseDecStr(parts[6]);
            decimal change = ParseDecStr(parts[9]);
            decimal? turnover = TryParseDecStr(parts[10]);
            if (close <= 0 || open <= 0) continue;

            decimal? preClose = close - change > 0 ? close - change : null;
            // Eastmoney f56 is always lots (手) across SH/SZ/BJ; sanity check against amount/close
            long volShares = lots * 100L;
            if (amount > 0 && lots > 0)
            {
                decimal ratio = amount / (close * lots);
                if (ratio is > 0.5m and < 2.0m) volShares = lots; // already in shares
            }

            bars.Add(new DailyBar(secucode, date, open, high, low, close, preClose, volShares, amount, turnover, 1.0));
        }
        return bars;
    }

    private async Task<List<DailyBar>> FetchBaiduKlineFallbackAsync(
        string secucode, string symbol, DateOnly startDate, DateOnly maxDate, CancellationToken ct)
    {
        var payload = await GetJsonAsync(_http, "https://finance.pae.baidu.com/vapi/v1/getquotation",
            "https://gushitong.baidu.com/", ct,
            ("srcid", "5353"), ("all", "1"), ("pointType", "string"),
            ("group", "quotation_kline_ab"), ("query", symbol), ("code", symbol),
            ("market_type", "ab"), ("newFormat", "1"), ("is_kc", "0"), ("ktype", "day"), ("count", "1600"));

        var market = payload.GetProperty("Result").GetProperty("newMarketData");
        var keys = market.GetProperty("keys").EnumerateArray().Select(k => k.GetString()!).ToArray();
        int timeIdx = Array.IndexOf(keys, "time");
        int openIdx = Array.IndexOf(keys, "open");
        int closeIdx = Array.IndexOf(keys, "close");
        int highIdx = Array.IndexOf(keys, "high");
        int lowIdx = Array.IndexOf(keys, "low");
        int volIdx = Array.IndexOf(keys, "volume");
        int amtIdx = Array.IndexOf(keys, "amount");
        int turnIdx = Array.IndexOf(keys, "turnoverratio");
        int preIdx = Array.IndexOf(keys, "preClose");

        string raw = market.GetProperty("marketData").GetString() ?? "";
        var bars = new List<DailyBar>();
        foreach (string line in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] p = line.Split(',');
            if (p.Length <= Math.Max(amtIdx, Math.Max(closeIdx, lowIdx))) continue;
            if (!DateOnly.TryParse(p[timeIdx], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;
            if (date < startDate || date > maxDate) continue;

            decimal open = ParseDecStr(p[openIdx]);
            decimal close = ParseDecStr(p[closeIdx]);
            decimal high = ParseDecStr(p[highIdx]);
            decimal low = ParseDecStr(p[lowIdx]);
            if (close <= 0 || open <= 0) continue;

            long volShares = (long)Math.Round(ParseDecStr(p[volIdx]));
            decimal amount = ParseDecStr(p[amtIdx]);
            decimal? turn = turnIdx >= 0 && turnIdx < p.Length ? TryParseDecStr(p[turnIdx]) : null;
            decimal? preClose = preIdx >= 0 && preIdx < p.Length ? TryParseDecStr(p[preIdx]) : null;
            bars.Add(new DailyBar(secucode, date, open, high, low, close, preClose, volShares, amount, turn, 1.0));
        }
        return bars;
    }

    public async Task<(List<DailyBar> Bars, List<(string Secucode, decimal Close, decimal? TotalCap, decimal? FloatCap, decimal? PeTtm, decimal? Pb)> Quotes)>
        FetchTencentBatchQuotesAsync(
            IReadOnlyList<(string Secucode, string Symbol, string Exchange, string Board)> stocks,
            DateOnly maxClosedDate,
            Action<int, int>? onProgress = null,
            CancellationToken ct = default)
    {
        var bars = new List<DailyBar>(stocks.Count);
        var quotes = new List<(string, decimal, decimal?, decimal?, decimal?, decimal?)>(stocks.Count);
        var lookup = stocks.ToDictionary(s => ToTencentSymbol(s.Symbol, s.Exchange), s => s, StringComparer.OrdinalIgnoreCase);

        const int chunkSize = 80;
        int totalChunks = (stocks.Count + chunkSize - 1) / chunkSize;

        for (int i = 0; i < totalChunks; i++)
        {
            ct.ThrowIfCancellationRequested();
            var slice = stocks.Skip(i * chunkSize).Take(chunkSize).ToList();
            string query = string.Join(',', slice.Select(s => ToTencentSymbol(s.Symbol, s.Exchange)));
            string text = await GetLatin1TextAsync(_http, $"https://qt.gtimg.cn/q={query}", null, ct);

            foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = line.IndexOf('=');
                if (eq < 3) continue;
                string key = line[..eq].Trim();
                int underscore = key.LastIndexOf('_');
                if (underscore < 0) continue;
                string txSym = key[(underscore + 1)..];
                if (!lookup.TryGetValue(txSym, out var info)) continue;

                int q1 = line.IndexOf('"');
                int q2 = line.LastIndexOf('"');
                if (q1 < 0 || q2 <= q1) continue;
                string[] p = line[(q1 + 1)..q2].Split('~');
                if (p.Length <= 46 || p[30].Length < 8) continue;

                if (!DateOnly.TryParseExact(p[30].AsSpan(0, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    continue;

                decimal close = ParseDecStr(p[3]);
                decimal prevClose = ParseDecStr(p[4]);
                decimal open = ParseDecStr(p[5]);
                decimal rawVol = ParseDecStr(p[6]);
                decimal high = ParseDecStr(p[33]);
                decimal low = ParseDecStr(p[34]);
                decimal amtWan = ParseDecStr(p[37]);
                decimal? turn = TryParseDecStr(p[38]);
                decimal? pe = TryParseDecStr(p[39]);
                decimal? floatCapYi = TryParseDecStr(p[44]);
                decimal? totalCapYi = TryParseDecStr(p[45]);
                decimal? pb = TryParseDecStr(p[46]);

                decimal? totalCapYuan = totalCapYi is > 0 ? totalCapYi.Value * 100_000_000m : null;
                decimal? floatCapYuan = floatCapYi is > 0 ? floatCapYi.Value * 100_000_000m : null;

                if (close > 0)
                    quotes.Add((info.Secucode, close, totalCapYuan, floatCapYuan, pe, pb));

                // Only record bar if date <= maxClosedDate and stock actually traded (open > 0, volume > 0)
                if (date <= maxClosedDate && close > 0 && open > 0 && rawVol > 0)
                {
                    decimal amountYuan = amtWan * 10_000m;
                    long volShares = (long)Math.Round(rawVol * 100m);
                    if (amountYuan > 0 && rawVol > 0)
                    {
                        decimal unitCheck = amountYuan / (close * rawVol);
                        if (unitCheck is > 0.5m and < 2.0m)
                            volShares = (long)Math.Round(rawVol); // Already in shares (e.g., STAR)
                    }
                    else if (info.Board == "STAR")
                    {
                        volShares = (long)Math.Round(rawVol);
                    }

                    if (high <= 0) high = Math.Max(open, close);
                    if (low <= 0) low = Math.Min(open, close);
                    bars.Add(new DailyBar(
                        info.Secucode, date, open, high, low, close,
                        prevClose > 0 ? prevClose : null,
                        volShares, amountYuan, turn, 1.0));
                }
            }

            onProgress?.Invoke(i + 1, totalChunks);
            if (i + 1 < totalChunks)
                await Task.Delay(50, ct);
        }

        return (bars, quotes);
    }

    public async Task<List<DividendRecord>> FetchDividendsAsync(
        DateOnly minReportDate,
        DateOnly? minNoticeDate,
        HashSet<string> validSecucodes,
        Action<int, int>? onProgress = null,
        CancellationToken ct = default)
    {
        string filter = minNoticeDate.HasValue
            ? $"(NOTICE_DATE>='{minNoticeDate.Value:yyyy-MM-dd}')"
            : $"(REPORT_DATE>='{minReportDate:yyyy-MM-dd}')";

        const string cols = "SECUCODE,SECURITY_CODE,REPORT_DATE,NOTICE_DATE,PLAN_NOTICE_DATE,EQUITY_RECORD_DATE,EX_DIVIDEND_DATE,ASSIGN_PROGRESS,PRETAX_BONUS_RMB,BONUS_RATIO,IT_RATIO,TOTAL_SHARES,IMPL_PLAN_PROFILE";
        var rows = await FetchDataCenterPagesAsync(
            "RPT_SHAREBONUS_DET", cols, "EX_DIVIDEND_DATE", "-1", filter, 500, onProgress, ct);

        var result = new List<DividendRecord>(rows.Count);
        foreach (var row in rows)
        {
            string? secucode = NormalizeSecucode(GetStr(row, "SECUCODE"), GetStr(row, "SECURITY_CODE"));
            if (secucode is null || !validSecucodes.Contains(secucode))
                continue;

            var reportDate = ParseIsoDate(GetStr(row, "REPORT_DATE"));
            if (reportDate is null) continue;

            decimal cashPer10 = GetDec(row, "PRETAX_BONUS_RMB") ?? 0m;
            decimal bonusPer10 = GetDec(row, "BONUS_RATIO") ?? 0m;
            decimal transferPer10 = GetDec(row, "IT_RATIO") ?? 0m;
            long? baseShares = GetLong(row, "TOTAL_SHARES");
            decimal? totalCash = baseShares is > 0 && cashPer10 > 0
                ? Math.Round(baseShares.Value * cashPer10 / 10m, 2)
                : null;

            string progress = GetStr(row, "ASSIGN_PROGRESS") ?? "未知";
            result.Add(new DividendRecord(
                secucode,
                reportDate.Value,
                ParseIsoDate(GetStr(row, "NOTICE_DATE")),
                ParseIsoDate(GetStr(row, "PLAN_NOTICE_DATE")),
                ParseIsoDate(GetStr(row, "EQUITY_RECORD_DATE")),
                ParseIsoDate(GetStr(row, "EX_DIVIDEND_DATE")),
                progress,
                cashPer10,
                bonusPer10,
                transferPer10,
                baseShares,
                totalCash,
                GetStr(row, "IMPL_PLAN_PROFILE")));
        }

        return result;
    }

    public async Task<List<FinancialRecord>> FetchFinancialsForReportDateAsync(
        DateOnly reportDate,
        HashSet<string> validSecucodes,
        CancellationToken ct = default)
    {
        string cpdFilter = $"(REPORTDATE='{reportDate:yyyy-MM-dd}')(SECURITY_TYPE_CODE=\"058001001\")";
        string dmskFilter = $"(REPORT_DATE='{reportDate:yyyy-MM-dd}')";
        string f10Filter = $"(REPORT_DATE='{reportDate:yyyy-MM-dd}')(SECURITY_TYPE_CODE=\"058001001\")";

        // 1. Performance summary (covers all A-shares incl. banks/brokers/insurance; fast @ pageSize=500)
        const string cpdCols = "SECUCODE,SECURITY_CODE,REPORTDATE,NOTICE_DATE,UPDATE_DATE,BASIC_EPS,DEDUCT_BASIC_EPS,TOTAL_OPERATE_INCOME,PARENT_NETPROFIT,WEIGHTAVG_ROE,YSTZ,SJLTZ,BPS,MGJYXJJE,XSMLL";
        var cpdRows = await FetchDataCenterPagesAsync("RPT_LICO_FN_CPD", cpdCols, null, null, cpdFilter, 500, null, ct, allowEmpty: true);

        // 2. Income statement (exact deduct net profit & finance expense)
        const string incCols = "SECUCODE,SECURITY_CODE,NOTICE_DATE,TOTAL_OPERATE_INCOME,PARENT_NETPROFIT,DEDUCT_PARENT_NETPROFIT,OPERATE_PROFIT,FINANCE_EXPENSE";
        var incRows = await FetchDataCenterPagesAsync("RPT_DMSK_FN_INCOME", incCols, null, null, dmskFilter, 500, null, ct, allowEmpty: true);

        // 3. Detailed General Balance Sheet (monetary funds, 5 interest-bearing debt items, goodwill, AR, inventory, retained earnings)
        const string balCols = "SECUCODE,SECURITY_CODE,TOTAL_ASSETS,TOTAL_LIABILITIES,TOTAL_EQUITY,MONETARYFUNDS,TRADE_FINASSET,SHORT_LOAN,NONCURRENT_LIAB_1YEAR,LONG_LOAN,BOND_PAYABLE,LEASE_LIAB,GOODWILL,ACCOUNTS_RECE,INVENTORY,UNASSIGN_RPOFIT,SHARE_CAPITAL";
        var balRows = await FetchDataCenterPagesAsync("RPT_F10_FINANCE_GBALANCE", balCols, null, null, f10Filter, 500, null, ct, allowEmpty: true);

        // 4. General Cash Flow (operating cash flow & CapEx -> Free Cash Flow)
        const string cfCols = "SECUCODE,SECURITY_CODE,NETCASH_OPERATE,CONSTRUCT_LONG_ASSET,NETCASH_INVEST,NETCASH_FINANCE";
        var cfRows = await FetchDataCenterPagesAsync("RPT_F10_FINANCE_GCASHFLOW", cfCols, null, null, f10Filter, 500, null, ct, allowEmpty: true);

        var cpdBySecu = IndexBySecucode(cpdRows, validSecucodes);
        var incBySecu = IndexBySecucode(incRows, validSecucodes);
        var balBySecu = IndexBySecucode(balRows, validSecucodes);
        var cfBySecu = IndexBySecucode(cfRows, validSecucodes);

        var allSecus = new HashSet<string>(cpdBySecu.Keys, StringComparer.OrdinalIgnoreCase);
        allSecus.UnionWith(incBySecu.Keys);
        allSecus.UnionWith(balBySecu.Keys);
        allSecus.UnionWith(cfBySecu.Keys);

        var records = new List<FinancialRecord>(allSecus.Count);
        foreach (string sc in allSecus)
        {
            bool hasCpd = cpdBySecu.TryGetValue(sc, out var m);
            bool hasInc = incBySecu.TryGetValue(sc, out var inc);
            bool hasBal = balBySecu.TryGetValue(sc, out var b);
            bool hasCf = cfBySecu.TryGetValue(sc, out var c);

            decimal? rev = (hasCpd ? GetDec(m, "TOTAL_OPERATE_INCOME") : null) ?? (hasInc ? GetDec(inc, "TOTAL_OPERATE_INCOME") : null);
            decimal? netProfit = (hasCpd ? GetDec(m, "PARENT_NETPROFIT") : null) ?? (hasInc ? GetDec(inc, "PARENT_NETPROFIT") : null);
            decimal? deductNp = hasInc ? GetDec(inc, "DEDUCT_PARENT_NETPROFIT") : null;
            decimal? roeW = hasCpd ? GetDec(m, "WEIGHTAVG_ROE") : null;
            decimal? totalAssets = hasBal ? GetDec(b, "TOTAL_ASSETS") : null;
            decimal? totalLiab = hasBal ? GetDec(b, "TOTAL_LIABILITIES") : null;
            decimal? totalEquity = hasBal ? GetDec(b, "TOTAL_EQUITY") : null;
            decimal? debtRatio = totalAssets is > 0 && totalLiab.HasValue ? Math.Round(totalLiab.Value / totalAssets.Value * 100m, 4) : null;

            // Derive deduct ROE cleanly when available
            decimal? roeDeduct = null;
            if (roeW.HasValue && netProfit is > 0 && deductNp.HasValue)
                roeDeduct = Math.Round(roeW.Value * (deductNp.Value / netProfit.Value), 4);
            else if (deductNp.HasValue && totalEquity is > 0)
                roeDeduct = Math.Round(deductNp.Value / totalEquity.Value * 100m, 4);

            decimal? netMargin = rev is > 0 && netProfit.HasValue ? Math.Round(netProfit.Value / rev.Value * 100m, 4) : null;
            decimal? opProfit = hasInc ? GetDec(inc, "OPERATE_PROFIT") : null;
            decimal? finExp = hasInc ? GetDec(inc, "FINANCE_EXPENSE") : null;
            decimal? intCov = opProfit.HasValue && finExp is > 0 ? Math.Round((opProfit.Value + finExp.Value) / finExp.Value, 4) : null;

            decimal? ocf = hasCf ? GetDec(c, "NETCASH_OPERATE") : null;
            decimal? capex = hasCf ? GetDec(c, "CONSTRUCT_LONG_ASSET") : null;
            decimal? fcf = ocf.HasValue && capex.HasValue ? ocf.Value - capex.Value : null;

            decimal? monetary = hasBal ? GetDec(b, "MONETARYFUNDS") : null;
            decimal? tradeFin = hasBal ? GetDec(b, "TRADE_FINASSET") : null;
            decimal? shortLoan = hasBal ? GetDec(b, "SHORT_LOAN") : null;
            decimal? noncur1y = hasBal ? GetDec(b, "NONCURRENT_LIAB_1YEAR") : null;
            decimal? longLoan = hasBal ? GetDec(b, "LONG_LOAN") : null;
            decimal? bond = hasBal ? GetDec(b, "BOND_PAYABLE") : null;
            decimal? lease = hasBal ? GetDec(b, "LEASE_LIAB") : null;

            decimal? interestDebt = null;
            decimal? netCash = null;
            decimal? cashToShort = null;
            if (hasBal)
            {
                decimal totalDebt = (shortLoan ?? 0m) + (noncur1y ?? 0m) + (longLoan ?? 0m) + (bond ?? 0m) + (lease ?? 0m);
                interestDebt = totalDebt;
                if (monetary.HasValue)
                {
                    netCash = monetary.Value - totalDebt;
                    decimal shortDebt = (shortLoan ?? 0m) + (noncur1y ?? 0m);
                    if (shortDebt > 0)
                        cashToShort = Math.Round(monetary.Value / shortDebt, 4);
                    else if (monetary.Value > 0)
                        cashToShort = 99.99m;
                }
            }

            records.Add(new FinancialRecord(
                sc,
                reportDate,
                (hasCpd ? ParseIsoDate(GetStr(m, "NOTICE_DATE")) : null) ?? (hasInc ? ParseIsoDate(GetStr(inc, "NOTICE_DATE")) : null),
                hasCpd ? ParseIsoDate(GetStr(m, "UPDATE_DATE")) : null,
                rev,
                ClampDec(hasCpd ? GetDec(m, "YSTZ") : null, -99999m, 99999m),
                netProfit,
                ClampDec(hasCpd ? GetDec(m, "SJLTZ") : null, -99999m, 99999m),
                deductNp,
                null,
                ClampDec(hasCpd ? GetDec(m, "BASIC_EPS") : null, -9999m, 9999m),
                ClampDec(hasCpd ? GetDec(m, "DEDUCT_BASIC_EPS") : null, -9999m, 9999m),
                ClampDec(hasCpd ? GetDec(m, "BPS") : null, -9999m, 9999m),
                ClampDec(roeW, -9999m, 9999m),
                ClampDec(roeDeduct, -9999m, 9999m),
                ClampDec(hasCpd ? GetDec(m, "XSMLL") : null, -9999m, 9999m),
                ClampDec(netMargin, -9999m, 9999m),
                ClampDec(intCov, -999999m, 999999m),
                ClampDec(hasCpd ? GetDec(m, "MGJYXJJE") : null, -9999m, 9999m),
                ocf,
                capex,
                fcf,
                hasCf ? GetDec(c, "NETCASH_INVEST") : null,
                hasCf ? GetDec(c, "NETCASH_FINANCE") : null,
                totalAssets,
                totalLiab,
                totalEquity,
                ClampDec(debtRatio, -999m, 9999m),
                monetary,
                tradeFin,
                shortLoan,
                noncur1y,
                longLoan,
                bond,
                lease,
                interestDebt,
                netCash,
                ClampDec(cashToShort, 0m, 9999m),
                hasBal ? GetDec(b, "GOODWILL") : null,
                hasBal ? GetDec(b, "ACCOUNTS_RECE") : null,
                hasBal ? GetDec(b, "INVENTORY") : null,
                hasBal ? GetDec(b, "UNASSIGN_RPOFIT") : null,
                hasBal ? GetLong(b, "SHARE_CAPITAL") : null));
        }

        return records;
    }

    private static Dictionary<string, JsonElement> IndexBySecucode(List<JsonElement> rows, HashSet<string> validSecucodes)
    {
        var map = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            var sc = NormalizeSecucode(GetStr(r, "SECUCODE"), GetStr(r, "SECURITY_CODE"));
            if (sc is not null && validSecucodes.Contains(sc))
                map[sc] = r;
        }
        return map;
    }

    public static List<DateOnly> BuildQuarterReportDates(DateOnly startDate, DateOnly maxDate)
    {
        var list = new List<DateOnly>();
        for (int year = startDate.Year; year <= maxDate.Year; year++)
        {
            foreach (var (m, d) in new[] { (3, 31), (6, 30), (9, 30), (12, 31) })
            {
                var dt = new DateOnly(year, m, d);
                if (dt >= startDate && dt <= maxDate)
                    list.Add(dt);
            }
        }
        list.Reverse(); // Latest first
        return list;
    }

    private async Task<List<JsonElement>> FetchDataCenterPagesAsync(
        string reportName, string columns, string? sortCol, string? sortType,
        string? filter, int pageSize, Action<int, int>? onProgress, CancellationToken ct, bool allowEmpty = false)
    {
        var rows = new List<JsonElement>();
        int pages = 1;
        for (int page = 1; page <= pages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var args = new List<(string, string)>
            {
                ("reportName", reportName), ("columns", columns), ("source", "WEB"),
                ("pageNumber", page.ToString()), ("pageSize", pageSize.ToString())
            };
            if (!string.IsNullOrEmpty(sortCol))
                args.Add(("sortColumns", sortCol));
            if (!string.IsNullOrEmpty(sortType))
                args.Add(("sortTypes", sortType));
            if (!string.IsNullOrEmpty(filter))
                args.Add(("filter", filter));

            var payload = await GetJsonAsync(_http, DataCenterUrl, "https://data.eastmoney.com/", ct, [.. args]);
            if (!payload.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True)
            {
                if (allowEmpty && page == 1 && payload.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() == 9201)
                    return [];
                string msg = payload.TryGetProperty("message", out var m) ? m.ToString() : "unknown";
                throw new InvalidDataException($"东财数据中心 {reportName} 第 {page} 页失败：{msg}");
            }

            var res = payload.GetProperty("result");
            if (res.ValueKind == JsonValueKind.Null)
                return rows;

            if (page == 1)
                pages = Math.Max(1, res.GetProperty("pages").GetInt32());

            if (res.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                rows.AddRange(data.EnumerateArray());

            onProgress?.Invoke(page, pages);
            if (page < pages)
                await Task.Delay(80, ct);
        }
        return rows;
    }

    private async Task<JsonElement> GetJsonAsync(HttpClient client, string url, string? referer, CancellationToken ct, params (string Key, string Value)[] args)
    {
        string fullUrl = args.Length == 0
            ? url
            : url + "?" + string.Join('&', args.Select(a => $"{a.Key}={Uri.EscapeDataString(a.Value)}"));

        string text = await GetUtf8TextAsync(client, fullUrl, referer, ct);
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static async Task<string> GetUtf8TextAsync(HttpClient client, string url, string? referer, CancellationToken ct, int maxAttempts = 3)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                if (referer is not null) req.Headers.Referrer = new Uri(referer);
                using var resp = await client.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                // Read raw bytes instead of ReadAsStringAsync to avoid .NET throwing on Chinese APIs returning charset=gbk/gb2312
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                return Encoding.UTF8.GetString(bytes);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.NotImplemented or (HttpStatusCode)456)
            {
                // Non-retryable HTTP status (rate limit / single-stock 500): fail fast so circuit breaker switches provider immediately
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is not OperationCanceledException && (ex is HttpRequestException or IOException or TaskCanceledException))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), ct);
            }
        }
    }

    private static async Task<string> GetLatin1TextAsync(HttpClient client, string url, string? referer, CancellationToken ct, int maxAttempts = 3)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0");
                if (referer is not null) req.Headers.Referrer = new Uri(referer);
                using var resp = await client.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                return Encoding.Latin1.GetString(bytes);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.NotImplemented or (HttpStatusCode)456)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is not OperationCanceledException && (ex is HttpRequestException or IOException or TaskCanceledException))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), ct);
            }
        }
    }

    private static string? NormalizeSecucode(string? secucode, string? symbol)
    {
        if (!string.IsNullOrWhiteSpace(secucode) && secucode.Contains('.'))
        {
            string s = secucode.Trim().ToUpperInvariant();
            if (s.EndsWith(".SH") || s.EndsWith(".SZ") || s.EndsWith(".BJ"))
                return s;
        }
        if (!string.IsNullOrWhiteSpace(symbol))
            return ClassifyAShare(symbol)?.Secucode;
        return null;
    }

    private static string? GetStr(JsonElement e, string prop)
    {
        if (!e.TryGetProperty(prop, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        string s = v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString();
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    private static int? GetInt(JsonElement e, string prop)
    {
        if (!e.TryGetProperty(prop, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int iv)) return iv;
        return int.TryParse(v.ToString(), out int parsed) ? parsed : null;
    }

    private static long? GetLong(JsonElement e, string prop)
    {
        if (!e.TryGetProperty(prop, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt64(out long lv)) return lv;
            return (long)Math.Round(v.GetDouble());
        }
        return decimal.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? (long)Math.Round(d) : null;
    }

    private static decimal? GetDec(JsonElement e, string prop)
    {
        if (!e.TryGetProperty(prop, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (v.ValueKind == JsonValueKind.Number)
        {
            double dbl = v.GetDouble();
            if (double.IsNaN(dbl) || double.IsInfinity(dbl)) return null;
            return (decimal)dbl;
        }
        return TryParseDecStr(v.GetString());
    }

    private static decimal ParseDec(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number ? (decimal)v.GetDouble() : ParseDecStr(v.GetString());

    private static decimal ParseDecStr(string? s) => TryParseDecStr(s) ?? 0m;

    private static decimal? TryParseDecStr(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s is "-" or "--") return null;
        return decimal.TryParse(s.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private static decimal? ClampDec(decimal? value, decimal min, decimal max)
    {
        if (!value.HasValue) return null;
        return Math.Clamp(value.Value, min, max);
    }

    private static DateOnly? ParseIsoDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length < 10) return null;
        return DateOnly.TryParseExact(s.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    private static DateOnly? ParseCompactDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length < 8) return null;
        return DateOnly.TryParseExact(s.AsSpan(0, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    public void Dispose()
    {
        _http.Dispose();
        _emPushHttp.Dispose();
        _baostock.Dispose();
    }
}
