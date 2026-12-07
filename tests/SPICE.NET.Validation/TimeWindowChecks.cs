using System.Collections.Immutable;
using SpiceNet.Core;

internal static class TimeWindowChecks
{
    internal static void Run()
    {
        ImmutableArray<EtInterval> a = [new(23, 27), new(7, 11), new(1, 3)];
        ImmutableArray<EtInterval> b = [new(2, 4), new(8, 10), new(16, 18)];
        CheckIntervals(WindowOperation.Difference, a, b, [new(1, 2), new(7, 8), new(10, 11), new(23, 27)]);
        CheckIntervals(WindowOperation.Intersection, a, b, [new(2, 3), new(8, 10)]);
        CheckIntervals(WindowOperation.Union, a, b, [new(1, 4), new(7, 11), new(16, 18), new(23, 27)]);
        CheckIntervals(WindowOperation.Intersection, [new(0, 2)], [new(2, 3)], [new(2, 2)]);
        CheckIntervals(WindowOperation.Difference, [new(0, 2)], [new(1, 1)], [new(0, 2)]);
        CheckIntervals(WindowOperation.Difference, [new(1, 1), new(3, 3)], [new(1, 2)], [new(3, 3)]);
        CheckIntervals(WindowOperation.Difference, a, a, []);
        CheckIntervals(WindowOperation.Difference, [], a, []);
        CheckIntervals(WindowOperation.Union, [new(3, 4), new(2, 3), new(2, 2)], [], [new(2, 4)]);
        CheckIntervals(WindowOperation.Union, [new(-double.MaxValue, -1), new(1, double.MaxValue)], [],
            [new(-double.MaxValue, -1), new(1, double.MaxValue)]);
        var zero = CheckIntervals(WindowOperation.Union, [new(-0d, -0d)], [], [new(0, 0)]);
        Require(BitConverter.DoubleToInt64Bits(zero.Intervals!.Value[0].Start) == 0);
        foreach (var (query, expected) in new (ImmutableArray<EtInterval>, bool)[]
            { ([], true), ([new(1, 3), new(8, 8)], true), ([new(3, 7)], false) })
        {
            var value = TimeWindows.Evaluate(new(WindowOperation.Contains, a, query));
            Require(value.Included == expected && value.Intervals is null && value.Replay!.Reproduce().Included == expected);
        }
        foreach (var invalid in new EtInterval[] { new(3, 2), new(double.NaN, 0), new(0, double.PositiveInfinity) })
            Require(TimeWindows.Evaluate(new(WindowOperation.Union, [invalid], [])).Error == WindowError.InvalidWindow);
        Require(TimeWindows.Evaluate(new(WindowOperation.Contains, default, [])).Error == WindowError.InvalidWindow);
        Require(TimeWindows.Evaluate(new((WindowOperation)99, [], [])).Error == WindowError.InvalidOperation);
        var replay = zero.Replay!;
        Require((replay with { ExpectedOutputSha256 = new string('0', 64) }).Reproduce().Error == WindowError.ReplayMismatch);
        Require((replay with { SchemaVersion = 2 }).Reproduce().Error == WindowError.ReplayMismatch);
        Require((replay with { NumericRuntime = "other" }).Reproduce().Error == WindowError.ReplayMismatch);
        Console.WriteLine("PASS  closed ET windows, normalization, singleton/boundary difference, membership and replay");
    }

    private static WindowResult CheckIntervals(WindowOperation operation, ImmutableArray<EtInterval> left,
        ImmutableArray<EtInterval> right, ImmutableArray<EtInterval> expected)
    {
        var result = TimeWindows.Evaluate(new(operation, left, right));
        Require(result.Included is null && result.Intervals is { } rows && rows.SequenceEqual(expected));
        Require(result.Replay!.Reproduce().Intervals!.Value.SequenceEqual(expected));
        return result;
    }

    private static void Require(bool matched)
    {
        if (!matched) throw new InvalidOperationException("ET window check failed.");
    }
}
