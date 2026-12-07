using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace SpiceNet.Core;

public sealed record EarthOrientationPin([property: JsonRequired] string Id, [property: JsonRequired] string Version,
    [property: JsonRequired] string Source, [property: JsonRequired] string Sha256,
    [property: JsonRequired] DateOnly FirstMidnightUtc, [property: JsonRequired] DateOnly LastMidnightUtc);

public enum EarthOrientationLoadError
{
    Success, InvalidMetadata, InvalidDigest, ResourceLimit, HashMismatch, InvalidContent, MissingObservations
}

public readonly record struct EarthOrientationValues(double XpArcseconds, double YpArcseconds, double Ut1MinusUtcSeconds);

/// <summary>Pinned IERS finals2000A Bulletin A observed daily values, including both UTC midnight endpoints.</summary>
public sealed class EarthOrientationSeries
{
    private static readonly DateOnly MjdZero = new(1858, 11, 17);
    private readonly EarthOrientationValues[] rows;
    private sealed record Compatibility(string? Error);
    private readonly ConditionalWeakTable<LeapSecondsKernel, Compatibility> compatibility = new();
    public EarthOrientationPin Pin { get; }
    private EarthOrientationSeries(EarthOrientationPin pin, EarthOrientationValues[] rows) => (Pin, this.rows) = (pin, rows);

    public static EarthOrientationLoadError Load(string id, string version, Uri source, string expectedSha256,
        DateOnly firstMidnightUtc, DateOnly lastMidnightUtc, ReadOnlySpan<byte> bytes,
        out EarthOrientationSeries? series, int maxContentBytes = 8 * 1024 * 1024)
    {
        series = null;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version) || source is not { IsAbsoluteUri: true } ||
            firstMidnightUtc < new DateOnly(1972, 1, 1) || lastMidnightUtc < firstMidnightUtc || maxContentBytes <= 0)
            return EarthOrientationLoadError.InvalidMetadata;
        if (expectedSha256 is not { Length: 64 } || !expectedSha256.All(char.IsAsciiHexDigit))
            return EarthOrientationLoadError.InvalidDigest;
        if (bytes.Length > maxContentBytes) return EarthOrientationLoadError.ResourceLimit;
        byte[] copy = bytes.ToArray();
        string digest = Convert.ToHexString(SHA256.HashData(copy));
        if (!string.Equals(expectedSha256, digest, StringComparison.OrdinalIgnoreCase)) return EarthOrientationLoadError.HashMismatch;
        if (!Ascii.IsValid(copy)) return EarthOrientationLoadError.InvalidContent;

        var rows = new List<EarthOrientationValues>();
        using var reader = new StringReader(Encoding.ASCII.GetString(copy));
        while (reader.ReadLine() is { } line)
        {
            if (!TryReadDate(line, out var day)) return EarthOrientationLoadError.InvalidContent;
            if (day < firstMidnightUtc || day > lastMidnightUtc) continue;
            if (day.DayNumber != firstMidnightUtc.DayNumber + rows.Count)
                return EarthOrientationLoadError.MissingObservations;
            if (line.Length < 68 || line[16] != 'I' || line[57] != 'I')
                return EarthOrientationLoadError.MissingObservations;
            if (!ReadDecimal(line.AsSpan(18, 9), out double x) || !ReadDecimal(line.AsSpan(37, 9), out double y) ||
                !ReadDecimal(line.AsSpan(58, 10), out double dut1) || Math.Abs(dut1) > 0.9)
                return EarthOrientationLoadError.InvalidContent;
            rows.Add(new(x, y, dut1));
        }
        if (rows.Count != lastMidnightUtc.DayNumber - firstMidnightUtc.DayNumber + 1)
            return EarthOrientationLoadError.MissingObservations;
        series = new(new(id, version, source.OriginalString, digest, firstMidnightUtc, lastMidnightUtc), rows.ToArray());
        return EarthOrientationLoadError.Success;
    }

    private static bool TryReadDate(string line, out DateOnly day)
    {
        day = default;
        if (line.Length < 15 || !ReadDecimal(line.AsSpan(7, 8), out double mjd) || mjd != Math.Truncate(mjd) ||
            mjd is < 0 or > 99999) return false;
        day = MjdZero.AddDays((int)mjd);
        const NumberStyles style = NumberStyles.AllowLeadingWhite;
        var culture = CultureInfo.InvariantCulture;
        return int.TryParse(line.AsSpan(0, 2), style, culture, out int yy) && yy == day.Year % 100 &&
            int.TryParse(line.AsSpan(2, 2), style, culture, out int month) && month == day.Month &&
            int.TryParse(line.AsSpan(4, 2), style, culture, out int date) && date == day.Day;
    }

    private static bool ReadDecimal(ReadOnlySpan<char> field, out double value) =>
        double.TryParse(field.Trim(' '), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    internal string? CheckSet(UtcLabel utc, LeapSecondsKernel lsk, out bool outsideCoverage)
    {
        bool midnight = utc.Hour == 0 && utc.Minute == 0 && utc.Second == 0 && utc.Nanosecond == 0 &&
            utc.PicosecondRemainder == 0;
        outsideCoverage = utc.Date < Pin.FirstMidnightUtc || utc.Date > Pin.LastMidnightUtc ||
            (utc.Date == Pin.LastMidnightUtc && !midnight);
        if (outsideCoverage) return FormattableString.Invariant(
            $"EOP {Pin.Id}/{Pin.Version} covers [{Pin.FirstMidnightUtc:yyyy-MM-dd}, {Pin.LastMidnightUtc:yyyy-MM-dd}] UTC midnight");
        return compatibility.GetValue(lsk, CheckLeaps).Error;
    }

    private Compatibility CheckLeaps(LeapSecondsKernel lsk)
    {
        // Independent daily DUT1 endpoints reveal the integer UTC step when the residual is strictly < 0.5 s.
        int first = Math.Max(Pin.FirstMidnightUtc.DayNumber, lsk.ValidFromUtc.DayNumber);
        int last = Math.Min(Pin.LastMidnightUtc.DayNumber - 1, lsk.ValidThroughUtc.DayNumber);
        for (int n = first; n <= last; n++)
        {
            DateOnly day = DateOnly.FromDayNumber(n);
            if (!lsk.TryGetDeltaAtEndOfDay(day, out int leap))
                return new(FormattableString.Invariant(
                    $"LSK {lsk.Id}/{lsk.Version} [{lsk.ValidFromUtc:yyyy-MM-dd}, {lsk.ValidThroughUtc:yyyy-MM-dd}] cannot resolve {day:yyyy-MM-dd} UTC in EOP {Pin.Id}/{Pin.Version} [{Pin.FirstMidnightUtc:yyyy-MM-dd}, {Pin.LastMidnightUtc:yyyy-MM-dd}]"));
            int i = n - Pin.FirstMidnightUtc.DayNumber;
            double observed = rows[i + 1].Ut1MinusUtcSeconds - rows[i].Ut1MinusUtcSeconds;
            if (Math.Abs(observed - leap) >= 0.5)
                return new(FormattableString.Invariant(
                    $"LSK {lsk.Id}/{lsk.Version} [{lsk.ValidFromUtc:yyyy-MM-dd}, {lsk.ValidThroughUtc:yyyy-MM-dd}] and EOP {Pin.Id}/{Pin.Version} [{Pin.FirstMidnightUtc:yyyy-MM-dd}, {Pin.LastMidnightUtc:yyyy-MM-dd}] disagree on {day:yyyy-MM-dd} UTC: leap={leap} s, daily DUT1 change={observed:R} s"));
        }
        return new(null);
    }

    // The caller validates the UTC label and obtains the leap from the pinned LSK first.
    internal bool TryInterpolate(DateOnly day, double elapsed, int leap, out EarthOrientationValues values)
    {
        values = default;
        int index = day.DayNumber - Pin.FirstMidnightUtc.DayNumber;
        if (index < 0 || index >= rows.Length) return false;
        var a = rows[index];
        if (elapsed == 0) { values = a; return true; }
        if (index + 1 >= rows.Length) return false;
        var b = rows[index + 1];
        double w = elapsed / (86_400 + leap);
        // Remove the UTC step from the difference of DUT1 endpoints before interpolation.
        values = new(a.XpArcseconds + w * (b.XpArcseconds - a.XpArcseconds),
            a.YpArcseconds + w * (b.YpArcseconds - a.YpArcseconds),
            a.Ut1MinusUtcSeconds + w * ((b.Ut1MinusUtcSeconds - a.Ut1MinusUtcSeconds) - leap));
        return true;
    }
}
