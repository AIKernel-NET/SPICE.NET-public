using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SpiceNet.Core;

public enum TextKernelError
{
    InvalidKernel, InvalidAssignment, InvalidDate, WrongType, MissingVariable, InvalidValue,
    ResourceLimit, InvalidSelection, UnsupportedClock, OutsideClockRange, InvalidClockReading,
    MissingClockCorrelation, InvalidReplay, ReplayMismatch, InvalidQuery, UnsupportedPckFrame
}

public sealed class TextKernelException(TextKernelError code, string detail) : Exception(detail)
{
    public TextKernelError Code { get; } = code;
}

public sealed record KernelVariable(ImmutableArray<double> Numbers, ImmutableArray<string> Strings)
{
    public bool IsNumeric => !Numbers.IsEmpty;
}

/// <summary>A request-local, immutable snapshot. Dates are unscaled seconds from J2000 noon.</summary>
public sealed class TextKernelPool
{
    private readonly Dictionary<string, KernelVariable> variables;
    internal TextKernelPool(Dictionary<string, KernelVariable> variables) => this.variables = variables;
    public bool Contains(string name) => variables.ContainsKey(name);
    public KernelVariable Get(string name) => variables.TryGetValue(name, out var value) ? value :
        throw new TextKernelException(TextKernelError.MissingVariable, name);

    public ImmutableArray<double> Numbers(string name)
    {
        var value = Get(name);
        return value.IsNumeric ? value.Numbers : throw new TextKernelException(TextKernelError.WrongType, name);
    }

    public ImmutableArray<string> Strings(string name)
    {
        var value = Get(name);
        return !value.IsNumeric ? value.Strings : throw new TextKernelException(TextKernelError.WrongType, name);
    }

    internal ImmutableArray<double> Numbers(string name, int length)
    {
        var values = Numbers(name);
        return values.Length == length ? values : throw new TextKernelException(TextKernelError.InvalidValue, name);
    }

    public static TextKernelPool Parse(ReadOnlyMemory<byte> bytes) => ReadOrdered([bytes]);

    internal static bool IsMetaKernel(ReadOnlySpan<byte> bytes, bool archivedAsciiSelection = false)
    {
        if (!bytes.StartsWith("KPL/MK"u8)) return false;
        foreach (byte b in bytes["KPL/MK"u8.Length..])
        {
            if (b is (byte)'\r' or (byte)'\n') break;
            // Schema 1/2 selectors decoded the first line as ASCII. Their parser used Latin-1.
            if (!char.IsWhiteSpace((char)b) || (archivedAsciiSelection && b >= 128)) return false;
        }
        return true;
    }

    public static TextKernelPool ReadOrdered(IEnumerable<ReadOnlyMemory<byte>> kernels) => ReadOrdered(kernels, false);

    internal static TextKernelPool ReadOrdered(IEnumerable<ReadOnlyMemory<byte>> kernels, bool legacyReplay)
    {
        var parser = new PoolParser(legacyReplay);
        foreach (var kernel in kernels) parser.Read(kernel.Span);
        return parser.Finish();
    }

    private sealed class PoolParser(bool legacyReplay)
    {
        private sealed class Values
        {
            internal readonly List<double> Numbers = [];
            internal readonly List<string> Strings = [];
            internal KernelVariable Freeze() => new([.. Numbers], [.. Strings]);
        }

        private readonly Dictionary<string, Values> pool = new(StringComparer.Ordinal);
        private string? name;
        private Values values = new();
        private bool vector, started, append;
        private int lineNumber;
        private string Detail => $"{name ?? "assignment"}, line {lineNumber}";
        private TextKernelException Invalid() => new(TextKernelError.InvalidAssignment, Detail);
        internal TextKernelPool Finish() => new(pool.ToDictionary(p => p.Key, p => p.Value.Freeze(), StringComparer.Ordinal));

        internal void Read(ReadOnlySpan<byte> bytes)
        {
            using var reader = new StringReader(Encoding.Latin1.GetString(bytes));
            string? first = reader.ReadLine();
            string? header = first?.TrimEnd();
            bool isMeta = IsMetaKernel(bytes);
            bool identified = isMeta || header is "KPL/PCK" or "KPL/SCLK" or "KPL/FK" or "KPL/IK" or "KPL/LSK";
            if (!identified && (header is null || header.StartsWith("KPL/", StringComparison.Ordinal) ||
                header.StartsWith("DAF/", StringComparison.Ordinal) || header.StartsWith("DAS/", StringComparison.Ordinal)))
                throw new TextKernelException(TextKernelError.InvalidKernel, "kernel identifier");
            bool data = false;
            bool sawData = false;
            lineNumber = 0;
            for (string? line = first; line != null; line = reader.ReadLine())
            {
                lineNumber++;
                string trimmed = line.Trim(' ', '\t');
                if (trimmed is @"\begindata" or @"\begintext")
                {
                    if (name != null) throw Invalid();
                    data = trimmed == @"\begindata";
                    sawData |= data;
                }
                else if (data && trimmed.Length > 0)
                {
                    if (line.Length > 132 || line.Any(c => (c < ' ' && c != '\t') || c > '~')) throw Invalid();
                    ReadLine(trimmed, isMeta);
                }
            }
            if (name != null) throw Invalid();
            if (!identified && !sawData) throw new TextKernelException(TextKernelError.InvalidKernel, "missing data block");
        }

        private void ReadLine(string line, bool metaKernel)
        {
            int i = 0;
            if (name == null)
            {
                int equal = line.IndexOf('=');
                if (equal < 1) throw Invalid();
                append = line[equal - 1] == '+';
                name = line[..(append ? equal - 1 : equal)].TrimEnd();
                if (name.Length is 0 or > 32 || name.Any(c => c <= ' ' || c is ',' or '(' or ')' or '=')) throw Invalid();
                if (!legacyReplay && (metaKernel
                    ? name is not ("KERNELS_TO_LOAD" or "PATH_SYMBOLS" or "PATH_VALUES")
                    : name == "KERNELS_TO_LOAD"))
                    throw new TextKernelException(TextKernelError.InvalidSelection, Detail);
                i = equal + 1;
                values = new();
                started = vector = false;
            }
            while (i < line.Length)
            {
                char c = line[i];
                if (c is ' ' or '\t') { i++; continue; }
                if (!started && c == '(') { started = vector = true; i++; continue; }
                if (c == ',' && vector) { i++; continue; }
                if (c == ')' && vector)
                {
                    if (line[(i + 1)..].Trim().Length != 0) throw Invalid();
                    Complete();
                    return;
                }
                started = true;
                if (c == '\'')
                {
                    if (values.Numbers.Count != 0) throw Invalid();
                    var text = new StringBuilder();
                    for (i++; ; )
                    {
                        if (i == line.Length) throw Invalid();
                        char ch = line[i++];
                        if (ch != '\'') text.Append(ch);
                        else if (i < line.Length && line[i] == '\'') { text.Append('\''); i++; }
                        else break;
                    }
                    if (text.Length > 80) throw Invalid();
                    values.Strings.Add(text.ToString().TrimEnd(' '));
                }
                else
                {
                    int first = i;
                    while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] is not (',' or ')' or '(')) i++;
                    if (i == first || values.Strings.Count != 0) throw Invalid();
                    string token = line[first..i];
                    double number;
                    if (token[0] == '@') number = KernelDate.Read(token[1..], Detail);
                    else if (!double.TryParse(token.Replace('D', 'E').Replace('d', 'e'), NumberStyles.Float,
                                 CultureInfo.InvariantCulture, out number) || !double.IsFinite(number)) throw Invalid();
                    values.Numbers.Add(number);
                }
                if (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] is not (',' or ')')) throw Invalid();
                if (!vector)
                {
                    if (line[i..].Trim().Length != 0) throw Invalid();
                    Complete();
                    return;
                }
            }
        }

        private void Complete()
        {
            if (values.Numbers.Count + values.Strings.Count == 0) throw Invalid();
            if (append && pool.TryGetValue(name!, out var prior))
            {
                if ((prior.Numbers.Count == 0) != (values.Numbers.Count == 0))
                    throw new TextKernelException(TextKernelError.WrongType, Detail);
                prior.Numbers.AddRange(values.Numbers);
                prior.Strings.AddRange(values.Strings);
            }
            else pool[name!] = values;
            name = null;
        }
    }
}

internal static partial class KernelDate
{
    private static readonly DateOnly Epoch = new(2000, 1, 1);
    private static readonly string[] Dates = ["yyyy-M-d", "yyyy-MMM-d", "d-MMM-yyyy", "MMM-d-yyyy", "MMMM-d-yyyy",
        "yyyy-MMMM-d", "d-MMMM-yyyy", "MMM/d/yyyy", "M/d/yyyy", "yyyy/M/d"];

    [GeneratedRegex(@"^(?<date>.+?)(?:(?:T|//|/|-|:)(?<hour>\d{1,2}):(?<minute>\d{1,2})(?::(?<second>\d{1,2}(?:\.\d+)?))?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Fields();

    internal static double Read(string token, string detail)
    {
        if (token.StartsWith("JD", StringComparison.OrdinalIgnoreCase) || token.EndsWith("JD", StringComparison.OrdinalIgnoreCase))
        {
            string value = token.StartsWith("JD", StringComparison.OrdinalIgnoreCase) ? token[2..] : token[..^2];
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double jd) &&
                double.IsFinite((jd - 2451545d) * 86400d)) return (jd - 2451545d) * 86400d;
            throw new TextKernelException(TextKernelError.InvalidDate, detail);
        }
        int iso = token.IndexOf('T');
        if (iso > 0 && token[..iso].All(c => char.IsAsciiDigit(c) || c == '-'))
        {
            if (token.EndsWith('Z')) token = token[..^1];
            if (!token.AsSpan(iso).Contains(':')) token += ":00";
        }
        var fields = Fields().Match(token);
        string dateText = fields.Groups["date"].Value;
        if (!fields.Success || (iso > 0 && fields.Groups["hour"].Success && token[dateText.Length] == 'T' &&
            dateText.Any(char.IsAsciiLetter)))
            throw new TextKernelException(TextKernelError.InvalidDate, detail);
        if (!DateOnly.TryParseExact(dateText, Dates, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            if (!fields.Groups["hour"].Success || dateText.Length != 8 || dateText[4] != '-' ||
                !int.TryParse(dateText.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int year) ||
                year is < 1 or > 9999 ||
                !int.TryParse(dateText.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out int day) ||
                day < 1 || day > (DateTime.IsLeapYear(year) ? 366 : 365))
                throw new TextKernelException(TextKernelError.InvalidDate, detail);
            date = new DateOnly(year, 1, 1).AddDays(day - 1);
        }
        double Part(string key) => fields.Groups[key].Success
            ? double.Parse(fields.Groups[key].Value, CultureInfo.InvariantCulture) : 0;
        double hour = Part("hour"), minute = Part("minute"), second = Part("second");
        if (hour > 24 || minute >= 60 || second >= 61 || hour == 24 && (minute != 0 || second != 0))
            throw new TextKernelException(TextKernelError.InvalidDate, detail);
        return (date.DayNumber - Epoch.DayNumber) * 86400d + (hour - 12) * 3600 + minute * 60 + second;
    }
}
