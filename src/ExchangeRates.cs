using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Xml;
using System.Xml.Linq;

namespace UsageDesk;

internal readonly record struct FxQuote(DateOnly Date, decimal CnyPerUsd);

internal static class FxRates
{
    internal const int Card = 0, Manual = 1, Online = 2;
    internal const string Endpoint = "https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml";
    const int MaxSize = 65536;
    static readonly Lazy<HttpClient> Client = new(() => new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = MaxSize
    });

    public static async Task<FxQuote> Fetch(CancellationToken token)
    {
        // A fixed, parameterless public GET. No Codex headers, cookies or user input.
        using var response = await Client.Value.GetAsync(Endpoint, HttpCompletionOption.ResponseContentRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return Parse(stream, DateOnly.FromDateTime(DateTime.UtcNow));
    }

    internal static FxQuote Parse(Stream stream, DateOnly utcToday)
    {
        using var xml = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxSize
        });
        var doc = XDocument.Load(xml, LoadOptions.None);
        XNamespace ns = "http://www.ecb.int/vocabulary/2002-08-01/eurofxref";
        XName cube = ns + "Cube";
        var days = doc.Root?.Elements(cube).Elements(cube).ToList();
        if (days == null || days.Count != 1 ||
            !DateOnly.TryParseExact((string?)days[0].Attribute("time"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) || date > utcToday || date < utcToday.AddDays(-10))
            throw new InvalidDataException("Invalid ECB date.");
        decimal Read(string code)
        {
            var matches = days[0].Elements(cube).Where(e => (string?)e.Attribute("currency") == code).ToList();
            if (matches.Count != 1 || !decimal.TryParse((string?)matches[0].Attribute("rate"),
                    NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ||
                number is < 0.1m or > 100m)
                throw new InvalidDataException("Missing or invalid ECB rate.");
            return number;
        }
        // Both rates use EUR as base. Compute a cross rate from the same day's observation.
        var cross = Read("CNY") / Read("USD");
        if (!Sane(cross))
            throw new InvalidDataException("Unexpected USD/CNY cross rate.");
        return new FxQuote(date, decimal.Round(cross, 4, MidpointRounding.AwayFromZero));
    }

    public static bool Sane(decimal rate) => rate is >= 2m and <= 20m;
    public static int Mode(int source, decimal manual) => source switch
    {
        Card or Manual or Online => source,
        _ => manual > 0 ? Manual : Card
    };
    public static decimal Pick(int mode, decimal card, decimal manual, decimal cached, decimal fallback) =>
        mode switch
        {
            Online when Sane(cached) => cached,
            Online when fallback is > 0 and <= 1000 => fallback,
            Manual when manual is > 0 and <= 1000 => manual,
            _ => card
        };

    public static bool Due(int mode, bool sample, bool allowed, DateOnly lastAttempt, DateOnly today) =>
        mode == Online && !sample && allowed && lastAttempt != today;
}

sealed partial class Preferences
{
    // -1 migrates the previous release's Exchange > 0 manual setting.
    public int FxSource { get; set; } = -1;
    public decimal FxCached
    {
        get; set;
    }
    public decimal FxFallback
    {
        get; set;
    }
    public DateOnly FxDate
    {
        get; set;
    }
    public DateOnly FxAttempt
    {
        get; set;
    }
    public long FxChecked
    {
        get; set;
    }
    public bool FxFailed
    {
        get; set;
    }
}

public partial class Dashboard
{
    decimal cardRate, fxDisplayed;
    int RateSource => FxRates.Mode(prefs.FxSource, prefs.Exchange);
    CancellationTokenSource? fxRequest;
    TextBlock? fxValue, fxInfo;
    Border? fxSources;
    Button? fxRefresh;
    UIElement? fxEditor;

    decimal InitialRate(Tariff prices)
    {
        // A malformed rates.json can cause Tariff.Load to return the previous effective card.
        if (cardRate <= 0 || prices.Warning == null)
            cardRate = prices.UsdCny;
        return EffectiveRate();
    }

    decimal EffectiveRate() => FxRates.Pick(RateSource, cardRate, prefs.Exchange, prefs.FxCached, prefs.FxFallback);

    void CancelFxRequest()
    {
        var previous = fxRequest;
        fxRequest = null;
        previous?.Cancel();
    }

    void ResetExchange()
    {
        CancelFxRequest();
        prefs.FxSource = FxRates.Card;
        prefs.FxCached = prefs.FxFallback = prefs.Exchange = 0;
        prefs.FxDate = prefs.FxAttempt = default;
        prefs.FxChecked = 0;
        prefs.FxFailed = false;
        cardRate = 0;
    }

    void ManualRateSaved(decimal n)
    {
        CancelFxRequest();
        prefs.FxSource = FxRates.Manual;
        prefs.Exchange = n;
        rateDraft = null;
        tariff = tariff with
        {
            UsdCny = n
        };
        PaintExchange();
    }

    void ChangeFxSource(int selected)
    {
        if (selected == RateSource)
            return;
        CancelFxRequest();
        if (selected == FxRates.Manual && prefs.Exchange <= 0)
            prefs.Exchange = tariff.UsdCny;
        if (selected == FxRates.Online)
            prefs.FxFallback = tariff.UsdCny;
        prefs.FxSource = selected;
        tariff = tariff with
        {
            UsdCny = EffectiveRate()
        };
        Save();
        PaintExchange();
        UpdateSettingsStatus();
        if (selected == FxRates.Online)
        {
            if (IsSample)
                _ = RefreshFx();
            else
                ExchangeTick();
        }
    }

    void ExchangeTick()
    {
        if (closing)
            return;
        // F5 may replace rates.json while the settings page is still open.
        if (page == 4 && !mini && fxValue != null && fxDisplayed != tariff.UsdCny)
            PaintExchange();
        if (fxRequest != null || RateSource != FxRates.Online)
            return;
        if (FxRates.Due(RateSource, IsSample, prefs.LocalAccess, prefs.FxAttempt, DateOnly.FromDateTime(DateTime.Today)))
            _ = RefreshFx();
    }

    async Task RefreshFx()
    {
        if (closing || fxRequest != null || RateSource != FxRates.Online || (!IsSample && !prefs.LocalAccess))
            return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        fxRequest = request;
        prefs.FxAttempt = DateOnly.FromDateTime(DateTime.Today);
        PaintExchange();
        try
        {
            var quote = IsSample
                ? new FxQuote(DateOnly.FromDateTime(DateTime.UtcNow), 7.1234m)
                : await FxRates.Fetch(request.Token);
            if (closing || request != fxRequest || RateSource != FxRates.Online)
                return;
            if (quote.Date < prefs.FxDate)
                throw new InvalidDataException("ECB date moved backwards.");
            prefs.FxDate = quote.Date;
            prefs.FxCached = quote.CnyPerUsd;
            prefs.FxChecked = Now;
            prefs.FxFailed = false;
            tariff = tariff with
            {
                UsdCny = quote.CnyPerUsd
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
            or XmlException or OperationCanceledException or NotSupportedException)
        {
            if (request == fxRequest && !closing)
                prefs.FxFailed = true;
        }
        finally
        {
            // A manual edit, mode change or reset may have invalidated this request.
            if (request == fxRequest)
            {
                fxRequest = null;
                if (!closing && RateSource == FxRates.Online)
                {
                    Save();
                    PaintExchange();
                    if (page == 4 && !mini)
                        UpdateSettingsStatus();
                    else
                        Render();
                }
            }
        }
    }

    FrameworkElement ExchangeSection()
    {
        if (cardRate <= 0)
            cardRate = tariff.UsdCny;
        fxSources = Switcher(new[] { T("价格表", "Rate card"), T("手动", "Manual"), T("联网", "Online") },
            RateSource, ChangeFxSource);
        fxSources.HorizontalAlignment = HorizontalAlignment.Right;
        fxValue = Txt("", 19, Purple, true);
        fxInfo = PrefNote("");
        fxRefresh = ActionButton(T("立即更新", "Refresh now"), () => _ = RefreshFx(), "refresh");
        fxEditor = AmountRow(true);
        var head = PrefHeading(T("汇率来源", "Exchange rate"), "dollar", fxSources);
        var row = Col("* a", Stack(fxValue, Pad(fxInfo, 0, 7, 12)), Mid(fxRefresh));
        var section = Stack(head, Pad(row, 0, 14), fxEditor);
        PaintExchange();
        return PanelCard(section, 19);
    }

    void PaintExchange()
    {
        if (fxSources == null || fxValue == null || fxInfo == null || fxEditor == null || fxRefresh == null)
            return;
        var mode = RateSource;
        SetOption(fxSources, mode);
        fxDisplayed = tariff.UsdCny;
        fxValue.Text = "1 USD  =  " + fxDisplayed.ToString("0.0000", US) + " CNY";
        fxRefresh.Visibility = mode == FxRates.Online ? Visibility.Visible : Visibility.Collapsed;
        fxRefresh.IsEnabled = fxRequest == null;
        fxEditor.Visibility = mode == FxRates.Manual ? Visibility.Visible : Visibility.Collapsed;
        if (fxEditor is FrameworkElement editor)
            editor.Margin = Sp(0, 15);
        fxInfo.Foreground = B(Sub);
        if (mode == FxRates.Card)
        {
            fxInfo.Text = T("使用本地价格表。选「联网」后，每天向欧洲央行查询一次公开参考汇率。",
                "Uses the local rate card. Online mode checks the ECB reference rate once a day.");
            return;
        }
        if (mode == FxRates.Manual)
        {
            fxInfo.Text = T("只调整人民币折算。切换来源会保留上次保存的手动汇率。",
                "Only CNY estimates change. Your saved manual rate is retained across sources.");
            return;
        }
        if (IsSample)
        {
            fxInfo.Text = T("演示汇率 · 使用模拟数据，不发送网络请求。", "Demo rate · Simulated locally. No network request.");
            return;
        }
        string info = T("欧洲央行 · 每日一次", "ECB · Daily");
        if (prefs.FxChecked > 0 && prefs.FxChecked <= Now + 86400 && prefs.FxDate != default)
        {
            info += T(" · 数据日 ", " · As of ") + prefs.FxDate.ToString("yyyy-MM-dd", US) +
                T(" · 更新 ", " · Fetched ") + DateLabel(prefs.FxChecked);
        }
        if (fxRequest != null)
            info += T("\n正在获取最新参考汇率…", "\nFetching the latest reference rate…");
        else if (prefs.FxFailed)
        {
            fxInfo.Foreground = B(Warm);
            info += FxRates.Sane(prefs.FxCached)
                ? T("\n更新失败，沿用缓存汇率。", "\nUpdate failed. Using the cached rate.")
                : T("\n更新失败，保留原汇率。", "\nUpdate failed. Keeping the previous rate.");
        }
        fxInfo.Text = info;
    }
}
