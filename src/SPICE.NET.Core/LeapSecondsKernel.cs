using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SpiceNet.Core;

public enum LskStatus
{
    Success,
    InvalidMetadata,
    InvalidDigest,
    ResourceLimit,
    HashMismatch,
    InvalidKernel
}

public readonly record struct LeapSecondEntry(DateOnly EffectiveDate, int TaiMinusUtcSeconds);

/// <summary>An immutable modern NAIF LSK with caller-pinned bytes and inclusive UTC-day coverage.</summary>
public sealed class LeapSecondsKernel
{
    public const int DefaultMaxContentBytes = 65_536;
    private static readonly DateOnly FirstModernUtcDay = new(1972, 1, 1);
    public string Id { get; }
    public string Version { get; }
    public Uri Source { get; }
    public string Sha256 { get; }
    public DateOnly ValidFromUtc { get; }
    public DateOnly ValidThroughUtc { get; }
    public double DeltaTA { get; }
    public double K { get; }
    public double EB { get; }
    public double M0 { get; }
    public double M1 { get; }
    public ImmutableArray<LeapSecondEntry> Entries { get; }

    private LeapSecondsKernel(string id, string version, Uri source, string sha256,
        DateOnly from, DateOnly through, double deltaTA, double k, double eb, double m0, double m1,
        ImmutableArray<LeapSecondEntry> entries)
    {
        (Id, Version, Source, Sha256) = (id, version, source, sha256);
        (ValidFromUtc, ValidThroughUtc) = (from, through);
        (DeltaTA, K, EB, M0, M1) = (deltaTA, k, eb, m0, m1);
        Entries = entries;
    }

    public static LskStatus Load(string id, string version, Uri source, string expectedSha256,
        DateOnly validFromUtc, DateOnly validThroughUtc, ReadOnlySpan<byte> content,
        out LeapSecondsKernel? kernel, int maxContentBytes = DefaultMaxContentBytes)
    {
        kernel = null;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version) ||
            source is not { IsAbsoluteUri: true } || validFromUtc < FirstModernUtcDay ||
            validThroughUtc < validFromUtc || maxContentBytes <= 0)
            return LskStatus.InvalidMetadata;
        if (expectedSha256 is not { Length: 64 } || !expectedSha256.All(char.IsAsciiHexDigit))
            return LskStatus.InvalidDigest;
        if (content.Length > maxContentBytes)
            return LskStatus.ResourceLimit;

        byte[] snapshot = content.ToArray();
        string digest = Convert.ToHexString(SHA256.HashData(snapshot));
        if (!string.Equals(digest, expectedSha256, StringComparison.OrdinalIgnoreCase))
            return LskStatus.HashMismatch;
        if (!Ascii.IsValid(snapshot)) return LskStatus.InvalidKernel;
        var fields = ReadFields(Encoding.ASCII.GetString(snapshot));
        if (fields is null || fields.Count != 5) return LskStatus.InvalidKernel;

        string[] mean = fields["DELTET/M"];
        if (!ReadScalar(fields["DELTET/DELTA_T_A"], out double deltaTA) || deltaTA != 32.184 ||
            !ReadScalar(fields["DELTET/K"], out double k) || k < 0 ||
            !ReadScalar(fields["DELTET/EB"], out double eb) || eb < 0 || eb >= 1 ||
            mean.Length != 2 || !ReadNumber(mean[0], out double m0) ||
            !ReadNumber(mean[1], out double m1) || m1 <= 0 || !(k * m1 * (1 + eb) < 1) ||
            !ReadEntries(fields["DELTET/DELTA_AT"], out var entries))
            return LskStatus.InvalidKernel;

        kernel = new(id, version, source, digest, validFromUtc, validThroughUtc,
            deltaTA, k, eb, m0, m1, entries);
        return LskStatus.Success;
    }

    public bool Covers(DateOnly day) => day >= ValidFromUtc && day <= ValidThroughUtc;

    public bool TryGetTaiMinusUtc(DateOnly day, out int seconds)
    {
        seconds = 0;
        if (!Covers(day)) return false;
        seconds = Entries[EffectiveEntry(day)].TaiMinusUtcSeconds;
        return true;
    }

    /// <summary>Returns the signed leap at the end of a covered day, even when coverage ends that day.</summary>
    public bool TryGetDeltaAtEndOfDay(DateOnly day, out int delta)
    {
        delta = 0;
        if (!Covers(day)) return false;
        int index = EffectiveEntry(day);
        if (index + 1 < Entries.Length && Entries[index + 1].EffectiveDate.DayNumber == day.DayNumber + 1)
            delta = Entries[index + 1].TaiMinusUtcSeconds - Entries[index].TaiMinusUtcSeconds;
        return true;
    }

    private int EffectiveEntry(DateOnly day)
    {
        int lower = 0, upper = Entries.Length;
        while (upper - lower > 1)
        {
            int middle = lower + (upper - lower) / 2;
            if (Entries[middle].EffectiveDate <= day) lower = middle;
            else upper = middle;
        }
        return lower;
    }

    private static Dictionary<string, string[]>? ReadFields(string text)
    {
        using var reader = new StringReader(text);
        if (reader.ReadLine()?.TrimEnd(' ') != "KPL/LSK") return null;
        var fields = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var value = new StringBuilder();
        string? name = null;
        bool data = false;
        while (reader.ReadLine() is { } raw)
        {
            string line = raw.Trim(' ');
            if (line is @"\begindata" or @"\begintext")
            {
                if (name is not null) return null;
                data = line == @"\begindata";
                continue;
            }
            if (!data || line.Length == 0) continue;
            if (raw.Length > 132 || line.Any(c => c < ' ' || c > '~')) return null;
            if (name is null)
            {
                int equals = line.IndexOf('=');
                if (equals < 1) return null;
                name = line[..equals].TrimEnd(' ');
                if (name is not ("DELTET/DELTA_T_A" or "DELTET/K" or "DELTET/EB" or "DELTET/M" or "DELTET/DELTA_AT"))
                    return null;
                line = line[(equals + 1)..].TrimStart(' ');
                if (line.Length == 0) return null;
                value.Clear();
            }
            if (value.Length > 0) value.Append(' ');
            value.Append(line);
            bool vector = value[0] == '(';
            if (vector && !line.EndsWith(')')) continue;
            string payload = value.ToString();
            if (vector) payload = payload[1..^1].Trim(' ');
            if (payload.Length == 0 || payload.IndexOfAny(['(', ')', '=']) >= 0) return null;
            string[] tokens = vector
                ? Regex.Split(payload, @" *, *| +", RegexOptions.NonBacktracking)
                : [payload];
            if (tokens.Contains(string.Empty) || !fields.TryAdd(name, tokens)) return null;
            name = null;
        }
        return name is null ? fields : null;
    }

    private static bool ReadNumber(string token, out double number) =>
        double.TryParse(token.Replace('D', 'E').Replace('d', 'e'), NumberStyles.Float,
            CultureInfo.InvariantCulture, out number) && double.IsFinite(number);

    private static bool ReadScalar(string[] tokens, out double number)
    {
        number = default;
        return tokens.Length == 1 && ReadNumber(tokens[0], out number);
    }

    private static bool ReadEntries(string[] tokens, out ImmutableArray<LeapSecondEntry> entries)
    {
        entries = default;
        if (tokens.Length < 2 || tokens.Length % 2 != 0) return false;
        var rows = ImmutableArray.CreateBuilder<LeapSecondEntry>(tokens.Length / 2);
        for (int i = 0; i < tokens.Length; i += 2)
        {
            if (!int.TryParse(tokens[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int offset) ||
                !DateOnly.TryParseExact(tokens[i + 1], "'@'yyyy-MMM-d", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date) || date.Day != 1)
                return false;
            if (rows.Count == 0)
            {
                if (date != FirstModernUtcDay || offset != 10) return false;
            }
            else
            {
                var previous = rows[^1];
                if (date <= previous.EffectiveDate || Math.Abs((long)offset - previous.TaiMinusUtcSeconds) != 1)
                    return false;
            }
            rows.Add(new(date, offset));
        }
        entries = rows.MoveToImmutable();
        return true;
    }
}
