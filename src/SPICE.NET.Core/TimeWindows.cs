using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace SpiceNet.Core;

/// <summary>Closed interval in TDB seconds past J2000. Equal endpoints represent one instant.</summary>
public readonly record struct EtInterval([property: JsonRequired] double Start, [property: JsonRequired] double End);

public enum WindowOperation { Union, Intersection, Difference, Contains }
public enum WindowError { InvalidWindow, InvalidOperation, ReplayMismatch }

public sealed record WindowRequest([property: JsonRequired] WindowOperation Operation,
    [property: JsonRequired] ImmutableArray<EtInterval> Left, [property: JsonRequired] ImmutableArray<EtInterval> Right);

public sealed record WindowReplay([property: JsonRequired] int SchemaVersion, [property: JsonRequired] string AlgorithmVersion,
    [property: JsonRequired] string NumericRuntime, [property: JsonRequired] WindowRequest Request,
    [property: JsonRequired] string ExpectedOutputSha256)
{
    public WindowResult Reproduce()
    {
        if (SchemaVersion != 1 || AlgorithmVersion != TimeWindows.AlgorithmVersion ||
            NumericRuntime != PropagationReplay.CurrentRuntime || ExpectedOutputSha256 is not { Length: 64 })
            return new(WindowError.ReplayMismatch);
        var result = TimeWindows.Evaluate(Request);
        return result.Replay?.ExpectedOutputSha256 == ExpectedOutputSha256 ? result : new(WindowError.ReplayMismatch);
    }
}

public sealed class WindowResult
{
    public bool IsSuccess => Error is null;
    public WindowError? Error { get; }
    public ImmutableArray<EtInterval>? Intervals { get; }
    public bool? Included { get; }
    public WindowReplay? Replay { get; }
    internal WindowResult(WindowError error) => Error = error;
    internal WindowResult(ImmutableArray<EtInterval>? intervals, bool? included, WindowReplay replay)
        => (Intervals, Included, Replay) = (intervals, included, replay);
}

/// <summary>Closed-window operations on finite ET endpoints. Difference returns the closure of the set difference.</summary>
public static class TimeWindows
{
    public const string AlgorithmVersion = "closed-et-windows/1";

    public static WindowResult Evaluate(WindowRequest? request)
    {
        if (request is null || request.Left.IsDefault || request.Right.IsDefault) return new(WindowError.InvalidWindow);
        if (!Enum.IsDefined(request.Operation)) return new(WindowError.InvalidOperation);
        if (!Valid(request.Left) || !Valid(request.Right)) return new(WindowError.InvalidWindow);
        var left = Normalize(request.Left);
        var right = Normalize(request.Right);
        ImmutableArray<EtInterval>? intervals = null;
        bool? included = null;
        switch (request.Operation)
        {
            case WindowOperation.Union: intervals = Union(left, right); break;
            case WindowOperation.Intersection: intervals = Intersection(left, right); break;
            case WindowOperation.Difference: intervals = Difference(left, right); break;
            case WindowOperation.Contains: included = Contains(left, right); break;
        }
        var replay = new WindowReplay(1, AlgorithmVersion, PropagationReplay.CurrentRuntime, request,
            OutputDigest(intervals, included));
        return new(intervals, included, replay);
    }

    private static bool Valid(ImmutableArray<EtInterval> rows) =>
        rows.All(x => double.IsFinite(x.Start) && double.IsFinite(x.End) && x.Start <= x.End);

    private static ImmutableArray<EtInterval> Normalize(ImmutableArray<EtInterval> rows)
    {
        var ordered = rows.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var result = ImmutableArray.CreateBuilder<EtInterval>();
        foreach (var item in ordered)
        {
            // Canonicalize the two representations of ET zero before storing or hashing it.
            Append(result, new(item.Start == 0 ? 0 : item.Start, item.End == 0 ? 0 : item.End));
        }
        return result.ToImmutable();
    }

    private static void Append(ImmutableArray<EtInterval>.Builder result, EtInterval item)
    {
        if (result.Count == 0 || result[^1].End < item.Start)
            result.Add(item);
        else if (item.End > result[^1].End)
            result[^1] = new(result[^1].Start, item.End);
    }

    private static ImmutableArray<EtInterval> Union(ImmutableArray<EtInterval> a, ImmutableArray<EtInterval> b)
    {
        var result = ImmutableArray.CreateBuilder<EtInterval>();
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
            Append(result, a[i].Start <= b[j].Start ? a[i++] : b[j++]);
        while (i < a.Length) Append(result, a[i++]);
        while (j < b.Length) Append(result, b[j++]);
        return result.ToImmutable();
    }

    private static ImmutableArray<EtInterval> Intersection(ImmutableArray<EtInterval> a, ImmutableArray<EtInterval> b)
    {
        var result = ImmutableArray.CreateBuilder<EtInterval>();
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            double start = Math.Max(a[i].Start, b[j].Start), end = Math.Min(a[i].End, b[j].End);
            if (start <= end) result.Add(new(start, end));
            if (a[i].End < b[j].End) i++;
            else j++;
        }
        return result.ToImmutable();
    }

    private static ImmutableArray<EtInterval> Difference(ImmutableArray<EtInterval> a, ImmutableArray<EtInterval> b)
    {
        var result = ImmutableArray.CreateBuilder<EtInterval>();
        int firstCut = 0;
        foreach (var interval in a)
        {
            while (firstCut < b.Length && b[firstCut].End < interval.Start) firstCut++;
            if (firstCut == b.Length || b[firstCut].Start > interval.End)
            {
                result.Add(interval);
                continue;
            }
            // Every positive-length surviving part contributes its closure. A covered singleton contributes nothing.
            double cursor = interval.Start;
            for (int j = firstCut; j < b.Length && b[j].Start <= interval.End; j++)
            {
                if (cursor < b[j].Start) Append(result, new(cursor, b[j].Start));
                cursor = Math.Max(cursor, b[j].End);
                if (cursor >= interval.End) break;
            }
            if (cursor < interval.End) Append(result, new(cursor, interval.End));
        }
        return result.ToImmutable();
    }

    private static bool Contains(ImmutableArray<EtInterval> a, ImmutableArray<EtInterval> b)
    {
        int i = 0;
        foreach (var interval in b)
        {
            while (i < a.Length && a[i].End < interval.Start) i++;
            if (i == a.Length || interval.Start < a[i].Start || interval.End > a[i].End) return false;
        }
        return true;
    }

    private static string OutputDigest(ImmutableArray<EtInterval>? intervals, bool? included)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // The tags distinguish a list (including an empty list) from either Boolean result.
        Span<byte> bytes = stackalloc byte[16];
        bytes[0] = included switch { true => 2, false => 1, null => 0 };
        hash.AppendData(bytes[..1]);
        if (intervals is { } rows)
            foreach (var interval in rows)
            {
                BinaryPrimitives.WriteDoubleBigEndian(bytes, interval.Start);
                BinaryPrimitives.WriteDoubleBigEndian(bytes[8..], interval.End);
                hash.AppendData(bytes);
            }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
