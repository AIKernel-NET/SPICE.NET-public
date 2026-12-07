using System.Text.Json;
using System.Security.Cryptography;
using SpiceNet.Core;

internal static class TimeChecks
{
    public static void Run()
    {
        var kernel = LskChecks.Fixture();
        var example = TimeValue.FromUtc(new UtcLabel(new DateOnly(2017, 7, 14), 19, 46, 0));
        var published = Convert(example, TimeScale.Tdb, kernel);
        long forwardError = Math.Abs(published.Nanoseconds!.Value - 553_333_629_183_727_000);
        Require(forwardError <= 500, "NAIF str2et_c Example 1 (six decimals)");
        var reverse = Convert(TimeValue.Uniform(TimeScale.Tdb, -527_644_192_540_365_300), TimeScale.Utc, kernel).Utc!;
        Require(reverse with { Nanosecond = 0, PicosecondRemainder = 0 } == new UtcLabel(new DateOnly(1983, 4, 13), 12, 9, 14),
            "NAIF et2utc_c Example 1 date and clock");
        int reverseError = Math.Abs(reverse.Nanosecond - 274_000_000);
        Require(reverseError <= 5_000, "NAIF et2utc_c Example 1 (five decimals)");
        Console.WriteLine($"Time reference |delta|: str2et_c={forwardError} ns; et2utc_c={reverseError} ns");

        var j2000Tt = TimeValue.Uniform(TimeScale.Tt, 0);
        var j2000Utc = TimeValue.FromUtc(new UtcLabel(new DateOnly(2000, 1, 1), 11, 58, 55, 816_000_000));
        Require(Convert(j2000Utc, TimeScale.Tt, kernel) == j2000Tt, "TT origin");
        Require(Convert(j2000Tt, TimeScale.Tai, kernel).Nanoseconds == -32_184_000_000, "TT minus TAI");
        Require(Convert(j2000Tt, TimeScale.Utc, kernel) == j2000Utc, "UTC label at TT origin");

        int steps = 0;
        foreach (var entry in kernel.Entries.Skip(1))
        {
            var previous = entry.EffectiveDate.AddDays(-1);
            if (!kernel.TryGetDeltaAtEndOfDay(previous, out int delta) || delta != 1) continue;
            var last = TimeValue.FromUtc(new UtcLabel(previous, 23, 59, 60, 999_999_999));
            var next = TimeValue.FromUtc(new UtcLabel(entry.EffectiveDate, 0, 0, 0));
            var a = Convert(last, TimeScale.Tai, kernel);
            var b = Convert(next, TimeScale.Tai, kernel);
            Require(b.Nanoseconds - a.Nanoseconds == 1 && Convert(a, TimeScale.Utc, kernel) == last &&
                    Convert(b, TimeScale.Utc, kernel) == next, "positive leap nanosecond boundary");
            steps++;
        }
        Require(steps == 27, "naif0012 positive leap count");
        CheckNegativeLeap();
        CheckPicoseconds(kernel);
        CheckReplayHash(kernel);

        var leap = TimeValue.FromUtc(new UtcLabel(new DateOnly(2016, 12, 31), 23, 59, 60, 123_456_789));
        var scales = Enum.GetValues<TimeScale>();
        var expected = scales.Select(target => Convert(leap, target, kernel)).ToArray();
        Parallel.For(0, scales.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            foreach (var target in scales)
            {
                var result = TimeConverter.Convert(expected[i], target, kernel);
                Require(result.Value == expected[(int)target] && result.Replay is not null, "scale pair");
                string json = JsonSerializer.Serialize(result.Replay);
                var record = JsonSerializer.Deserialize<TimeConversionReplay>(json)!;
                Require(record.Reproduce(kernel).Value == result.Value, "JSON replay");
            }
        });

        var replay = TimeConverter.Convert(leap, TimeScale.Tdb, kernel).Replay!;
        Reject((replay with { Kernel = replay.Kernel with { ValidThroughUtc = kernel.ValidThroughUtc.AddDays(-1) } })
            .Reproduce(kernel), TimeConversionError.ReplayKernelMismatch);
        Reject((replay with { AlgorithmVersion = "unknown" }).Reproduce(kernel), TimeConversionError.ReplayEnvironmentMismatch);
        Reject(TimeConverter.Convert(leap, TimeScale.Tt, null), TimeConversionError.MissingKernel);
        Reject(TimeConverter.Convert(TimeValue.FromUtc(leap.Utc! with { Date = new DateOnly(2016, 12, 30) }),
            TimeScale.Tai, kernel), TimeConversionError.InvalidUtcLabel);
        Reject(TimeConverter.Convert(TimeValue.FromUtc(leap.Utc! with { Hour = 22 }),
            TimeScale.Tai, kernel), TimeConversionError.InvalidUtcLabel);
        Reject(TimeConverter.Convert(j2000Tt, TimeScale.Tdb, kernel, 1), TimeConversionError.IterationLimit);
        Reject(TimeConverter.Convert(j2000Tt with { Utc = leap.Utc }, TimeScale.Tai, kernel), TimeConversionError.InvalidInput);
        var first = TimeValue.FromUtc(new UtcLabel(kernel.ValidFromUtc, 0, 0, 0));
        var start = Convert(first, TimeScale.Tai, kernel);
        Reject(TimeConverter.Convert(start with { Nanoseconds = start.Nanoseconds - 1 }, TimeScale.Tai, kernel),
            TimeConversionError.OutsideCoverage);
        var end = Convert(TimeValue.FromUtc(new UtcLabel(kernel.ValidThroughUtc, 23, 59, 59, 999_999_999)), TimeScale.Tai, kernel);
        Reject(TimeConverter.Convert(end with { Nanoseconds = end.Nanoseconds + 1 }, TimeScale.Utc, kernel),
            TimeConversionError.OutsideCoverage);
        Console.WriteLine($"PASS  {steps} UTC leap boundaries (1 ns), exact TAI/TT origin, all 16 scale pairs, JSON replay and coverage");
    }

    private static void CheckPicoseconds(LeapSecondsKernel kernel)
    {
        static Int128 Ps(TimeValue value) => (Int128)value.Nanoseconds!.Value * 1000 + value.PicosecondRemainder;
        static TimeValue At(TimeScale scale, Int128 ps) =>
            TimeValue.Uniform(scale, (long)(ps / 1000), (int)(ps % 1000)); // Search coordinates below are positive.
        var inputs = new[]
        {
            TimeValue.Uniform(TimeScale.Tdb, 12_761_406_633), TimeValue.Uniform(TimeScale.Tdb, 12_761_406_634),
            TimeValue.Uniform(TimeScale.Tt, 15_800_000_105_901_745)
        };
        foreach (TimeValue input in inputs)
        {
            TimeScale other = input.Scale == TimeScale.Tt ? TimeScale.Tdb : TimeScale.Tt;
            TimeValue intermediate = Convert(input, other, kernel);
            Int128 error = Int128.Abs(Ps(Convert(intermediate, input.Scale, kernel)) - Ps(input));
            Require(error <= TimeConverter.RoundTripTolerancePicoseconds, "published rounding boundary");
            Console.WriteLine($"Time review boundary {input.Scale} {input.Nanoseconds} ns => {other} {Ps(intermediate)} ps, round trip {error} ps");
        }

        // Locate the first 1 ps change in the periodic correction over a short, monotone interval.
        // Positive dF/dt produces a pair; negative dF/dt leaves one unsupported integer TT coordinate.
        foreach (long startNs in new[] { 12_761_406_633L, 15_800_000_105_901_745L })
        {
            Int128 low = (Int128)startNs * 1000, high = low + 10_000_000_000;
            Int128 Tt(Int128 tdb) => Ps(Convert(At(TimeScale.Tdb, tdb), TimeScale.Tt, kernel));
            Int128 firstOffset = low - Tt(low);
            Require(high - Tt(high) != firstOffset, "bounded rounding transition search");
            while (high - low > 1)
            {
                Int128 mid = low + (high - low) / 2;
                if (mid - Tt(mid) == firstOffset) low = mid;
                else high = mid;
            }
            Int128 lowerTt = Tt(low), upperTt = Tt(high);
            if (startNs == inputs[0].Nanoseconds)
            {
                Require(lowerTt == upperTt, "picosecond collision");
                Int128 recovered = Ps(Convert(At(TimeScale.Tt, lowerTt), TimeScale.Tdb, kernel));
                Require(recovered == low || recovered == high, "one-picosecond collision bound");
                Console.WriteLine($"Time ps collision TDB {low}/{high} => TT {lowerTt}, measured maximum round trip 1 ps");
            }
            else
            {
                Require(upperTt - lowerTt == 2, "picosecond gap");
                foreach (int cap in new[] { 8, 64 })
                    Reject(TimeConverter.Convert(At(TimeScale.Tt, lowerTt + 1), TimeScale.Tdb, kernel, cap),
                        TimeConversionError.IterationLimit);
                Console.WriteLine($"Time ps gap TT {lowerTt + 1} => IterationLimit at 8 and 64; no output");
            }
        }
        var negative = TimeValue.Uniform(TimeScale.Tt, -1, 999);
        Require(Convert(Convert(negative, TimeScale.Utc, kernel), TimeScale.Tt, kernel) == negative, "negative 1 ps");
        var utc = new UtcLabel(new(2016, 12, 31), 23, 59, 60, 999_999_999, 999);
        var tai = Convert(TimeValue.FromUtc(utc), TimeScale.Tai, kernel);
        var next = Convert(TimeValue.FromUtc(new(new(2017, 1, 1), 0, 0, 0)), TimeScale.Tai, kernel);
        Require(Ps(next) - Ps(tai) == 1 && Convert(tai, TimeScale.Utc, kernel).Utc == utc, "leap picosecond");
        Reject(TimeConverter.Convert(negative with { PicosecondRemainder = 1000 }, TimeScale.Utc, kernel), TimeConversionError.InvalidInput);
        Reject(TimeConverter.Convert(TimeValue.FromUtc(utc with { PicosecondRemainder = -1 }), TimeScale.Tt, kernel), TimeConversionError.InvalidUtcLabel);
    }

    private static void CheckReplayHash(LeapSecondsKernel kernel)
    {
        // Independent SHA-256 vectors for the documented big-endian representation.
        var leap = TimeValue.FromUtc(new(new DateOnly(2016, 12, 31), 23, 59, 60, 123_456_789, 987));
        var utcReplay = TimeConverter.Convert(leap, TimeScale.Utc, kernel).Replay!;
        Require(utcReplay.SchemaVersion == 2 &&
            utcReplay.ExpectedOutputSha256 == "5851A71F9F222ACBE8CD6D522CD3CA1C9CE116671B3891EE1D17599B30A33A45" &&
            utcReplay.Reproduce(kernel).Value == leap, "UTC leap label output SHA-256");
        var tt = TimeValue.Uniform(TimeScale.Tt, -1, 999);
        var replay = TimeConverter.Convert(tt, TimeScale.Tt, kernel).Replay!;
        Require(replay.ExpectedOutputSha256 == "4B82986F49B048BA3A4FA0B9B1799353DF29F202150B988DE8AF4D1B073F168E" &&
            replay.Reproduce(kernel).Value == tt, "uniform negative picosecond output SHA-256");
        Reject((replay with { Input = tt with { PicosecondRemainder = 998 } }).Reproduce(kernel),
            TimeConversionError.ReplayMismatch);
        Reject((replay with { ExpectedOutputSha256 = null }).Reproduce(kernel), TimeConversionError.ReplayMismatch);
        Reject((utcReplay with { SchemaVersion = 1 }).Reproduce(kernel), TimeConversionError.ReplayMismatch);
    }

    private static void CheckNegativeLeap()
    {
        ReadOnlySpan<byte> bytes = """
            KPL/LSK
            \begindata
            DELTET/DELTA_T_A = 32.184
            DELTET/K = 1.657D-3
            DELTET/EB = 1.671D-2
            DELTET/M = (6.239996 1.99096871D-7)
            DELTET/DELTA_AT = (10, @1972-JAN-1 9, @1972-JUL-1)
            \begintext
            """u8;
        var date = new DateOnly(1972, 6, 30);
        var status = LeapSecondsKernel.Load("test", "negative-leap", new Uri("urn:spicenet:test:negative"),
            System.Convert.ToHexString(SHA256.HashData(bytes)), date, date.AddDays(1), bytes, out var kernel);
        Require(status == LskStatus.Success, "synthetic negative leap fixture");
        var last = TimeValue.FromUtc(new UtcLabel(date, 23, 59, 58, 999_999_999));
        var skipped = TimeValue.FromUtc(new UtcLabel(date, 23, 59, 59));
        var next = TimeValue.FromUtc(new UtcLabel(date.AddDays(1), 0, 0, 0));
        var tai = Convert(last, TimeScale.Tai, kernel!);
        Require(Convert(tai with { Nanoseconds = tai.Nanoseconds + 1 }, TimeScale.Utc, kernel!) == next,
            "negative leap nanosecond boundary");
        Reject(TimeConverter.Convert(skipped, TimeScale.Tai, kernel), TimeConversionError.InvalidUtcLabel);
        var et = Convert(last, TimeScale.Tdb, kernel!);
        Require(UtcFormatting.Format(et, kernel, UtcDisplay.IsoCalendar, 3).Text == "1972-07-01T00:00:00.000",
            "formatting rounds across the deleted second");
    }

    private static TimeValue Convert(TimeValue input, TimeScale target, LeapSecondsKernel kernel)
    {
        var result = TimeConverter.Convert(input, target, kernel);
        return result.Value ?? throw new InvalidOperationException($"Time conversion failed: {result.Error}");
    }

    private static void Reject(TimeConversionResult result, TimeConversionError error) =>
        Require(result.Error == error && result.Value is null && result.Replay is null, $"expected {error}, got {result.Error}");

    private static void Require(bool condition, string check)
    {
        if (!condition) throw new InvalidOperationException($"Time check failed: {check}");
    }
}
