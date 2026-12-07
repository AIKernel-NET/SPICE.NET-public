using System.Globalization;
using System.Text;

namespace SpiceNet.Core;

public enum UtcDisplay { Calendar, DayOfYear, IsoCalendar, IsoDayOfYear, JulianDate }
public enum UtcFormatError { InvalidFormat, InvalidPrecision, InvalidPicture }
public sealed record UtcFormatResult(string? Text, UtcFormatError? Error = null, TimeConversionError? ConversionError = null);

/// <summary>Meridian Gregorian UTC formatting of exact TDB coordinates, using the caller's LSK and coverage.</summary>
public static class UtcFormatting
{
    public const string AlgorithmVersion = "meridian-utc-format/2";
    internal const string Version1 = "meridian-utc-format/1";
    private const long PerSecond = 1_000_000_000_000;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static UtcFormatResult Format(TimeValue? et, LeapSecondsKernel? kernel, UtcDisplay format, int precision) =>
        Format(et, kernel, format, precision, legacy: false);

    internal static UtcFormatResult Format(TimeValue? et, LeapSecondsKernel? kernel, UtcDisplay format, int precision, bool legacy)
    {
        if (!Enum.IsDefined(format)) return new(null, UtcFormatError.InvalidFormat);
        if (precision is < 0 or > 12) return new(null, UtcFormatError.InvalidPrecision);
        var conversion = ToUtc(et, kernel);
        if (conversion.Error is { } error) return new(null, ConversionError: error);
        var utc = conversion.Value!.Utc!;
        if (format == UtcDisplay.JulianDate)
        {
            decimal seconds = !legacy && utc.Second == 60 ? 86400m : SecondOfDay(utc) + Fraction(utc) / (decimal)PerSecond;
            decimal jd = utc.Date.DayNumber + 1721425.5m + seconds / 86400m;
            return new("JD " + decimal.Round(jd, precision, MidpointRounding.AwayFromZero).ToString("F" + precision, Inv));
        }
        var rounded = Round(utc, precision, kernel!);
        if (rounded == null) return new(null, ConversionError: TimeConversionError.OutsideCoverage);
        var date = rounded.Date;
        string prefix = format switch
        {
            UtcDisplay.Calendar => date.ToString("yyyy MMM dd ", Inv).ToUpperInvariant(),
            UtcDisplay.DayOfYear => FormattableString.Invariant($"{date.Year:D4}-{date.DayOfYear:D3} // "),
            UtcDisplay.IsoCalendar => date.ToString("yyyy-MM-dd'T'", Inv),
            _ => FormattableString.Invariant($"{date.Year:D4}-{date.DayOfYear:D3}T")
        };
        return new(prefix + FormattableString.Invariant($"{rounded.Hour:D2}:{rounded.Minute:D2}:{rounded.Second:D2}") + Digits(rounded, precision));
    }

    private static TimeConversionResult ToUtc(TimeValue? et, LeapSecondsKernel? kernel) => et?.Scale == TimeScale.Tdb
        ? TimeConverter.Convert(et, TimeScale.Utc, kernel) : TimeConversionResult.Failure(TimeConversionError.InvalidInput);
    private static long Fraction(UtcLabel utc) => (long)utc.Nanosecond * 1000 + utc.PicosecondRemainder;
    private static int SecondOfDay(UtcLabel utc) => utc.Hour * 3600 + utc.Minute * 60 + utc.Second;
    private static string Digits(UtcLabel utc, int precision) => precision == 0 ? "" : "." + Fraction(utc).ToString("D12", Inv)[..precision];

    private static UtcLabel? Round(UtcLabel utc, int precision, LeapSecondsKernel kernel)
    {
        long quantum = 1;
        for (int i = precision; i < 12; i++) quantum *= 10;
        long fraction = (Fraction(utc) + quantum / 2) / quantum * quantum;
        if (fraction < PerSecond) return utc with { Nanosecond = (int)(fraction / 1000), PicosecondRemainder = (int)(fraction % 1000) };
        int second = SecondOfDay(utc) + 1;
        if (!kernel.TryGetDeltaAtEndOfDay(utc.Date, out int leap)) return null;
        if (second == 86400 + leap)
        {
            if (utc.Date == DateOnly.MaxValue || !kernel.Covers(utc.Date.AddDays(1))) return null;
            return new(utc.Date.AddDays(1), 0, 0, 0);
        }
        return second == 86400 ? new(utc.Date, 23, 59, 60) : new(utc.Date, second / 3600, second / 60 % 60, second % 60);
    }

    private static readonly string[] Markers = ["WEEKDAY","Weekday","weekday","MONTH","Month","month","YYYY","DOY",
        "MON","Mon","mon","Wkd","WKD","wkd","YR","MM","DD","HR","MN","SC"];

    /// <summary>UTC Gregorian picture. SC may have 1–12 fractional digits. ::TRNC is the default.
    /// ::RND rounds at the finest displayed second. Single quotes delimit literal text.</summary>
    public static UtcFormatResult Picture(TimeValue? et, LeapSecondsKernel? kernel, string? picture) =>
        Picture(et, kernel, picture, legacy: false);

    internal static UtcFormatResult Picture(TimeValue? et, LeapSecondsKernel? kernel, string? picture, bool legacy)
    {
        if (string.IsNullOrWhiteSpace(picture)) return new(null, UtcFormatError.InvalidPicture);
        var parts = new List<(string Token, bool Literal, int Digits)>();
        int significantParts = 0;
        int finest = -1;
        bool round = false, sawToken = false;
        for (int i = 0; i < picture.Length;)
        {
            if (picture[i] == '\'')
            {
                int end = picture.IndexOf('\'', i + 1);
                if (end < 0) return new(null, UtcFormatError.InvalidPicture);
                if (end > i + 1)
                {
                    parts.Add((picture[(i + 1)..end], true, 0));
                    significantParts = parts.Count;
                }
                i = end + 1;
                continue;
            }
            if (picture.AsSpan(i).StartsWith("::", StringComparison.Ordinal))
            {
                int end = i + 2;
                while (end < picture.Length && !char.IsWhiteSpace(picture[end]) && picture[end] != ':') end++;
                switch (picture[i..end])
                {
                    case "::RND": round = true; break;
                    case "::TRNC": round = false; break;
                    case "::UTC": case "::GCAL": break;
                    default: return new(null, UtcFormatError.InvalidPicture);
                }
                i = end; continue;
            }
            string? marker = null;
            foreach (var candidate in Markers)
                if (picture.AsSpan(i).StartsWith(candidate, StringComparison.Ordinal)) { marker = candidate; break; }
            if (marker == null)
            {
                char c = picture[i++];
                if (c == '#' || char.IsLetter(c) && c is not ('T' or 'Z')) return new(null, UtcFormatError.InvalidPicture);
                parts.Add((c.ToString(), true, 0));
                if (!char.IsWhiteSpace(c)) significantParts = parts.Count;
                continue;
            }
            sawToken = true;
            i += marker.Length;
            int digits = 0;
            if (i + 1 < picture.Length && picture[i] == '.' && picture[i + 1] == '#')
            {
                i++;
                while (i < picture.Length && picture[i] == '#') { digits++; i++; }
                if (digits > 12 || marker != "SC") return new(null, UtcFormatError.InvalidPicture);
            }
            if (marker == "SC") finest = Math.Max(finest, digits);
            parts.Add((marker, false, digits));
            significantParts = parts.Count;
        }
        if (!sawToken || round && finest < 0) return new(null, UtcFormatError.InvalidPicture);
        var conversion = ToUtc(et, kernel);
        if (conversion.Error is { } error) return new(null, ConversionError: error);
        var utc = conversion.Value!.Utc!;
        if (round)
        {
            var rounded = Round(utc, finest, kernel!);
            if (rounded == null) return new(null, ConversionError: TimeConversionError.OutsideCoverage);
            utc = rounded;
        }
        var output = new StringBuilder();
        for (int i = 0; i < significantParts; i++)
        {
            var p = parts[i];
            output.Append(p.Literal ? p.Token : Render(utc, p.Token, p.Digits));
        }
        string text = output.ToString();
        return new(legacy ? text.TrimEnd() : text);
    }

    private static string Render(UtcLabel u, string marker, int digits)
    {
        string value = marker.ToUpperInvariant() switch
        {
            "YYYY" => u.Date.ToString("yyyy", Inv),
            "YR" => u.Date.ToString("yy", Inv),
            "MM" => u.Date.ToString("MM", Inv),
            "DD" => u.Date.ToString("dd", Inv),
            "DOY" => u.Date.DayOfYear.ToString("D3", Inv),
            "MON" => u.Date.ToString("MMM", Inv),
            "MONTH" => u.Date.ToString("MMMM", Inv),
            "WKD" => u.Date.ToString("ddd", Inv),
            "WEEKDAY" => u.Date.ToString("dddd", Inv),
            "HR" => u.Hour.ToString("D2", Inv),
            "MN" => u.Minute.ToString("D2", Inv),
            "SC" => u.Second.ToString("D2", Inv) + Digits(u, digits),
            _ => throw new InvalidOperationException()
        };
        if (marker == marker.ToUpperInvariant()) return value.ToUpperInvariant();
        return char.IsLower(marker[0]) ? value.ToLowerInvariant() : value;
    }
}
