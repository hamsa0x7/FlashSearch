using System.Globalization;
using System.Text.RegularExpressions;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Offline unit, data-size, temperature, currency, and timezone converter search provider.
/// Examples: "256 mb to gib", "100 km in mi", "72 f to c", "150 usd to eur", "3pm est to ist".
/// </summary>
public sealed partial class UnitConverterSearchProvider : ISearchProviderPlugin
{
    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.search.converter",
        Name: "Unit & Currency Converter",
        Version: "1.0.0",
        Description: "Converts length, weight, data sizes, temperatures, currencies, and timezones inline.",
        Category: PluginCategory.SearchProvider);

    [GeneratedRegex(@"^\s*(?<val>-?\d+(?:\.\d+)?)\s*(?<from>[a-zA-Z°]+)\s+(?:to|in)\s+(?<to>[a-zA-Z°]+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex UnitPattern();

    [GeneratedRegex(@"^\s*(?<hour>\d{1,2})(?::(?<min>\d{2}))?\s*(?<ampm>am|pm)?\s*(?<from>[a-zA-Z]{2,5})\s+(?:to|in)\s+(?<to>[a-zA-Z]{2,5})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TimezonePattern();

    private static readonly Dictionary<string, (string Group, double FactorToBase)> LinearUnits = new(StringComparer.OrdinalIgnoreCase)
    {
        // Length (base: meter)
        ["mm"] = ("len", 0.001), ["cm"] = ("len", 0.01), ["m"] = ("len", 1.0), ["km"] = ("len", 1000.0),
        ["in"] = ("len", 0.0254), ["ft"] = ("len", 0.3048), ["yd"] = ("len", 0.9144), ["mi"] = ("len", 1609.344),
        // Weight (base: gram)
        ["mg"] = ("mass", 0.001), ["g"] = ("mass", 1.0), ["kg"] = ("mass", 1000.0),
        ["oz"] = ("mass", 28.349523125), ["lb"] = ("mass", 453.59237), ["lbs"] = ("mass", 453.59237),
        // Data (base: byte)
        ["b"] = ("data", 1.0), ["kb"] = ("data", 1000.0), ["mb"] = ("data", 1e6), ["gb"] = ("data", 1e9), ["tb"] = ("data", 1e12),
        ["kib"] = ("data", 1024.0), ["mib"] = ("data", 1024.0 * 1024), ["gib"] = ("data", 1024.0 * 1024 * 1024), ["tib"] = ("data", 1024.0 * 1024 * 1024 * 1024),
        // Approximate offline currency reference rates (base: USD)
        ["usd"] = ("fx", 1.0), ["eur"] = ("fx", 1.08), ["gbp"] = ("fx", 1.27),
        ["inr"] = ("fx", 0.012), ["jpy"] = ("fx", 0.0066), ["cad"] = ("fx", 0.72), ["aud"] = ("fx", 0.65)
    };

    private static readonly Dictionary<string, double> TimezoneOffsetsHours = new(StringComparer.OrdinalIgnoreCase)
    {
        ["utc"] = 0, ["gmt"] = 0,
        ["est"] = -5, ["edt"] = -4, ["cst"] = -6, ["cdt"] = -5, ["mst"] = -7, ["pst"] = -8, ["pdt"] = -7,
        ["cet"] = 1, ["cest"] = 2, ["ist"] = 5.5, ["jst"] = 9, ["aest"] = 10
    };

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        var item = TryConvert(query.RawQuery);
        IReadOnlyList<SearchResultItem> result = item is null ? Array.Empty<SearchResultItem>() : [item];
        return Task.FromResult(result);
    }

    public static SearchResultItem? TryConvert(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return null;
        }

        var unitMatch = UnitPattern().Match(rawQuery);
        if (unitMatch.Success &&
            double.TryParse(unitMatch.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
        {
            var from = unitMatch.Groups["from"].Value.Trim('°');
            var to = unitMatch.Groups["to"].Value.Trim('°');

            if (TryConvertTemperature(val, from, to, out var tempResult))
            {
                return BuildItem($"{tempResult:0.##} °{to.ToUpperInvariant()}", $"{val:0.##} °{from.ToUpperInvariant()} = {tempResult:0.##} °{to.ToUpperInvariant()}", "CONV");
            }

            if (LinearUnits.TryGetValue(from, out var fromUnit) &&
                LinearUnits.TryGetValue(to, out var toUnit) &&
                fromUnit.Group == toUnit.Group)
            {
                var converted = val * fromUnit.FactorToBase / toUnit.FactorToBase;
                var suffix = fromUnit.Group == "fx" ? " (approx)" : string.Empty;
                var formatted = converted is >= 1000 or <= 0.01 and not 0
                    ? converted.ToString("G6", CultureInfo.InvariantCulture)
                    : converted.ToString("0.####", CultureInfo.InvariantCulture);
                return BuildItem(
                    $"{formatted} {to.ToUpperInvariant()}{suffix}",
                    $"{val.ToString("0.####", CultureInfo.InvariantCulture)} {from.ToUpperInvariant()} = {formatted} {to.ToUpperInvariant()}{suffix}",
                    "CONV");
            }
        }

        var tzMatch = TimezonePattern().Match(rawQuery);
        if (tzMatch.Success &&
            int.TryParse(tzMatch.Groups["hour"].Value, out var hour))
        {
            var min = tzMatch.Groups["min"].Success ? int.Parse(tzMatch.Groups["min"].Value, CultureInfo.InvariantCulture) : 0;
            var ampm = tzMatch.Groups["ampm"].Value;
            var fromTz = tzMatch.Groups["from"].Value;
            var toTz = tzMatch.Groups["to"].Value;

            if (TimezoneOffsetsHours.TryGetValue(fromTz, out var fromOffset) &&
                TimezoneOffsetsHours.TryGetValue(toTz, out var toOffset) &&
                hour is >= 0 and <= 23 && min is >= 0 and <= 59)
            {
                if (string.Equals(ampm, "pm", StringComparison.OrdinalIgnoreCase) && hour < 12) hour += 12;
                if (string.Equals(ampm, "am", StringComparison.OrdinalIgnoreCase) && hour == 12) hour = 0;

                var totalMinutes = hour * 60 + min + (int)Math.Round((toOffset - fromOffset) * 60);
                var dayDelta = 0;
                while (totalMinutes < 0) { totalMinutes += 1440; dayDelta--; }
                while (totalMinutes >= 1440) { totalMinutes -= 1440; dayDelta++; }

                var outTime = new TimeOnly(totalMinutes / 60, totalMinutes % 60);
                var dayTag = dayDelta switch { > 0 => " (+1d)", < 0 => " (-1d)", _ => string.Empty };
                return BuildItem(
                    $"{outTime:HH:mm} {toTz.ToUpperInvariant()}{dayTag}",
                    $"Timezone: {hour:00}:{min:00} {fromTz.ToUpperInvariant()} = {outTime:HH:mm} {toTz.ToUpperInvariant()}{dayTag}",
                    "TIME");
            }
        }

        return null;
    }

    private static bool TryConvertTemperature(double val, string from, string to, out double result)
    {
        result = 0;
        var f = from.ToUpperInvariant();
        var t = to.ToUpperInvariant();
        if (f is not ("C" or "F" or "K") || t is not ("C" or "F" or "K"))
        {
            return false;
        }

        var celsius = f switch
        {
            "F" => (val - 32.0) * 5.0 / 9.0,
            "K" => val - 273.15,
            _ => val
        };

        result = t switch
        {
            "F" => celsius * 9.0 / 5.0 + 32.0,
            "K" => celsius + 273.15,
            _ => celsius
        };
        return true;
    }

    private static SearchResultItem BuildItem(string name, string detail, string badge) => new()
    {
        Name = name,
        FullPath = detail,
        Category = FileCategory.Other,
        BadgeText = badge,
        BadgeBrush = "#0EA5E9"
    };
}
