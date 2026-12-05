using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using PricePin.Core.Feeds;
using PricePin.Core.Market;

namespace PricePin.Core.OnChain;

/// <summary>Where a big on-chain transfer went, read from Whale Alert's wording.</summary>
public enum ChainTransferKind
{
    /// <summary>Between wallets that are not known exchanges ("unknown wallet to unknown wallet").</summary>
    Transfer,

    /// <summary>Into an exchange: coins that may be about to be sold.</summary>
    ToExchange,

    /// <summary>Out of an exchange: coins usually being taken off the market.</summary>
    FromExchange,

    /// <summary>From one exchange to another.</summary>
    BetweenExchanges,

    /// <summary>New coins created, usually stablecoins printed by their issuer.</summary>
    Mint,

    /// <summary>Coins destroyed by their issuer.</summary>
    Burn,

    /// <summary>Anything else (an unlock, a frozen wallet, a dormant wallet waking up...).</summary>
    Other,
}

/// <summary>One big on-chain transfer, as Whale Alert announced it.</summary>
/// <param name="Symbol">"BTC", "USDC".</param>
/// <param name="Amount">Coins moved.</param>
/// <param name="ValueUsd">What they were worth when they moved, in US dollars.</param>
/// <param name="Text">What happened, as Whale Alert wrote it without hashtags: "transferred from unknown wallet to Deribit".</param>
/// <param name="Url">The transaction's page on whale-alert.io.</param>
/// <param name="Level">How many alarm emoji Whale Alert gave it: more means bigger.</param>
public sealed record ChainTransfer(
    DateTimeOffset Time,
    string Symbol,
    decimal Amount,
    decimal ValueUsd,
    string Text,
    string Url,
    int Level,
    ChainTransferKind Kind)
{
    /// <summary>The blockchain the transfer is on, from its link ("bitcoin", "ethereum", "solana").</summary>
    public string? Blockchain
    {
        get
        {
            const string marker = "/transaction/";
            var i = Url.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0)
                return null;
            var rest = Url[(i + marker.Length)..];
            var slash = rest.IndexOf('/');
            return slash > 0 ? rest[..slash] : null;
        }
    }
}

/// <summary>A number with its change in percent ("51,663", "-2.50").</summary>
public sealed record ChainStat(decimal Value, decimal? ChangePercent);

/// <summary>Bitcoin on-chain statistics from Whale Alert. Any of them can be missing.</summary>
/// <param name="AverageBuyPrice">The average price every coin last moved at (realized price), in US dollars.</param>
/// <param name="ProfitRatio">Profit ratio of coins spent (above 1: holders sell at a profit on average).</param>
/// <param name="RealizedProfit">Profit minus loss locked in by coins that moved, in US dollars.</param>
/// <param name="ShortTermPercent">Share of supply held by short-term holders, in percent.</param>
/// <param name="LongTermPercent">Share held by long-term holders, in percent.</param>
/// <param name="HolderChangePercent">How much the short-term share changed, in percent.</param>
/// <param name="Volume">On-chain volume, in US dollars.</param>
public sealed record ChainStats(
    string Symbol,
    ChainStat? Price,
    ChainStat? AverageBuyPrice,
    ChainStat? ProfitRatio,
    ChainStat? RealizedProfit,
    decimal? ShortTermPercent,
    decimal? LongTermPercent,
    decimal? HolderChangePercent,
    ChainStat? Volume)
{
    public bool IsEmpty => Price is null && AverageBuyPrice is null && ProfitRatio is null && RealizedProfit is null
                           && ShortTermPercent is null && Volume is null;
}

/// <summary>A story Whale Alert groups from several news sites.</summary>
public sealed record ChainHeadline(string Title, string Url, IReadOnlyList<string> Sites);

/// <summary>Everything one download of Whale Alert's data gives.</summary>
public sealed record ChainSnapshot(IReadOnlyList<ChainTransfer> Transfers, ChainStats? Stats, IReadOnlyList<ChainHeadline> Headlines, DateTimeOffset Time);

/// <summary>
/// Large on-chain transfers, Bitcoin holder statistics and grouped headlines from whale-alert.io.
/// <para>
/// This reads the same JSON file whale-alert.io's own home page loads. It is not Whale Alert's
/// official API (which needs a paid key), so it can change or stop without notice; the user
/// turns it on themselves, and every transfer links back to Whale Alert. It asks at most once
/// a minute and sends If-Modified-Since, so an unchanged file costs almost nothing.
/// </para>
/// </summary>
public sealed class WhaleAlertService
{
    public const string Url =
        "https://whale-alert.io/data.json?alerts=12&prices=BTC&short_long_hodl=bitcoin%2CBTC&profit_ratio=bitcoin%2CBTC"
        + "&average_buy_price=bitcoin%2CBTC&realized_profit=bitcoin%2CBTC&volume=bitcoin%2CBTC&news=true";

    public const string Home = "https://whale-alert.io/";

    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(60);

    private DateTimeOffset? _lastModified;
    private ChainSnapshot? _last;

    /// <summary>
    /// Downloads the latest data. Returns the previous snapshot when the file has not changed,
    /// and throws a <see cref="FeedException"/> when Whale Alert cannot be reached or answers
    /// with something that is not its data.
    /// </summary>
    public async Task<ChainSnapshot> FetchAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Url);
        if (_lastModified is { } since && _last is not null)
            request.Headers.IfModifiedSince = since;
        try
        {
            using var response = await Http.Client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && _last is not null)
                return _last;
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var snapshot = Parse(text, DateTimeOffset.UtcNow)
                           ?? throw new FeedException(FeedFailure.Transient, "Whale Alert sent something unexpected");
            _lastModified = response.Content.Headers.LastModified;
            _last = snapshot;
            return snapshot;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw Http.ToFeedException("Whale Alert", ex);
        }
        catch (JsonException ex)
        {
            throw new FeedException(FeedFailure.Transient, "Whale Alert sent something unexpected", ex);
        }
    }

    /// <summary>Reads the whole file; null when it is not Whale Alert's data at all.</summary>
    internal static ChainSnapshot? Parse(string json, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var transfers = new List<ChainTransfer>();
        if (root.TryGetProperty("alerts", out var alerts) && alerts.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in alerts.EnumerateArray())
            {
                if (a.ValueKind == JsonValueKind.String && ParseAlert(a.GetString()!) is { } t)
                    transfers.Add(t);
            }
        }

        var headlines = new List<ChainHeadline>();
        if (root.TryGetProperty("news", out var news) && news.ValueKind == JsonValueKind.Array)
        {
            foreach (var n in news.EnumerateArray())
            {
                if (n.ValueKind != JsonValueKind.Object || Json.String(n, "headline") is not { Length: > 0 } title)
                    continue;
                // Story links are relative to the site ("/stories/d387…/Bitcoin-plunges").
                if (Absolute(Json.String(n, "url")) is not { } url)
                    continue;
                IReadOnlyList<string> sites = n.TryGetProperty("articles", out var arts) && arts.ValueKind == JsonValueKind.Array
                    ? arts.EnumerateArray().Select(SiteName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                    : [];
                headlines.Add(new ChainHeadline(title.Trim(), url, sites));
            }
        }

        var stats = ParseStats(root);
        if (transfers.Count == 0 && headlines.Count == 0 && stats is null)
            return null;
        return new ChainSnapshot(transfers.OrderByDescending(t => t.Time).ToList(), stats, headlines, now);
    }

    // An article is a site name, or an object that has one.
    private static string? SiteName(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() is { Length: > 0 } s ? s.Trim() : null,
        JsonValueKind.Object => Json.String(e, "site") ?? Json.String(e, "source") ?? Json.String(e, "name"),
        _ => null,
    };

    private static ChainStats? ParseStats(JsonElement root)
    {
        ChainStat? Stat(string key, string valueName)
        {
            if (!root.TryGetProperty(key, out var o) || o.ValueKind != JsonValueKind.Object || Number(o, valueName) is not { } v)
                return null;
            return new ChainStat(v, Number(o, "c"));
        }

        var price = Stat("prices", "p");
        var avg = Stat("average_buy_price", "p");
        var ratio = Stat("profit_ratio", "r");
        var realized = Stat("realized_profit", "v");
        var volume = Stat("volume", "v");
        decimal? st = null, lt = null, hodlChange = null;
        string? symbol = null;
        if (root.TryGetProperty("short_long_hodl", out var h) && h.ValueKind == JsonValueKind.Object)
        {
            st = Number(h, "st");
            lt = Number(h, "lt") ?? (st is { } s ? 100 - s : null);
            hodlChange = Number(h, "c");
            symbol = Json.String(h, "s");
        }
        foreach (var key in new[] { "average_buy_price", "profit_ratio", "prices" })
        {
            if (symbol is null && root.TryGetProperty(key, out var o) && o.ValueKind == JsonValueKind.Object)
                symbol = Json.String(o, "s");
        }
        var stats = new ChainStats(symbol ?? "BTC", price, avg, ratio, realized, st, lt, hodlChange, volume);
        return stats.IsEmpty ? null : stats;
    }

    /// <summary>A number sent as a number, or as text with thousands commas or an exponent ("51,663", "-6.6e+09").</summary>
    internal static decimal? Number(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var e))
            return null;
        if (e.ValueKind == JsonValueKind.Number)
            return e.TryGetDecimal(out var d) ? d : (decimal)e.GetDouble();
        return e.ValueKind == JsonValueKind.String ? Number(e.GetString()) : null;
    }

    internal static decimal? Number(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var t = text.Trim().Replace(",", "", StringComparison.Ordinal);
        if (decimal.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return d;
        // Exponents too big for decimal's parser still fit as doubles.
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && Math.Abs(f) < 7.9e27
            ? (decimal)f
            : null;
    }

    /// <summary>
    /// One alert line: unix seconds, alarm emoji, "amount #SYMBOL", "value USD", what happened, link.
    /// <code>1796430190,🚨🚨🚨,"2,259 #BTC","102,620,209 USD", transferred from unknown wallet to #Deribit,https://whale-alert.io/transaction/bitcoin/ee0f…</code>
    /// </summary>
    internal static ChainTransfer? ParseAlert(string line)
    {
        var f = SplitCsv(line);
        if (f.Count < 6)
            return null;
        if (!long.TryParse(f[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0)
            return null;
        var url = f[^1].Trim();
        if (!IsHttps(url))
            return null;

        // "2,259 #BTC"
        var amountText = f[2].Trim();
        var hash = amountText.IndexOf('#');
        if (hash <= 0 || Number(amountText[..hash]) is not { } amount)
            return null;
        var symbol = amountText[(hash + 1)..].Trim().ToUpperInvariant();
        if (symbol.Length is 0 or > 15 || !symbol.All(char.IsLetterOrDigit))
            return null;

        // "102,620,209 USD"
        var valueText = f[3].Trim();
        var space = valueText.LastIndexOf(' ');
        var value = Number(space > 0 ? valueText[..space] : valueText) ?? 0m;

        var raw = string.Join(",", f.Skip(4).Take(f.Count - 5)).Trim();
        var level = CountEmoji(f[1]);
        DateTimeOffset time;
        try
        {
            time = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
        return new ChainTransfer(time, symbol, amount, value, raw.Replace("#", "", StringComparison.Ordinal), url, level, Classify(raw));
    }

    /// <summary>Exchanges and other known owners are tagged with '#'; unknown wallets are not.</summary>
    internal static ChainTransferKind Classify(string text)
    {
        var t = text.Trim();
        if (t.StartsWith("minted", StringComparison.OrdinalIgnoreCase))
            return ChainTransferKind.Mint;
        if (t.StartsWith("burned", StringComparison.OrdinalIgnoreCase) || t.StartsWith("burnt", StringComparison.OrdinalIgnoreCase))
            return ChainTransferKind.Burn;
        if (!t.StartsWith("transferred from ", StringComparison.OrdinalIgnoreCase))
            return ChainTransferKind.Other;
        var rest = t["transferred from ".Length..];
        var to = rest.LastIndexOf(" to ", StringComparison.OrdinalIgnoreCase);
        if (to < 0)
            return ChainTransferKind.Other;
        var fromKnown = rest[..to].Contains('#');
        var toKnown = rest[(to + 4)..].Contains('#');
        return (fromKnown, toKnown) switch
        {
            (true, true) => ChainTransferKind.BetweenExchanges,
            (false, true) => ChainTransferKind.ToExchange,
            (true, false) => ChainTransferKind.FromExchange,
            _ => ChainTransferKind.Transfer,
        };
    }

    /// <summary>Splits on commas, keeping quoted fields (which hold thousands commas) whole.</summary>
    internal static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else
                    quoted = !quoted;
            }
            else if (c == ',' && !quoted)
            {
                fields.Add(sb.ToString());
                sb.Clear();
            }
            else
                sb.Append(c);
        }
        fields.Add(sb.ToString());
        return fields;
    }

    /// <summary>Counts emoji (not their joiners or variation selectors) in a run like "🚨🚨🚨".</summary>
    private static int CountEmoji(string s)
    {
        var count = 0;
        var e = StringInfo.GetTextElementEnumerator(s.Trim());
        while (e.MoveNext())
        {
            if (!string.IsNullOrWhiteSpace(e.GetTextElement()))
                count++;
        }
        return count;
    }

    /// <summary>An https link on whale-alert.io for a relative path, or the link itself when it is already https.</summary>
    internal static string? Absolute(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        if (url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)
            && Uri.TryCreate(new Uri(Home), url, out var rel) && rel.Scheme == Uri.UriSchemeHttps && rel.Host == "whale-alert.io")
            return rel.AbsoluteUri;
        return IsHttps(url) ? url : null;
    }

    private static bool IsHttps(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;
}
