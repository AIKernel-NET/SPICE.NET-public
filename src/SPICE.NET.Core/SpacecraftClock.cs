using System.Collections.Immutable;
using System.Globalization;

namespace SpiceNet.Core;

/// <summary>NAIF type 1 clock. Continuous ticks and ET retain fractional seconds;
/// formatting rounds to the nearest tick. Partition endpoints share an encoded tick.</summary>
public sealed class SpacecraftClock
{
    private const long MaxExact = (1L << 53) - 1;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private readonly TextKernelPool pool;
    private readonly long[] moduli, offsets, starts, ends, boundaries;
    private readonly ImmutableArray<double> coefficients;
    private readonly char delimiter;
    private readonly int timeSystem;
    private readonly double ticksPerCount;
    private readonly bool legacyReplay;

    public SpacecraftClock(TextKernelPool pool, int spacecraft) : this(pool, spacecraft, false) { }

    internal SpacecraftClock(TextKernelPool pool, int spacecraft, bool legacyReplay)
    {
        this.pool = pool;
        this.legacyReplay = legacyReplay;
        string suffix = "_" + (-(long)spacecraft).ToString(Invariant);
        ImmutableArray<double> Read(string key) => pool.Numbers(key + suffix);
        long Scalar(string key) => Integer(pool.Numbers(key + suffix, 1)[0], key);
        if (Scalar("SCLK_DATA_TYPE") != 1)
            throw new TextKernelException(TextKernelError.UnsupportedClock, suffix);
        timeSystem = pool.Contains("SCLK01_TIME_SYSTEM" + suffix) ? Scalar("SCLK01_TIME_SYSTEM") switch
        {
            1 => 1, 2 => 2, _ => throw new TextKernelException(TextKernelError.UnsupportedClock, "time system")
        } : 1; // The optional NAIF assignment formally defaults to TDB.
        long fields = Scalar("SCLK01_N_FIELDS");
        moduli = Read("SCLK01_MODULI").Select(v => Integer(v, "modulus")).ToArray();
        offsets = Read("SCLK01_OFFSETS").Select(v => Integer(v, "offset")).ToArray();
        if (fields != moduli.Length || fields != offsets.Length || fields < 1 || moduli.Any(m => m == 0))
            throw Invalid("clock fields");
        delimiter = Scalar("SCLK01_OUTPUT_DELIM") switch
        {
            1 => '.', 2 => ':', 3 => '-', 4 => ',', 5 => ' ', _ => throw Invalid("clock delimiter")
        };
        long factor = 1;
        for (int i = 1; i < fields; i++)
        {
            if (factor > MaxExact / moduli[i]) throw Invalid("ticks per count");
            factor *= moduli[i];
        }
        ticksPerCount = factor;
        starts = Read("SCLK_PARTITION_START").Select(v => Integer(v, "partition start")).ToArray();
        ends = Read("SCLK_PARTITION_END").Select(v => Integer(v, "partition end")).ToArray();
        if (starts.Length != ends.Length || starts.Length == 0) throw Invalid("partitions");
        boundaries = new long[starts.Length + 1];
        for (int i = 0; i < starts.Length; i++)
        {
            long span = ends[i] - starts[i];
            if (span < 0 || span > MaxExact - boundaries[i]) throw Invalid("partition length");
            boundaries[i + 1] = boundaries[i] + span;
        }
        coefficients = Read("SCLK01_COEFFICIENTS");
        if (coefficients.Length < 3 || coefficients.Length % 3 != 0) throw Invalid("coefficient triples");
        for (int i = 0; i < coefficients.Length; i += 3)
            if (coefficients[i] < 0 || coefficients[i + 2] / ticksPerCount <= 0 ||
                i > 0 && (coefficients[i] <= coefficients[i - 3] || coefficients[i + 1] <= coefficients[i - 2]))
                throw Invalid("coefficient ordering or rate");
    }

    private static TextKernelException Invalid(string detail) => new(TextKernelError.InvalidValue, detail);
    private static TextKernelException BadReading() => new(TextKernelError.InvalidClockReading, "spacecraft clock fields");
    private static long Integer(double value, string field) =>
        double.IsFinite(value) && value >= 0 && value <= MaxExact && value == Math.Truncate(value)
            ? (long)value : throw Invalid(field);

    private double CheckTicks(double ticks)
    {
        if (!double.IsFinite(ticks) || ticks < 0 || ticks > boundaries[^1])
            throw new TextKernelException(TextKernelError.OutsideClockRange, "encoded ticks");
        return ticks;
    }

    public double Encode(string reading)
    {
        if (string.IsNullOrWhiteSpace(reading)) throw BadReading();
        string text = reading.Trim();
        int slash = text.IndexOf('/');
        int partition = -1;
        if (slash >= 0)
        {
            if (!int.TryParse(text.AsSpan(0, slash).Trim(), NumberStyles.None, Invariant, out int oneBased) ||
                oneBased < 1 || oneBased > starts.Length) throw BadReading();
            partition = oneBased - 1;
            text = text[(slash + 1)..].Trim();
        }
        ReadOnlySpan<char> remaining = text.AsSpan();
        if (remaining.IsEmpty) throw BadReading();
        long raw = 0;
        for (int i = 0; i < moduli.Length; i++)
        {
            long count = offsets[i];
            if (!remaining.IsEmpty)
            {
                int stop = remaining.IndexOfAny(" .:,-");
                var field = stop < 0 ? remaining : remaining[..stop];
                if (!long.TryParse(field, NumberStyles.AllowLeadingSign, Invariant, out count) || count < 0) throw BadReading();
                remaining = stop < 0 ? [] : remaining[stop..].TrimStart(' ');
                if (!remaining.IsEmpty && remaining[0] is '.' or ':' or ',' or '-') remaining = remaining[1..].TrimStart(' ');
            }
            long delta = count - offsets[i];
            if (delta < 0 || delta > MaxExact || raw > (MaxExact - delta) / moduli[i]) throw BadReading();
            raw = raw * moduli[i] + delta;
        }
        if (!remaining.IsEmpty) throw BadReading();
        for (int i = 0; i < starts.Length; i++)
            if ((partition < 0 || partition == i) && starts[i] <= raw && raw <= ends[i])
                return boundaries[i] + (raw - starts[i]);
        throw new TextKernelException(TextKernelError.OutsideClockRange, "spacecraft clock partition");
    }

    public string Decode(double ticks)
    {
        long rounded = (long)Math.Round(CheckTicks(ticks), MidpointRounding.AwayFromZero);
        int index = starts.Length - 1;
        while (index > 0 && rounded < boundaries[index]) index--;
        long raw = starts[index] + (rounded - boundaries[index]);
        var parts = new string[moduli.Length];
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            long component = i == 0 ? raw : raw % moduli[i];
            raw /= moduli[i];
            int width = (moduli[i] - 1 + offsets[i]).ToString(Invariant).Length;
            parts[i] = (component + offsets[i]).ToString(Invariant).PadLeft(width, '0');
        }
        return (index + 1).ToString(Invariant) + "/" + string.Join(delimiter, parts);
    }

    private int Segment(double time, int column)
    {
        if (!double.IsFinite(time) || time < coefficients[column])
            throw new TextKernelException(TextKernelError.MissingClockCorrelation, "before first correlation");
        int low = 0, high = coefficients.Length / 3;
        while (high - low > 1)
        {
            int mid = low + (high - low) / 2;
            if (time < coefficients[3 * mid + column]) high = mid;
            else low = mid;
        }
        return 3 * low;
    }

    private double PeriodicOffset(double seconds)
    {
        double k = pool.Numbers("DELTET/K", 1)[0], eb = pool.Numbers("DELTET/EB", 1)[0];
        var m = pool.Numbers("DELTET/M", 2);
        if (k < 0 || eb < 0 || eb >= 1 || !(Math.Abs(k * m[1]) * (1 + eb) < 1)) throw Invalid("DELTET");
        double mean = m[0] + m[1] * seconds;
        return k * Math.Sin(mean + eb * Math.Sin(mean));
    }

    public double ToEt(double ticks)
    {
        int i = Segment(CheckTicks(ticks), 0);
        double parallel = coefficients[i + 1] + (ticks - coefficients[i]) * (coefficients[i + 2] / ticksPerCount);
        if (!double.IsFinite(parallel)) throw Invalid("clock time overflow");
        if (timeSystem == 1) return parallel;
        if (!legacyReplay)
        {
            pool.Numbers("DELTET/DELTA_T_A", 1);
            double result = parallel + PeriodicOffset(parallel);
            return double.IsFinite(result) ? result : throw Invalid("TDT to TDB");
        }
        // Version 1 archives used the inverse convention for the periodic argument.
        double et = parallel;
        for (int j = 0; j < 32; j++)
        {
            double next = parallel + PeriodicOffset(et);
            if (et == next) return et;
            et = next;
        }
        throw Invalid("TDT to TDB did not converge");
    }

    public double FromEt(double et)
    {
        if (!double.IsFinite(et)) throw Invalid("ET");
        double time = et;
        if (timeSystem == 2)
        {
            if (legacyReplay) time = et - PeriodicOffset(et);
            else
            {
                pool.Numbers("DELTET/DELTA_T_A", 1);
                for (int iteration = 0; iteration < 3; iteration++) time = et - PeriodicOffset(time);
                if (!double.IsFinite(time)) throw Invalid("TDB to TDT");
            }
        }
        int i = Segment(time, 1);
        return CheckTicks(coefficients[i] + (time - coefficients[i + 1]) / (coefficients[i + 2] / ticksPerCount));
    }
}
