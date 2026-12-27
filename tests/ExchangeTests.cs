using System;
using System.IO;
using System.Text;
using System.Xml;

namespace UsageDesk;

internal static class ExchangeTests
{
    public static void Run()
    {
        static void Check(bool valid, string test)
        {
            if (!valid)
                throw new InvalidDataException("Exchange rate: " + test);
        }
        var today = new DateOnly(2026, 11, 3);
        FxQuote Quote(string data)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(data));
            return FxRates.Parse(stream, today);
        }
        void Reject(string xml, string test)
        {
            try
            {
                Quote(xml);
            }
            catch (Exception e) when (e is InvalidDataException or XmlException) { return; }
            Check(false, test);
        }
        const string valid = """
            <gesmes:Envelope xmlns:gesmes="http://www.gesmes.org/xml/2002-08-01"
                xmlns="http://www.ecb.int/vocabulary/2002-08-01/eurofxref">
              <Cube><Cube time="2026-11-02">
                <Cube currency="CNY" rate="7.8000"/>
                <Cube currency="EUR" rate="1"/>
                <Cube currency="USD" rate="1.1000"/>
              </Cube></Cube>
            </gesmes:Envelope>
            """;
        var quote = Quote(valid);
        Check(quote.CnyPerUsd == 7.0909m && quote.Date == today.AddDays(-1), "same-day cross rate");
        Reject(valid.Replace("1.1000", "0"), "zero denominator");
        Reject(valid.Replace("7.8000", "-6.00"), "negative rate");
        Reject(valid.Replace("7.8000", "92.00"), "implausible cross rate");
        Reject(valid.Replace("1.1000", "1,10"), "ambiguous numeric format");
        Reject(valid.Replace("EUR", "USD"), "duplicate USD");
        Reject(valid.Replace("CNY", "JPY"), "missing CNY");
        Reject(valid.Replace("2026-11-02", "2026-09-12"), "stale observation");
        Reject(valid.Replace("2026-11-02", "2026-11-04"), "future observation");
        Reject("<!DOCTYPE test [<!ENTITY x 'invalid'>]>" + valid, "prohibited DTD");
        Reject(new string(' ', 70000) + valid, "overlong XML");
        Check(FxRates.Mode(-1, 0) == FxRates.Card && FxRates.Mode(-1, 7) == FxRates.Manual, "legacy manual rate");
        Check(FxRates.Pick(FxRates.Online, 6.8m, 7.1m, 6.9m, 7.2m) == 6.9m, "cached rate");
        Check(FxRates.Pick(FxRates.Online, 6.8m, 7.1m, 0m, 7.2m) == 7.2m, "prior rate on first failure");
        Check(FxRates.Pick(FxRates.Manual, 6.8m, 7.1m, 6.9m, 7.2m) == 7.1m, "manual preference");
        Check(FxRates.Pick(FxRates.Card, 6.8m, 7.1m, 6.9m, 7.2m) == 6.8m, "local card");
        Check(!FxRates.Due(FxRates.Card, false, true, default, today), "online disabled by default");
        Check(!FxRates.Due(FxRates.Online, true, true, default, today), "offline demo");
        Check(!FxRates.Due(FxRates.Online, false, false, default, today), "consent");
        Check(!FxRates.Due(FxRates.Online, false, true, today, today), "no duplicate daily request");
        Check(FxRates.Due(FxRates.Online, false, true, today.AddDays(-1), today), "daily refresh");
    }
}
