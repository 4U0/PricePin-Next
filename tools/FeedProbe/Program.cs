// Usage: dotnet run --project tools/FeedProbe [seconds] [coins...]
// Example: dotnet run --project tools/FeedProbe 10 BTC ETH SUI
using System.Diagnostics;
using PricePin.Core.Dex;
using PricePin.Core.Feeds;
using PricePin.Core.History;
using PricePin.Core.Icons;
using PricePin.Core.Market;
using PricePin.Core.Fees;
using PricePin.Core.News;
using PricePin.Core.Radar;
using PricePin.Core.Events;
using PricePin.Core.Alerts;
using PricePin.Core.Listings;
using PricePin.Core.Odds;
using PricePin.Core.OnChain;

var seconds = args.Length > 0 && int.TryParse(args[0], out var s) ? s : 12;
var coins = args.Skip(1).DefaultIfEmpty("BTC").Concat(args.Length > 1 ? [] : ["ETH", "SOL"]).ToArray();
var symbols = coins.Select(c => new MarketSymbol(c, "USD")).ToList();

Console.WriteLine($"Probing feeds for {seconds}s with {string.Join(", ", coins)}\n");

IMarketFeed[] feeds = [new BinanceFeed(), new CoinbaseFeed(), new KrakenFeed(), new BinanceRestFeed(), new CoinbaseRestFeed()];
var streamingOk = 0;

foreach (var feed in feeds)
{
    var ticks = 0;
    var bySymbol = new Dictionary<string, Ticker>();
    var firstTickMs = -1L;
    var sw = Stopwatch.StartNew();
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    string result;
    try
    {
        await feed.RunSessionAsync(symbols, t =>
        {
            lock (bySymbol)
            {
                ticks++;
                if (firstTickMs < 0) firstTickMs = sw.ElapsedMilliseconds;
                bySymbol[t.Base] = bySymbol.TryGetValue(t.Base, out var prev) && t.ChangePercent24h is null
                    ? t with { ChangePercent24h = prev.ChangePercent24h }
                    : t;
            }
        }, () => { }, cts.Token);
        result = ticks > 0 ? "OK" : "NO DATA";
    }
    catch (FeedException ex)
    {
        result = $"{ex.Failure.ToString().ToUpperInvariant()}: {ex.Message}";
    }

    if (ticks > 0 && feed.IsStreaming)
        streamingOk++;

    Console.WriteLine($"{feed.Name,-18} {result}");
    Console.WriteLine($"{"",-18} {ticks} updates, first after {(firstTickMs < 0 ? "-" : firstTickMs + " ms")}");
    foreach (var (coin, t) in bySymbol.OrderBy(kv => kv.Key))
        Console.WriteLine($"{"",-18} {coin,-5} {t.Last,14}  24h {t.ChangePercent24h?.ToString("0.00") ?? "?",6}%");
    Console.WriteLine();
}

Console.WriteLine("History (24h sparkline):");
var history = new PriceHistoryService();
foreach (var sym in symbols)
{
    var closes = await history.GetLast24hAsync(sym);
    Console.WriteLine($"  {sym,-9} {closes.Count} points" + (closes.Count > 0 ? $", {closes[0]} → {closes[^1]}" : ""));
}

Console.WriteLine("\nDetail chart candles:");
var candles = new CandleService();
foreach (var range in Enum.GetValues<ChartRange>())
{
    var series = await candles.GetAsync(symbols[0], range);
    Console.WriteLine($"  {symbols[0],-9} {range,-6} " + (series is null
        ? "none"
        : $"{series.Candles.Count} candles from {series.Source}, {series.Candles[0].Time:yyyy-MM-dd HH:mm} → {series.Candles[^1].Time:yyyy-MM-dd HH:mm}"));
}

Console.WriteLine("\nMarket overview:");
var overview = await new MarketOverviewService().GetAsync("USD");
Console.WriteLine($"  Market cap {overview.TotalMarketCap?.ToString("N0") ?? "?"} {overview.MarketCapCurrency}, 24h {overview.MarketCapChange24h?.ToString("0.00") ?? "?"}%");
Console.WriteLine($"  BTC dominance {overview.BtcDominance?.ToString("0.0") ?? "?"}%, ETH {overview.EthDominance?.ToString("0.0") ?? "?"}%");
Console.WriteLine($"  Fear & Greed {overview.FearGreed?.ToString() ?? "?"} ({overview.FearGreedLevel?.ToString() ?? "?"})");

Console.WriteLine("\nLogos:");
var iconDir = Path.Combine(Path.GetTempPath(), "pricepin-probe-icons");
var icons = new CoinIconService(iconDir);
foreach (var coin in coins.Append("SUI").Distinct())
{
    var path = await icons.GetIconPathAsync(coin);
    Console.WriteLine($"  {coin,-5} {(path is null ? "not found" : new FileInfo(path).Length + " bytes")}");
}

Console.WriteLine("\nSparkline history by period:");
foreach (var period in Enum.GetValues<ChangePeriod>())
{
    var closes = await history.GetAsync(symbols[0], period);
    Console.WriteLine($"  {symbols[0],-9} {period,-5} {closes.Count} points" + (closes.Count > 0 ? $", {closes[0]} → {closes[^1]}" : ""));
}

Console.WriteLine("\nFiat rates (USD →):");
foreach (var q in new[] { "EUR", "TRY", "GBP" })
    Console.WriteLine($"  {q} {(await FiatRates.Shared.UsdToAsync(q))?.ToString("0.####") ?? "unavailable"}");

Console.WriteLine("\nDEX tokens (DexScreener + GeckoTerminal):");
var dexOk = false;
try
{
    foreach (var query in new[] { "bonk", "DezXAZ8z7PnrnRJjz3wXBoRgixCa6xjnB7YaB1pPB263", "0x6982508145454Ce325dDbE47a25d4ec3d2311933" })
    {
        var found = await DexScreenerClient.SearchAsync(query);
        Console.WriteLine($"  search \"{query}\": {found.Count} tokens");
        foreach (var p in found.Take(3))
            Console.WriteLine($"    {p.BaseSymbol,-8} {p.Chain,-9} {p.DexId,-12} ${p.PriceUsd} 1h {p.Change1h?.ToString("0.00") ?? "?"}% 24h {p.Change24h?.ToString("0.00") ?? "?"}% liq ${p.LiquidityUsd:N0} logo {(p.ImageUrl is null ? "no" : "yes")}");
    }

    var bonk = (await DexScreenerClient.SearchAsync("DezXAZ8z7PnrnRJjz3wXBoRgixCa6xjnB7YaB1pPB263")).FirstOrDefault();
    if (bonk is not null)
    {
        var token = bonk.ToToken();
        PricePin.Core.Coins.CoinCatalog.Register(token);
        var dex = new DexPriceService();
        Ticker? tick = null;
        dex.TickReceived += t => tick = t;
        await dex.PollOnceAsync([token], "EUR", CancellationToken.None);
        Console.WriteLine($"  poll {token.Symbol} in EUR: {(tick is null ? "no price" : $"{tick.Last} (24h {tick.ChangePercent24h}%, mcap {tick.MarketCap:N0})")}");
        dexOk = tick is not null;

        foreach (var period in Enum.GetValues<ChangePeriod>())
        {
            var closes = await history.GetAsync(new MarketSymbol(token.Key, "USD"), period);
            Console.WriteLine($"  sparkline {period,-5} {closes.Count} points");
        }
        foreach (var range in Enum.GetValues<ChartRange>())
        {
            var started = Stopwatch.StartNew();
            var series = await candles.GetAsync(new MarketSymbol(token.Key, "USD"), range);
            Console.WriteLine($"  chart {range,-6} " + (series is null ? "none" : $"{series.Candles.Count} candles from {series.Source}") + $" ({started.ElapsedMilliseconds} ms)");
            if (series is null && token.PairAddress is { } pool)
                Console.WriteLine("    " + await GeckoTerminalClient.DescribeAsync(token.Chain, pool, range == ChartRange.Year ? "day" : "hour", range == ChartRange.Year ? 1 : 4, range == ChartRange.Year ? 365 : 180));
        }
        var logo = await icons.GetTokenIconPathAsync(token.Key, token.ImageUrl);
        Console.WriteLine($"  logo {(logo is null ? "not found" : new FileInfo(logo).Length + " bytes")}");
    }
}
catch (Exception ex)
{
    Console.WriteLine($"  FAILED: {ex.GetType().Name}: {ex.Message}");
}
Console.WriteLine($"  DEX prices {(dexOk ? "OK" : "NOT WORKING")}");

Console.WriteLine("\nNews feeds:");
var newsOk = 0;
foreach (var (name, urls) in NewsService.Feeds)
{
    foreach (var url in urls)
    {
        var (items, error) = await NewsService.FetchFeedAsync(name, url, CancellationToken.None);
        var dated = items?.Count(i => i.Published != DateTimeOffset.MinValue) ?? 0;
        Console.WriteLine($"  {name,-17} {(items is null ? $"FAILED ({error})" : $"{items.Count} items, {dated} dated")}  {url}" +
                          (items is { Count: > 0 } ? $"\n{"",-19}newest \"{items.OrderByDescending(i => i.Published).First().Title}\"" : ""));
        if (items is not null)
        {
            newsOk++;
            break;
        }
    }
}
var newsCoins = PricePin.Core.Coins.CoinCatalog.All.Select(c => new NewsCoin(c.Symbol, c.Symbol, c.Name)).ToList();
var (merged, okFeeds) = await new NewsService().FetchAsync(newsCoins);
Console.WriteLine($"  merged: {merged.Count} headlines from {okFeeds} feeds, {merged.Count(i => i.Coins.Count > 0)} tagged with coins");
foreach (var item in merged.Take(5))
    Console.WriteLine($"    [{string.Join(",", item.Coins)}] {item.Source}: {item.Title}");

Console.WriteLine("\nNetwork fees:");
var fees = new FeeService();
var btcFees = await fees.FetchBitcoinAsync();
Console.WriteLine($"  mempool.space   {(btcFees is null ? "FAILED" : $"fastest {btcFees.Fastest}, 30m {btcFees.HalfHour}, 1h {btcFees.Hour}, economy {btcFees.Economy} sat/vB")}");
foreach (var rpc in FeeService.EthereumRpcUrls)
{
    var (gas, gasError) = await FeeService.FetchEthereumAsync(rpc, CancellationToken.None);
    Console.WriteLine($"  {new Uri(rpc).Host,-28} {(gas is null ? $"FAILED ({gasError})" : $"base {gas.BaseFeeGwei} + tip {gas.PriorityFeeGwei} gwei")}");
}

Console.WriteLine("\nEvent calendar:");
var (week, weekError) = await EventCalendarService.FetchWeekWithErrorAsync(CancellationToken.None);
Console.WriteLine($"  Forex Factory   {(week is null ? $"FAILED ({weekError})" : $"{week.Count} high-impact events this week, {week.Count(e => e.Country == "USD")} for the US")}");
foreach (var e in week?.Where(e => e.Country == "USD").Take(5) ?? [])
    Console.WriteLine($"    {e.Time:ddd HH:mm}Z {e.Title} (forecast {e.Forecast ?? "-"}, previous {e.Previous ?? "-"})");
var (curated, curatedError) = await EventCalendarService.FetchCuratedWithErrorAsync(CancellationToken.None);
Console.WriteLine($"  events.json     {(curated is null ? $"FAILED ({curatedError}), built-in copy has {EventCalendarService.LoadBundled().Count}" : $"{curated.Count} known dates, next: {curated.FirstOrDefault(e => e.Time > DateTimeOffset.UtcNow)?.Title}")}");
var (halving, halvingError) = await EventCalendarService.FetchHalvingWithErrorAsync(DateTimeOffset.UtcNow, CancellationToken.None);
Console.WriteLine($"  halving         {(halving is null ? $"FAILED ({halvingError})" : $"block {halving.TipHeight:N0}, halving at {halving.HalvingHeight:N0} around {halving.Estimated:yyyy-MM-dd} (avg block {halving.AverageBlock.TotalMinutes:0.0} min)")}");

Console.WriteLine("\nSmart alerts:");
foreach (var (exchange, fetch) in ListingService.Exchanges)
{
    try
    {
        var listed = await fetch(CancellationToken.None);
        Console.WriteLine($"  {exchange,-15} {(listed is null ? "FAILED (unexpected answer)" : $"{listed.Count} coins trading")}");
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
    {
        Console.WriteLine($"  {exchange,-15} FAILED ({ex.GetType().Name}: {ex.Message})");
    }
}
var day = await new CandleService().GetAsync(new MarketSymbol("BTC", "USD"), ChartRange.Day);
if (day is null)
    Console.WriteLine("  volume check    FAILED (no 15-minute candles)");
else
{
    var ratio = VolumeSpikes.Check("BTC", day.Candles, 0.0001m, DateTimeOffset.UtcNow);
    Console.WriteLine($"  volume check    {day.Candles.Count} candles from {day.Source}, last hour is {(ratio is null ? "n/a" : $"{ratio.Ratio}x")} an average hour");
}

Console.WriteLine("\nPrediction odds:");
var (poly, polyError) = await OddsService.FetchPolymarketWithErrorAsync(DateTimeOffset.UtcNow, CancellationToken.None);
Console.WriteLine($"  Polymarket      {(poly is null ? $"FAILED ({polyError})" : $"{poly.Count} crypto markets")}");
foreach (var m in poly?.Take(5) ?? [])
    Console.WriteLine($"    {m.Title} | {string.Join(", ", m.Highlights(3).Select(o => $"{o.Label} {o.Chance:P0}"))} | ${m.Volume24hUsd:N0} today");
foreach (var series in OddsService.KalshiSeries)
{
    var (km, kError) = await OddsService.FetchKalshiSeriesWithErrorAsync(series, DateTimeOffset.UtcNow, CancellationToken.None);
    Console.WriteLine($"  Kalshi {series,-10} {(kError is not null ? $"FAILED ({kError})" : km is null ? "no open event" : $"{km.Title} | {string.Join(", ", km.Highlights(3).Select(o => $"{o.Label} {o.Chance:P0}"))} | ${km.Volume24hUsd:N0} today")}");
}
try
{
    // Which crypto series Kalshi has, to keep OddsService.KalshiSeries current.
    using var seriesDoc = System.Text.Json.JsonDocument.Parse(await Http.Client.GetStringAsync(OddsService.KalshiBase + "/series?category=Crypto"));
    var list = seriesDoc.RootElement.TryGetProperty("series", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array
        ? arr.EnumerateArray().Select(x => $"{x.GetProperty("ticker").GetString()} ({(x.TryGetProperty("frequency", out var f) ? f.GetString() : "?")})").ToList()
        : [];
    Console.WriteLine($"  Kalshi crypto series ({list.Count}): {string.Join(", ", list.Take(80))}");
}
catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
{
    Console.WriteLine($"  Kalshi series   FAILED ({ex.GetType().Name}: {ex.Message})");
}

Console.WriteLine("\nWhale Alert (whale-alert.io data.json, unofficial):");
try
{
    var wa = new WhaleAlertService();
    var snap = await wa.FetchAsync();
    Console.WriteLine($"  Whale Alert     {snap.Transfers.Count} transfers, {snap.Headlines.Count} stories ({snap.Headlines.FirstOrDefault()?.Url}), stats {(snap.Stats is null ? "MISSING" : "OK")}");
    foreach (var t in snap.Transfers.Take(4))
        Console.WriteLine($"    {t.Time:HH:mm} {t.Amount:N0} {t.Symbol} (${t.ValueUsd:N0}) {t.Kind}: {t.Text}");
    if (snap.Stats is { } st)
        Console.WriteLine($"    avg buy {st.AverageBuyPrice?.Value:N0}, profit ratio {st.ProfitRatio?.Value}, realized {st.RealizedProfit?.Value:N0}, holders {st.ShortTermPercent}/{st.LongTermPercent}, volume {st.Volume?.Value:N0}");
    var again = await wa.FetchAsync();
    Console.WriteLine($"  second fetch    {(ReferenceEquals(again, snap) ? "not modified (cached)" : "downloaded again")}");
}
catch (FeedException ex)
{
    Console.WriteLine($"  Whale Alert     FAILED ({ex.Failure}: {ex.Message}{(ex.InnerException is { } inner ? " / " + inner.Message : "")})");
}

Console.WriteLine("\nWhale and liquidation streams (every trade counted, no size filter):");
async Task ProbeStream(string name, Uri uri, IReadOnlyList<string> subscribe, Func<ReadOnlyMemory<byte>, int> parse, int secs, string? ping = null)
{
    var events = 0;
    var messages = 0;
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(secs));
    string result;
    try
    {
        await WebSocketSession.RunAsync(name, uri, subscribe, span =>
        {
            messages++;
            try { events += parse(span.ToArray()); } catch (System.Text.Json.JsonException) { }
        }, TimeSpan.FromSeconds(secs + 5), TimeSpan.FromHours(1), cts.Token, ping, TimeSpan.FromSeconds(20));
        result = "OK";
    }
    catch (OperationCanceledException)
    {
        result = "OK";
    }
    catch (FeedException ex)
    {
        result = $"{ex.Failure.ToString().ToUpperInvariant()}: {ex.Message}";
    }
    // GitHub's runners are in the US, where Binance refuses connections (HTTP 451) or, for
    // futures, connects and sends nothing. Users elsewhere get Binance; the app falls back to
    // Coinbase trades and runs Bybit liquidations alongside, so this is not a failure.
    var expected = name.StartsWith("Binance", StringComparison.Ordinal) && messages == 0
        ? " (expected from US runners: Binance blocks the US; the app uses Coinbase/Bybit there)"
        : "";
    Console.WriteLine($"  {name,-22} {result}, {messages} messages, {events} events{expected}");
}
await ProbeStream("Binance trades", RadarService.BinanceTradesUri(["BTC", "ETH"]), [], m => RadarService.ParseBinanceAggTrade(m.Span) is null ? 0 : 1, 10);
// Fills joined into whole orders, the way the radar counts whale trades.
var grouped = new FillGrouper();
var orders = new List<RadarEvent>();
await ProbeStream("Coinbase trades", new Uri("wss://ws-feed.exchange.coinbase.com"), [RadarService.CoinbaseSubscribe(["BTC", "ETH"])],
    m =>
    {
        if (RadarService.ParseCoinbaseMatch(m.Span, out var order) is not { } fill)
            return 0;
        if (grouped.Add(fill, order ?? RadarService.SameMomentKey(fill)) is { } done)
            orders.Add(done);
        return 1;
    }, 10);
orders.AddRange(grouped.Flush(long.MaxValue));
Console.WriteLine($"  {"  as whole orders",-22} {orders.Count} orders, biggest {RadarService.FormatUsd(orders.Select(o => o.ValueUsd).DefaultIfEmpty().Max())}");
await ProbeStream("Binance liquidations", new Uri("wss://fstream.binance.com/ws/!forceOrder@arr"), [], m => RadarService.ParseBinanceForceOrder(m.Span) is null ? 0 : 1, 30);
await ProbeStream("Bybit liquidations", new Uri("wss://stream.bybit.com/v5/public/linear"), [RadarService.BybitSubscribe(["BTC", "ETH", "SOL", "XRP", "DOGE"])],
    m => RadarService.ParseBybitLiquidations(m.Span).Count(), 45, RadarService.BybitPing);

Console.WriteLine($"\n{streamingOk} of 3 streaming feeds delivered data.");
return streamingOk > 0 ? 0 : 1;
