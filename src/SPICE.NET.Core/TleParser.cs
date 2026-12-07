using System.Globalization;
using System.Text.RegularExpressions;

namespace SpiceNet.Core;

/// <summary>Mean elements in the native TLE units. The two derivatives retain the published /2 and /6 factors.</summary>
public sealed record TleElements(string? Name, string SatelliteNumber, int EpochYear, double EpochDay,
    DateTimeOffset EpochUtc, double MeanMotionFirstDerivative, double MeanMotionSecondDerivative, double BStar,
    double InclinationDegrees, double RightAscensionDegrees, double Eccentricity,
    double ArgumentOfPerigeeDegrees, double MeanAnomalyDegrees, double MeanMotionRevolutionsPerDay);

public sealed record TleParseResult(TleElements? Elements, string? Error);

public static class TleParser
{
    // Keep column widths significant. Blanks may pad an integer catalog number or integer part of an angle.
    private const string Satellite = @"(?:[A-HJ-NP-Z][0-9]{4}|[ ]*[0-9]+)";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static TleParseResult Parse(string? text)
    {
        if (text is null || text.Length > 1024) return new(null, "InvalidTleLength");
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        if (lines.Length is not (2 or 3)) return new(null, "InvalidTleLineCount");
        string? name = lines.Length == 3 ? lines[0] : null;
        if (name is not null && (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)))
            return new(null, "InvalidTleName");
        string a = lines[^2], b = lines[^1];
        if (a.Length != 69 || b.Length != 69) return new(null, "InvalidTleLength");
        if (!a.StartsWith("1 ", StringComparison.Ordinal) || !b.StartsWith("2 ", StringComparison.Ordinal))
            return new(null, "InvalidTleLineNumber");
        if (!Checksum(a)) return new(null, "TleLine1ChecksumMismatch");
        if (!Checksum(b)) return new(null, "TleLine2ChecksumMismatch");
        if (!Fits(a.Substring(2, 5), Satellite) || !Fits(b.Substring(2, 5), Satellite))
            return new(null, "InvalidTleSatelliteNumber");
        string satellite = a.Substring(2, 5).Replace(' ', '0');
        if (satellite != b.Substring(2, 5).Replace(' ', '0')) return new(null, "TleSatelliteMismatch");
        if (a[7] is not ('U' or 'C' or 'S') ||
            !Fits(a.Substring(9, 8), @"(?: {8}|[0-9]{5}[A-Z0-9 ]{3})") ||
            !Fits(a.Substring(64, 4), @" *[0-9]+") ||
            !Fits(b.Substring(63, 5), @" *[0-9]+") ||
            new[] {8, 17, 32, 43, 52, 61, 63}.Any(i => a[i] != ' ') ||
            new[] {7, 16, 25, 33, 42, 51}.Any(i => b[i] != ' '))
            return new(null, "InvalidTleFormat");
        if (a[62] is not (' ' or '0' or '2' or '3')) return new(null, "UnsupportedTleEphemeris");
        if (!Fits(a.Substring(18, 14), @"[0-9]{5}\.[0-9]{8}")) return new(null, "InvalidTleEpoch");
        int year = int.Parse(a.AsSpan(18, 2), Invariant);
        year += year >= 57 ? 1900 : 2000;
        // Kelso's TLE epoch convention includes day 000 (December 31 of the preceding year).
        int day = int.Parse(a.AsSpan(20, 3), Invariant);
        if (day > (DateTime.IsLeapYear(year) ? 366 : 365)) return new(null, "InvalidTleEpoch");
        int fraction = int.Parse(a.AsSpan(24, 8), Invariant);
        var epoch = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero)
            .AddDays(day - 1).AddTicks(fraction * (TimeSpan.TicksPerDay / 100_000_000));

        if (!Fits(a.Substring(33, 10), @"[ +\-]\.[0-9]{8}") ||
            !ImpliedExponent(a.Substring(44, 8), out double second) ||
            !ImpliedExponent(a.Substring(53, 8), out double bstar))
            return new(null, "InvalidTleDerivative");
        if (!Angle(b.Substring(8, 8), out double inclination) || inclination > 180)
            return new(null, "InvalidTleInclination");
        if (!Angle(b.Substring(17, 8), out double node) || node >= 360)
            return new(null, "InvalidTleRightAscension");
        if (!Fits(b.Substring(26, 7), @"[0-9]{7}")) return new(null, "InvalidTleEccentricity");
        if (!Angle(b.Substring(34, 8), out double perigee) || perigee >= 360)
            return new(null, "InvalidTleArgumentOfPerigee");
        if (!Angle(b.Substring(43, 8), out double anomaly) || anomaly >= 360)
            return new(null, "InvalidTleMeanAnomaly");
        if (!Fits(b.Substring(52, 11), @" *[0-9]{1,2}\.[0-9]{8}") ||
            !double.TryParse(b.AsSpan(52, 11), NumberStyles.Float, Invariant, out double motion) || motion <= 0)
            return new(null, "InvalidTleMeanMotion");
        return new(new(name, satellite, year, day + fraction / 1e8, epoch,
            double.Parse(a.AsSpan(33, 10), Invariant), second, bstar, inclination, node,
            double.Parse("0." + b.Substring(26, 7), Invariant), perigee, anomaly, motion), null);
    }

    private static bool Checksum(string line)
    {
        int sum = 0;
        foreach (char c in line.AsSpan(0, 68))
        {
            if (char.IsAsciiDigit(c)) sum += c - '0';
            else if (c == '-') sum++;
            else if (!(char.IsAsciiLetterUpper(c) || c is ' ' or '.' or '+')) return false;
        }
        return line[68] == '0' + sum % 10;
    }

    private static bool Angle(string field, out double value)
    {
        value = 0;
        return Fits(field, @" *[0-9]{1,3}\.[0-9]{4}") &&
            double.TryParse(field, NumberStyles.Float, Invariant, out value);
    }

    private static bool ImpliedExponent(string field, out double value)
    {
        value = 0;
        if (field == "        ") return true;
        if (!Fits(field, @"[ +\-][0-9]{5}[+\-][0-9]")) return false;
        value = double.Parse($"{field[0]}0.{field.Substring(1, 5)}e{field[6..]}", NumberStyles.Float, Invariant);
        return true;
    }

    private static bool Fits(string value, string pattern) =>
        Regex.IsMatch(value, @"\A" + pattern + @"\z", RegexOptions.CultureInvariant);
}
