using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PricePin.Core.OnChain;
using PricePin.Core.Coins;
using PricePin.Core.Market;
using PricePin.Core.Pulse;
using PricePin.Services;

namespace PricePin.ViewModels;

/// <summary>One big on-chain transfer in the list.</summary>
public sealed partial class ChainTransferViewModel(ChainTransfer t)
{
    public ChainTransfer Transfer { get; } = t;

    /// <summary>Into an exchange (may be sold) is red; out of one, or newly minted, is green; the rest are neutral.</summary>
    public bool? IsUp => Transfer.Kind switch
    {
        ChainTransferKind.ToExchange or ChainTransferKind.Burn => false,
        ChainTransferKind.FromExchange or ChainTransferKind.Mint => true,
        _ => null,
    };

    /// <summary>"2,259 BTC".</summary>
    public string AmountText => Transfer.Amount.ToString(Transfer.Amount >= 100 ? "#,0" : "#,0.##", CultureInfo.CurrentCulture)
                                + " " + CoinCatalog.DisplaySymbol(Transfer.Symbol);

    public string ValueText => RadarText.Usd(Transfer.ValueUsd);

    /// <summary>"transferred from unknown wallet to Deribit" (Whale Alert's own words, in English).</summary>
    public string Text => Transfer.Text;

    /// <summary>"Bitcoin · 12m ago".</summary>
    public string MetaText
    {
        get
        {
            var chain = Transfer.Blockchain is { Length: > 0 } b ? char.ToUpperInvariant(b[0]) + b[1..] : null;
            var ago = PulseViewModel.FormatAgo(DateTimeOffset.UtcNow - Transfer.Time);
            return chain is null ? ago : $"{chain} · {ago}";
        }
    }

    /// <summary>Whale (Segoe glyph) for plain transfers; up/down arrows for exchange flows; plus/minus for mints and burns.</summary>
    public string Glyph => Transfer.Kind switch
    {
        ChainTransferKind.ToExchange => "",
        ChainTransferKind.FromExchange => "",
        ChainTransferKind.Mint => "",
        ChainTransferKind.Burn => "",
        _ => "",
    };

    [RelayCommand]
    private void Open() => PulseViewModel.OpenLink(Transfer.Url);
}

/// <summary>A story Whale Alert groups from several sites.</summary>
public sealed partial class ChainHeadlineViewModel(ChainHeadline h)
{
    public string Title => h.Title;

    /// <summary>"CoinDesk, Decrypt +2".</summary>
    public string SitesText => h.Sites.Count <= 2
        ? string.Join(", ", h.Sites)
        : string.Join(", ", h.Sites.Take(2)) + " +" + (h.Sites.Count - 2).ToString(CultureInfo.CurrentCulture);

    [RelayCommand]
    private void Open() => PulseViewModel.OpenLink(h.Url);
}

/// <summary>
/// The On-chain tab: big transfers, Bitcoin holder stats and grouped headlines from whale-alert.io.
/// Nothing is downloaded until the user turns it on. It then refreshes every minute while the
/// window is open, or every few minutes in the background when transfer notifications are on.
/// </summary>
public sealed partial class ChainViewModel : ObservableObject
{
    public static readonly TimeSpan OpenEvery = WhaleAlertService.MinInterval;
    public static readonly TimeSpan BackgroundEvery = TimeSpan.FromMinutes(3);
    private const int MaxRows = 60;

    private readonly AppViewModel _app;
    private readonly Func<bool> _windowOpen;
    private readonly WhaleAlertService _service = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly List<ChainTransfer> _all = [];
    private ChainSnapshot? _snapshot;
    private DateTime _loadedAt = DateTime.MinValue;
    private bool _loading;

    public ChainViewModel(AppViewModel app, Func<bool> windowOpen)
    {
        _app = app;
        _windowOpen = windowOpen;
        _enabled = Settings.ChainEnabled;
        _onlyMyCoins = Settings.ChainOnlyMyCoins;
        _notify = Settings.NotifyChain;
        var at = PulseSettings.ChainNotifyThresholds.OrderBy(o => Math.Abs(o - Settings.ChainNotifyUsd)).First();
        _notifyAt = at;
        NotifyOptions = PulseSettings.ChainNotifyThresholds
            .Select(v => new ChoiceOption(v.ToString(CultureInfo.InvariantCulture), () => RadarText.Usd(v), _ => NotifyAt = v) { IsSelected = v == at })
            .ToList();
        _status = _enabled ? Loc.T("Chain.Loading") : "";
    }

    private PulseSettings Settings => _app.Settings.Pulse;

    /// <summary>Raised for a notification: title and body.</summary>
    public event Action<string, string>? NotificationRequested;

    public ObservableCollection<ChainTransferViewModel> Transfers { get; } = [];
    public ObservableCollection<ChainHeadlineViewModel> Headlines { get; } = [];
    public IReadOnlyList<ChoiceOption> NotifyOptions { get; }

    [ObservableProperty] private string _status;

    [ObservableProperty] private bool _hasHeadlines;

    /// <summary>Whether the user turned Whale Alert data on.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOff))]
    private bool _enabled;

    public bool IsOff => !Enabled;

    partial void OnEnabledChanged(bool value)
    {
        Settings.ChainEnabled = value;
        _app.Save();
        if (value)
        {
            Status = Loc.T("Chain.Loading");
            _loadedAt = DateTime.MinValue;
            OnTick();
        }
        else
        {
            _snapshot = null;
            _all.Clear();
            _seen.Clear();
            Transfers.Clear();
            Headlines.Clear();
            HasHeadlines = false;
            ClearStats();
            Status = "";
        }
    }

    [RelayCommand]
    private void TurnOn() => Enabled = true;

    [ObservableProperty] private bool _onlyMyCoins;

    partial void OnOnlyMyCoinsChanged(bool value)
    {
        Settings.ChainOnlyMyCoins = value;
        _app.Save();
        Show();
    }

    [ObservableProperty] private bool _notify;

    partial void OnNotifyChanged(bool value)
    {
        Settings.NotifyChain = value;
        _app.Save();
        OnTick();
    }

    [ObservableProperty] private decimal _notifyAt;

    partial void OnNotifyAtChanged(decimal value)
    {
        Settings.ChainNotifyUsd = value;
        foreach (var o in NotifyOptions)
            o.IsSelected = o.Value == value.ToString(CultureInfo.InvariantCulture);
        _app.Save();
    }

    // ---- Stats ----------------------------------------------------------------------------

    [ObservableProperty] private bool _hasStats;
    [ObservableProperty] private string _avgBuyText = "—";
    [ObservableProperty] private string _avgBuyChange = "";
    [ObservableProperty] private bool? _avgBuyUp;
    [ObservableProperty] private string _profitRatioText = "—";
    [ObservableProperty] private string _profitRatioChange = "";
    [ObservableProperty] private bool? _profitRatioUp;
    [ObservableProperty] private string _realizedText = "—";
    [ObservableProperty] private string _realizedChange = "";
    [ObservableProperty] private bool? _realizedUp;
    [ObservableProperty] private string _volumeText = "—";
    [ObservableProperty] private string _volumeChange = "";
    [ObservableProperty] private bool? _volumeUp;
    [ObservableProperty] private string _holdersText = "";

    /// <summary>Short-term holders' share of supply, 0 to 1, for the split bar.</summary>
    [ObservableProperty] private double _shortTermFill;

    // ---- Loading --------------------------------------------------------------------------

    private bool Needed => Enabled && (_windowOpen() || Notify);

    /// <summary>Called every few seconds by the Pulse timer.</summary>
    public void OnTick()
    {
        if (!Needed || _loading)
            return;
        var every = _windowOpen() ? OpenEvery : BackgroundEvery;
        if (DateTime.UtcNow - _loadedAt >= every)
            _ = LoadAsync();
    }

    [RelayCommand]
    public Task Reload()
    {
        if (!Enabled)
            return Task.CompletedTask;
        // Never faster than once a minute, even when the user keeps clicking.
        if (DateTime.UtcNow - _loadedAt < WhaleAlertService.MinInterval)
            return Task.CompletedTask;
        return LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (_loading)
            return;
        _loading = true;
        try
        {
            var snap = await _service.FetchAsync(_lifetime.Token);
            _loadedAt = DateTime.UtcNow;
            if (!Enabled)
                return;
            var first = _snapshot is null;
            _snapshot = snap;
            var fresh = new List<ChainTransfer>();
            foreach (var t in snap.Transfers)
            {
                if (_seen.Add(t.Url + "|" + t.Symbol))
                {
                    fresh.Add(t);
                    _all.Add(t);
                }
            }
            _all.Sort((a, b) => b.Time.CompareTo(a.Time));
            if (_all.Count > 200)
                _all.RemoveRange(200, _all.Count - 200);
            Status = "";
            Show();
            if (!first)
                NotifyAbout(fresh);
        }
        catch (FeedException ex)
        {
            _loadedAt = DateTime.UtcNow;
            if (Enabled)
                Status = ex.Failure == FeedFailure.Blocked ? Loc.T("Chain.Blocked") : Loc.T("Chain.Offline");
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _loading = false;
        }
    }

    private void Show()
    {
        var mine = _app.Pulse.MyCoins();
        Transfers.Clear();
        foreach (var t in _all.Where(t => !OnlyMyCoins || mine.Contains(t.Symbol)).Take(MaxRows))
            Transfers.Add(new ChainTransferViewModel(t));
        if (_snapshot is null)
            return;

        if (Transfers.Count == 0 && _all.Count > 0 && Status.Length == 0)
            Status = Loc.T("Chain.NoneForMyCoins");
        else if (Transfers.Count > 0 && Status == Loc.T("Chain.NoneForMyCoins"))
            Status = "";

        Headlines.Clear();
        foreach (var h in _snapshot.Headlines.Take(8))
            Headlines.Add(new ChainHeadlineViewModel(h));
        HasHeadlines = Headlines.Count > 0;
        ShowStats(_snapshot.Stats);
    }

    private void ShowStats(ChainStats? s)
    {
        if (s is null)
        {
            ClearStats();
            return;
        }
        var c = CultureInfo.CurrentCulture;
        HasStats = true;
        (AvgBuyText, AvgBuyChange, AvgBuyUp) = Stat(s.AverageBuyPrice, v => "$" + v.ToString("#,0", c));
        (ProfitRatioText, ProfitRatioChange, ProfitRatioUp) = Stat(s.ProfitRatio, v => v.ToString("0.000", c));
        (RealizedText, RealizedChange, RealizedUp) = Stat(s.RealizedProfit, SignedUsd);
        (VolumeText, VolumeChange, VolumeUp) = Stat(s.Volume, RadarText.Usd);
        if (s.ShortTermPercent is { } st && s.LongTermPercent is { } lt)
        {
            HoldersText = Loc.F("Chain.HoldersSplit", st.ToString("0.#", c), lt.ToString("0.#", c));
            ShortTermFill = (double)Math.Clamp(st / 100m, 0m, 1m);
        }
        else
        {
            HoldersText = "—";
            ShortTermFill = 0;
        }
    }

    private void ClearStats()
    {
        HasStats = false;
        AvgBuyText = ProfitRatioText = RealizedText = VolumeText = "—";
        AvgBuyChange = ProfitRatioChange = RealizedChange = VolumeChange = HoldersText = "";
        AvgBuyUp = ProfitRatioUp = RealizedUp = VolumeUp = null;
        ShortTermFill = 0;
    }

    private static (string Text, string Change, bool? Up) Stat(ChainStat? stat, Func<decimal, string> format)
    {
        if (stat is null)
            return ("—", "", null);
        var change = stat.ChangePercent;
        var changeText = change is { } ch && ch != 0
            ? (ch > 0 ? "+" : "−") + Math.Abs(ch).ToString("0.##", CultureInfo.CurrentCulture) + "%"
            : "";
        return (format(stat.Value), changeText, change is { } d && d != 0 ? d > 0 : null);
    }

    /// <summary>"−$6.65B" or "+$1.2B".</summary>
    internal static string SignedUsd(decimal v) => (v < 0 ? "−" : "+") + RadarText.Usd(Math.Abs(v));

    private void NotifyAbout(List<ChainTransfer> fresh)
    {
        if (!Notify || fresh.Count == 0)
            return;
        var mine = _app.Pulse.MyCoins();
        var big = fresh
            .Where(t => t.ValueUsd >= NotifyAt && (!OnlyMyCoins || mine.Contains(t.Symbol)))
            .OrderByDescending(t => t.ValueUsd)
            .FirstOrDefault();
        if (big is null)
            return;
        var row = new ChainTransferViewModel(big);
        NotificationRequested?.Invoke(Loc.F("Chain.NotifyTitle", row.AmountText, row.ValueText), row.Text);
    }

    public void RefreshText()
    {
        if (!Enabled)
            return;
        if (_snapshot is null)
            Status = Loc.T("Chain.Loading");
        Show();
    }

    public void Stop() => _lifetime.Cancel();
}
