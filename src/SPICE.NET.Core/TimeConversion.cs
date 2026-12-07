using System.Text.Json.Serialization;

namespace SpiceNet.Core;

public enum TimeScale { Utc, Tai, Tt, Tdb }

/// <summary>A Gregorian UTC label. Second 60 is valid only during a declared positive leap.</summary>
public sealed record UtcLabel(
    [property: JsonRequired] DateOnly Date, [property: JsonRequired] int Hour,
    [property: JsonRequired] int Minute, [property: JsonRequired] int Second,
    [property: JsonRequired] int Nanosecond = 0, int PicosecondRemainder = 0);

/// <summary>Uniform coordinates are floor nanoseconds plus 0..999 picoseconds from J2000 noon in the named scale.</summary>
public sealed record TimeValue([property: JsonRequired] TimeScale Scale,
    [property: JsonRequired] long? Nanoseconds, [property: JsonRequired] UtcLabel? Utc, int PicosecondRemainder = 0)
{
    public static TimeValue FromUtc(UtcLabel label) => new(TimeScale.Utc, null, label);
    public static TimeValue Uniform(TimeScale scale, long nanoseconds, int picosecondRemainder = 0) =>
        new(scale, nanoseconds, null, picosecondRemainder);

    internal bool IsUniformCoordinate => Nanoseconds.HasValue && Utc is null && PicosecondRemainder is >= 0 and < 1000;
    internal Int128 UniformPicoseconds => (Int128)Nanoseconds!.Value * 1000 + PicosecondRemainder;
}

public enum TimeConversionError
{
    InvalidInput, InvalidUtcLabel, MissingKernel, OutsideCoverage, NumericalRange,
    InvalidModel, IterationLimit, ReplayKernelMismatch, ReplayEnvironmentMismatch, RoundTripToleranceExceeded, ReplayMismatch
}

public sealed record TimeKernelPin(
    [property: JsonRequired] string Id, [property: JsonRequired] string Version,
    [property: JsonRequired] string Source, [property: JsonRequired] string Sha256,
    [property: JsonRequired] DateOnly ValidFromUtc, [property: JsonRequired] DateOnly ValidThroughUtc)
{
    internal static TimeKernelPin Capture(LeapSecondsKernel kernel) => new(kernel.Id, kernel.Version,
        kernel.Source.OriginalString, kernel.Sha256, kernel.ValidFromUtc, kernel.ValidThroughUtc);
}

/// <summary>Persist with System.Text.Json. Reproduction requires the original independently verified kernel.</summary>
public sealed record TimeConversionReplay([property: JsonRequired] TimeValue Input,
    [property: JsonRequired] TimeScale Target, [property: JsonRequired] int MaxIterations,
    [property: JsonRequired] TimeKernelPin Kernel, [property: JsonRequired] string AlgorithmVersion,
    [property: JsonRequired] string NumericRuntime)
{
    public int SchemaVersion { get; init; } = 1;
    public string? ExpectedOutputSha256 { get; init; }

    public TimeConversionResult Reproduce(LeapSecondsKernel? kernel)
    {
        if (SchemaVersion is not (1 or 2) || (SchemaVersion == 1) != (ExpectedOutputSha256 is null))
            return TimeConversionResult.Failure(TimeConversionError.ReplayMismatch);
        if (AlgorithmVersion != TimeConverter.AlgorithmVersion || NumericRuntime != PropagationReplay.CurrentRuntime)
            return TimeConversionResult.Failure(TimeConversionError.ReplayEnvironmentMismatch);
        if (kernel is null || Kernel != TimeKernelPin.Capture(kernel))
            return TimeConversionResult.Failure(TimeConversionError.ReplayKernelMismatch);
        var result = TimeConverter.Convert(Input, Target, kernel, MaxIterations);
        if (result.IsSuccess && SchemaVersion == 2 &&
            result.Replay!.ExpectedOutputSha256 != ExpectedOutputSha256)
            return TimeConversionResult.Failure(TimeConversionError.ReplayMismatch);
        return result;
    }
}

public sealed class TimeConversionResult
{
    public bool IsSuccess => Error is null;
    public TimeConversionError? Error { get; }
    public string? CoverageDetail { get; }
    public TimeValue? Value { get; }
    public TimeConversionReplay? Replay { get; }

    private TimeConversionResult(TimeConversionError error, string? detail) => (Error, CoverageDetail) = (error, detail);
    internal TimeConversionResult(TimeValue value, TimeConversionReplay replay) => (Value, Replay) = (value, replay);
    internal static TimeConversionResult Failure(TimeConversionError error, LeapSecondsKernel? kernel = null) =>
        new(error, error == TimeConversionError.OutsideCoverage && kernel != null ? FormattableString.Invariant(
            $"LSK {kernel.Id}/{kernel.Version} covers UTC days [{kernel.ValidFromUtc:yyyy-MM-dd}, {kernel.ValidThroughUtc:yyyy-MM-dd}]") : null);
}

public static class TimeConverter
{
    // These historical rotation records bypassed the converter entirely and used integer TT nanoseconds directly.
    internal static bool IsLegacyDirectTt(string? algorithm, TimeValue? epoch, TimeKernelPin? kernel, int remainder) =>
        algorithm == "naif-lsk-nanoseconds/1" && kernel == null && remainder == 0 &&
        epoch is { Scale: TimeScale.Tt, Nanoseconds: not null, Utc: null, PicosecondRemainder: 0 };

    public const string AlgorithmVersion = "naif-lsk-picoseconds/2";
    public const int RoundTripTolerancePicoseconds = 1;
    private const long PicosecondsPerSecond = 1_000_000_000_000;
    private const int SecondsPerDay = 86_400;
    private static readonly int J2000Day = new DateOnly(2000, 1, 1).DayNumber;

    public static TimeConversionResult Convert(TimeValue? input, TimeScale target,
        LeapSecondsKernel? kernel, int maxIterations = 8)
    {
        if (kernel is null) return TimeConversionResult.Failure(TimeConversionError.MissingKernel);
        if (input is null || !Enum.IsDefined(target) || !Enum.IsDefined(input.Scale) || maxIterations is < 1 or > 64 ||
            (input.Scale == TimeScale.Utc) != (input.Utc is not null) ||
            (input.Scale == TimeScale.Utc ? input.Nanoseconds.HasValue || input.PicosecondRemainder != 0 : !input.IsUniformCoordinate))
            return TimeConversionResult.Failure(TimeConversionError.InvalidInput);

        // TT - TAI is defined as exactly 32.184 SI seconds in the supported modern LSK convention.
        if (kernel.DeltaTA != 32.184)
            return TimeConversionResult.Failure(TimeConversionError.InvalidModel);
        const long ttMinusTai = 32_184_000_000_000L;
        Int128 tai;
        UtcLabel? utc = input.Utc;
        if (utc is not null)
        {
            var error = ReadUtc(utc, kernel, out tai);
            if (error.HasValue) return TimeConversionResult.Failure(error.Value, kernel);
        }
        else
        {
            Int128 uniform = input.UniformPicoseconds;
            tai = uniform;
            if (input.Scale == TimeScale.Tdb)
            {
                if (!TryPeriodicOffset(uniform, kernel, out long delta))
                    return TimeConversionResult.Failure(TimeConversionError.InvalidModel);
                tai -= delta;
                if (target != TimeScale.Tdb)
                {
                    var error = SolveTdb(tai, kernel, maxIterations, out var restored);
                    if (error.HasValue) return TimeConversionResult.Failure(error.Value);
                    if (Int128.Abs(uniform - restored) > RoundTripTolerancePicoseconds)
                        return TimeConversionResult.Failure(TimeConversionError.RoundTripToleranceExceeded);
                }
            }
            if (input.Scale != TimeScale.Tai) tai -= ttMinusTai;
            utc = FindUtc(tai, kernel);
            if (utc is null) return TimeConversionResult.Failure(TimeConversionError.OutsideCoverage, kernel);
        }

        TimeValue converted;
        if (target == input.Scale) converted = input;
        else if (target == TimeScale.Utc) converted = TimeValue.FromUtc(utc);
        else
        {
            Int128 coordinate = target == TimeScale.Tai ? tai : tai + ttMinusTai;
            if (target == TimeScale.Tdb)
            {
                var error = SolveTdb(coordinate, kernel, maxIterations, out coordinate);
                if (error.HasValue) return TimeConversionResult.Failure(error.Value);
            }
            Int128 nanoseconds = coordinate / 1000;
            int remainder = (int)(coordinate % 1000);
            if (remainder < 0) { nanoseconds--; remainder += 1000; }
            if (nanoseconds < long.MinValue || nanoseconds > long.MaxValue)
                return TimeConversionResult.Failure(TimeConversionError.NumericalRange);
            converted = TimeValue.Uniform(target, (long)nanoseconds, remainder);
        }

        var replay = new TimeConversionReplay(input, target, maxIterations, TimeKernelPin.Capture(kernel),
            AlgorithmVersion, PropagationReplay.CurrentRuntime)
        {
            SchemaVersion = 2,
            ExpectedOutputSha256 = ReplayOutputHash.Time(converted)
        };
        return new TimeConversionResult(converted, replay);
    }

    private static Int128 MidnightTai(DateOnly day, int offset) =>
        ((long)(day.DayNumber - J2000Day) * SecondsPerDay - SecondsPerDay / 2 + offset) * (Int128)PicosecondsPerSecond;

    private static TimeConversionError? ReadUtc(UtcLabel utc, LeapSecondsKernel kernel, out Int128 tai)
    {
        tai = 0;
        if (!kernel.TryGetTaiMinusUtc(utc.Date, out int offset) || !kernel.TryGetDeltaAtEndOfDay(utc.Date, out int change))
            return TimeConversionError.OutsideCoverage;
        if (utc.Hour is < 0 or > 23 || utc.Minute is < 0 or > 59 || utc.Second is < 0 or > 60 ||
            utc.Nanosecond is < 0 or >= 1_000_000_000 || utc.PicosecondRemainder is < 0 or >= 1000 ||
            (utc.Second == 60 && (utc.Hour != 23 || utc.Minute != 59)))
            return TimeConversionError.InvalidUtcLabel;
        int seconds = utc.Hour * 3600 + utc.Minute * 60 + utc.Second;
        if (seconds >= SecondsPerDay + change) return TimeConversionError.InvalidUtcLabel;
        tai = MidnightTai(utc.Date, offset) + (long)seconds * PicosecondsPerSecond + (long)utc.Nanosecond * 1000 +
            utc.PicosecondRemainder;
        return null;
    }

    private static UtcLabel? FindUtc(Int128 tai, LeapSecondsKernel kernel)
    {
        // TAI at consecutive UTC midnights differs by 86400 plus the signed leap step.
        int low = kernel.ValidFromUtc.DayNumber, high = kernel.ValidThroughUtc.DayNumber;
        while (low <= high)
        {
            int middle = low + (high - low) / 2;
            DateOnly day = DateOnly.FromDayNumber(middle);
            if (!kernel.TryGetTaiMinusUtc(day, out int offset) || !kernel.TryGetDeltaAtEndOfDay(day, out int change))
                return null;
            Int128 elapsed = tai - MidnightTai(day, offset);
            if (elapsed < 0) high = middle - 1;
            else if (elapsed >= (long)(SecondsPerDay + change) * PicosecondsPerSecond) low = middle + 1;
            else
            {
                int seconds = (int)(elapsed / PicosecondsPerSecond);
                int nanos = (int)(elapsed % PicosecondsPerSecond / 1000), remainder = (int)(elapsed % 1000);
                if (seconds == SecondsPerDay) return new UtcLabel(day, 23, 59, 60, nanos, remainder);
                return new UtcLabel(day, seconds / 3600, (seconds / 60) % 60, seconds % 60, nanos, remainder);
            }
        }
        return null;
    }

    private static bool TryPeriodicOffset(Int128 tdb, LeapSecondsKernel kernel, out long offset)
    {
        offset = 0;
        double seconds = (double)(tdb / PicosecondsPerSecond) + (double)(tdb % PicosecondsPerSecond) / PicosecondsPerSecond;
        double mean = kernel.M0 + kernel.M1 * seconds;
        double eccentric = mean + kernel.EB * Math.Sin(mean);
        double ps = Math.Round(kernel.K * Math.Sin(eccentric) * PicosecondsPerSecond, MidpointRounding.ToEven);
        // The binary64 representation of Int64.MaxValue rounds up to 2^63.
        if (!double.IsFinite(ps) || ps < long.MinValue || ps >= 9223372036854775808.0)
            return false;
        offset = (long)ps;
        return true;
    }

    private static TimeConversionError? SolveTdb(Int128 tt, LeapSecondsKernel kernel, int maxIterations, out Int128 tdb)
    {
        tdb = tt;
        if (!(Math.Abs(kernel.K * kernel.M1) * (1 + Math.Abs(kernel.EB)) < 1))
            return TimeConversionError.InvalidModel;
        for (int iteration = 0; iteration < maxIterations; iteration++)
        {
            if (!TryPeriodicOffset(tdb, kernel, out long offset)) return TimeConversionError.InvalidModel;
            Int128 next = tt + offset;
            if (tdb == next) return null;
            tdb = next;
        }
        return TimeConversionError.IterationLimit;
    }
}
