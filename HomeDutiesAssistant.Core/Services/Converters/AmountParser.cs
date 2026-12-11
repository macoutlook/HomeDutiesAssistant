using System.Globalization;
using System.Text.Json;

namespace HomeDutiesAssistant.Services.Converters;

// Turns the LLM's "amount" into a decimal. A JSON number is taken as is; a string
// ("1 517,11", "1,517.11") is read in the number format of the bill's currency,
// because the decimal separator depends on it. Unparseable → null.
internal static class AmountParser
{
    // Currencies used in several countries with different number formats.
    private static readonly Dictionary<string, string> PreferredCultures = new(StringComparer.OrdinalIgnoreCase)
    {
        ["EUR"] = "de-DE",
        ["USD"] = "en-US",
        ["GBP"] = "en-GB",
        ["CHF"] = "de-CH",
        ["PLN"] = "pl-PL",
    };

    private static readonly CultureInfo DefaultCulture = CultureInfo.GetCultureInfo("pl-PL");

    // Built once, then only read.
    private static readonly IReadOnlyDictionary<string, CultureInfo> CultureByCurrency = BuildCultureMap();

    public static decimal? Parse(JsonElement amount, string? currency) => amount.ValueKind switch
    {
        JsonValueKind.Number => amount.TryGetDecimal(out var number) ? number : null,
        JsonValueKind.String => Parse(amount.GetString(), currency),
        _ => null,
    };

    private static decimal? Parse(string? amount, string? currency)
    {
        if (string.IsNullOrWhiteSpace(amount))
            return null;

        // No or unknown currency → Polish format (the app's bills are Polish by default).
        CultureInfo culture =
            currency is not null && CultureByCurrency.TryGetValue(currency.Trim(), out var fetchedCulture)
                ? fetchedCulture
                : DefaultCulture;
        var format = culture.NumberFormat;

        // Keep only digits, separators and sign: drops currency symbols/codes the model
        // copies from the bill ("$", "zł", "€", "PLN") and spaces (incl. non-breaking ones).
        // Then drop the culture's group separator and treat the other separator as decimal.
        var normalized = string.Concat(amount.Where(c => char.IsAsciiDigit(c) || c is '.' or ',' or '-'));
        if (!string.IsNullOrWhiteSpace(format.NumberGroupSeparator))
            normalized = normalized.Replace(format.NumberGroupSeparator, "");
        var otherSeparator = format.NumberDecimalSeparator == "," ? "." : ",";
        normalized = normalized.Replace(otherSeparator, format.NumberDecimalSeparator);

        return decimal.TryParse(normalized, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            culture, out var value)
            ? value
            : null;
    }

    // ISO 4217 code → a culture using that currency. Prefers PreferredCultures, then a
    // country whose code starts the currency code (SEK → SE), then the shortest name.
    private static Dictionary<string, CultureInfo> BuildCultureMap()
    {
        var byCurrency = new Dictionary<string, CultureInfo>(StringComparer.OrdinalIgnoreCase);

        var candidates = CultureInfo.GetCultures(CultureTypes.SpecificCultures)
            .Select(c => (Culture: c, Region: TryGetRegion(c)))
            .Where(x => x.Region is not null)
            .GroupBy(x => x.Region!.ISOCurrencySymbol, StringComparer.OrdinalIgnoreCase);

        foreach (var group in candidates)
        {
            var best = group
                .OrderByDescending(x =>
                    group.Key.StartsWith(x.Region!.TwoLetterISORegionName, StringComparison.OrdinalIgnoreCase))
                .ThenBy(x => x.Culture.Name.Length)
                .ThenBy(x => x.Culture.Name, StringComparer.Ordinal)
                .First();
            byCurrency[group.Key] = best.Culture;
        }

        foreach (var (code, name) in PreferredCultures)
            byCurrency[code] = CultureInfo.GetCultureInfo(name);

        return byCurrency;
    }

    private static RegionInfo? TryGetRegion(CultureInfo culture)
    {
        try
        {
            return new RegionInfo(culture.Name);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}