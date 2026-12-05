using PricePin.Core.OnChain;
using PricePin.Core.Pulse;

namespace PricePin.Core.Tests;

public class ChainTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 1, 20, 0, TimeSpan.Zero);

    // The shape whale-alert.io/data.json had on 2026-12-05 (alerts trimmed to four).
    private const string Sample = """
    {
      "alerts": [
        "1796424277,🚨🚨🚨🚨🚨🚨🚨🚨,\"132,103 #ETH\",\"195,907,245 USD\", transferred from unknown wallet to unknown wallet,https://whale-alert.io/transaction/ethereum/0x1f71e5976e54e62a6e393217edf485b6e1daf956ab652c92d8777718162271ff",
        "1796428276,💵💵💵💵💵💵💵💵💵💵,\"250,000,000 #USDC\",\"250,090,000 USD\", minted at #USDC Treasury,https://whale-alert.io/transaction/solana/4S5CsE7abc",
        "1796430190,🚨🚨🚨🚨🚨,\"2,259 #BTC\",\"102,620,209 USD\", transferred from unknown wallet to #Deribit,https://whale-alert.io/transaction/bitcoin/ee0f56a3b816ffa9e4f40843c161d5de2cbd7de98ef9c854d71de31403a05f6b",
        "1796431000,💵💵,\"100,000,000 #USDC\",\"100,200,000 USD\", transferred from #USDC Treasury to #Kraken,https://whale-alert.io/transaction/ethereum/0xabc",
        "not an alert",
        "1796431000,🚨,\"1 #BTC\",\"1 USD\", transferred,http://insecure.example/x"
      ],
      "average_buy_price": {"s":"BTC","p":"51,663","c":"-2.50"},
      "news": [
        {"headline":"Bitcoin remains under heavy pressure","url":"/stories/d38702f6181baa/Bitcoin-plunges","articles":[{"site":"CoinDesk"},{"site":"Decrypt"},{"site":"CoinDesk"}]},
        {"headline":"Absolute link","url":"https://whale-alert.io/stories/2","articles":["The Block"]},
        {"headline":"No link","url":"javascript:alert(1)","articles":[]}
      ],
      "prices": {"s":"BTC","p":"44,559","c":"-15.88"},
      "profit_ratio": {"s":"BTC","r":"0.867","c":"-4.13"},
      "realized_profit": {"s":"BTC","v":"-6.64561131482326e+09","c":"-41.56"},
      "short_long_hodl": {"s":"BTC","st":"18.2","lt":"81.8","c":"2.79"},
      "volume": {"s":"BTC","v":"4.667255239221252e+10","c":"-4.83"}
    }
    """;

    [Fact]
    public void Parse_ReadsAlertsStatsAndNews()
    {
        var snap = WhaleAlertService.Parse(Sample, Now);
        Assert.NotNull(snap);

        // Newest first; the broken and non-https lines are dropped.
        Assert.Equal(4, snap!.Transfers.Count);
        var kraken = snap.Transfers[0];
        Assert.Equal("USDC", kraken.Symbol);
        Assert.Equal(ChainTransferKind.BetweenExchanges, kraken.Kind);
        Assert.Equal("transferred from USDC Treasury to Kraken", kraken.Text);

        var deribit = snap.Transfers.Single(t => t.Symbol == "BTC");
        Assert.Equal(2_259m, deribit.Amount);
        Assert.Equal(102_620_209m, deribit.ValueUsd);
        Assert.Equal(ChainTransferKind.ToExchange, deribit.Kind);
        Assert.Equal(5, deribit.Level);
        Assert.Equal("bitcoin", deribit.Blockchain);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796430190), deribit.Time);

        var mint = snap.Transfers.Single(t => t.Kind == ChainTransferKind.Mint);
        Assert.Equal(250_000_000m, mint.Amount);
        Assert.Equal("solana", mint.Blockchain);

        var eth = snap.Transfers.Single(t => t.Symbol == "ETH");
        Assert.Equal(ChainTransferKind.Transfer, eth.Kind);
        Assert.Equal(8, eth.Level);

        var s = snap.Stats!;
        Assert.Equal("BTC", s.Symbol);
        Assert.Equal(51_663m, s.AverageBuyPrice!.Value);
        Assert.Equal(-2.50m, s.AverageBuyPrice.ChangePercent);
        Assert.Equal(0.867m, s.ProfitRatio!.Value);
        Assert.Equal(-6_645_611_314.82326m, s.RealizedProfit!.Value);
        Assert.Equal(18.2m, s.ShortTermPercent);
        Assert.Equal(81.8m, s.LongTermPercent);
        Assert.Equal(46_672_552_392.21252m, s.Volume!.Value);
        Assert.Equal(44_559m, s.Price!.Value);

        Assert.Equal(2, snap.Headlines.Count);
        var news = snap.Headlines[0];
        Assert.Equal("https://whale-alert.io/stories/d38702f6181baa/Bitcoin-plunges", news.Url);
        Assert.Equal(new[] { "CoinDesk", "Decrypt" }, news.Sites);
        Assert.Equal(new[] { "The Block" }, snap.Headlines[1].Sites);
    }

    [Theory]
    [InlineData(" transferred from #Binance to unknown wallet", ChainTransferKind.FromExchange)]
    [InlineData(" transferred from unknown new wallet to #Coinbase", ChainTransferKind.ToExchange)]
    [InlineData(" burned at #Tether Treasury", ChainTransferKind.Burn)]
    [InlineData(" unlocked from vesting contract", ChainTransferKind.Other)]
    public void Classify_ReadsDirectionFromTags(string text, ChainTransferKind kind) =>
        Assert.Equal(kind, WhaleAlertService.Classify(text));

    [Theory]
    [InlineData("//evil.example/x", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("/stories/abc", "https://whale-alert.io/stories/abc")]
    public void Absolute_OnlyMakesWhaleAlertLinks(string url, string? expected) =>
        Assert.Equal(expected, WhaleAlertService.Absolute(url));

    [Fact]
    public void Parse_RejectsSomethingElse()
    {
        Assert.Null(WhaleAlertService.Parse("{}", Now));
        Assert.Null(WhaleAlertService.Parse("[1,2]", Now));
    }

    [Theory]
    [InlineData("51,663", "51663")]
    [InlineData("-6.6e+09", "-6600000000")]
    [InlineData(" 0.867 ", "0.867")]
    public void Number_ReadsCommasAndExponents(string text, string expected) =>
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), WhaleAlertService.Number(text));

    [Fact]
    public void ChainIsOffUntilTurnedOn()
    {
        var s = new PulseSettings { ChainNotifyUsd = -5 };
        s.Normalize();
        Assert.False(s.ChainEnabled);
        Assert.Equal(100_000_000m, s.ChainNotifyUsd);
    }
}
