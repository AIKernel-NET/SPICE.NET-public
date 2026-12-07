namespace SpiceNet.Core;

/// <summary>Geometric position and velocity in the selected NAIF frame, at one ET/TDB epoch.</summary>
public readonly record struct SpkState(Vector3d PositionKm, Vector3d VelocityKmPerSecond);

public sealed partial class SpkKernel
{
    /// <summary>Evaluate one segment relative to its own center in its native frame; both descriptor endpoints are included.</summary>
    public SpkState EvaluateSegment(int segmentIndex, double et)
    {
        if ((uint)segmentIndex >= (uint)Segments.Count)
            throw new ArgumentOutOfRangeException(nameof(segmentIndex));
        ValidateTime(et);
        var segment = Segments[segmentIndex];
        if (et < segment.StartEt || et > segment.EndEt)
            throw new SpkException("OutsideSpkCoverage", $"ET {et:R} is outside segment {segmentIndex}.");
        if (sampleTables[segmentIndex] is { } samples) return Interpolate(segment, samples.Value, et);
        if (differenceTables[segmentIndex] is { } differences) return EvaluateDifferences(segment, differences.Value, et);
        if (segment.Type is not (2 or 3))
            throw new SpkException("UnsupportedSpkType", $"Segment {segmentIndex} has SPK type {segment.Type}.");

        var layout = layouts[segmentIndex];
        // An internal boundary belongs to the next record. At the final endpoint use the final record.
        int index = (int)Math.Clamp(Math.Floor((et - layout.InitialEt) / layout.Interval), 0, layout.Count - 1);
        int record = segment.FirstAddress + index * layout.Size;
        double radius = Word(record + 1), x = (et - Word(record)) / radius;
        Span<double> position = stackalloc double[3], velocity = stackalloc double[3];
        for (int axis = 0; axis < 3; axis++)
        {
            int coefficients = record + 2 + axis * layout.Coefficients;
            var polynomial = SumChebyshev(coefficients, layout.Coefficients, x, segment.Type == 2);
            position[axis] = polynomial.Value;
            velocity[axis] = segment.Type == 2 ? polynomial.Derivative / radius :
                SumChebyshev(coefficients + 3 * layout.Coefficients, layout.Coefficients, x, false).Value;
        }
        return Checked(new(new(position[0], position[1], position[2]), new(velocity[0], velocity[1], velocity[2])));
    }

    // Direct unoptimized reference: T0 = 1, T1 = x, Tn = 2*x*T(n-1) - T(n-2).
    // For Type 2 differentiate that recurrence in x; the caller applies dx/dET = 1/radius.
    private (double Value, double Derivative) SumChebyshev(int start, int count, double x, bool differentiate)
    {
        double value = Word(start), derivative = 0;
        double previous = 1, current = x, previousSlope = 0, currentSlope = 1;
        for (int degree = 1; degree < count; degree++)
        {
            double coefficient = Word(start + degree);
            value += coefficient * current;
            if (differentiate)
            {
                derivative += coefficient * currentSlope;
                (previousSlope, currentSlope) = (currentSlope, 2 * current + 2 * x * currentSlope - previousSlope);
            }
            (previous, current) = (current, 2 * x * current - previous);
        }
        return (value, derivative);
    }

    /// <summary>Compute target relative to observer along their common center chain in one file and native frame.
    /// Uses geometric states, NAIF within-file segment priority, and ET seconds past J2000 TDB.</summary>
    public SpkState Evaluate(int target, int observer, int frame, double et)
    {
        ValidateTime(et);
        if (frame == 0) throw new SpkException("InvalidQuery", "A nonzero NAIF frame ID is required.");
        if (target == observer) return default;
        var targetPath = new CenterPath(target, stackalloc (int, int)[8]);
        var observerPath = new CenterPath(observer, stackalloc (int, int)[8]);
        int targetEdgesUsed = ResolvePaths(target, observer, et, ref targetPath, ref observerPath);
        SpkState targetState = SumPath(targetPath, targetEdgesUsed, frame, et);
        SpkState observerState = SumPath(observerPath, observerPath.Count, frame, et);
        return Checked(new(Subtract(targetState.PositionKm, observerState.PositionKm),
            Subtract(targetState.VelocityKmPerSecond, observerState.VelocityKmPerSecond)));
    }

    private int ResolvePaths(int target, int observer, double et, scoped ref CenterPath targetPath,
        scoped ref CenterPath observerPath)
    {
        int current = target;
        bool cyclicTarget = false;
        while (current != observer)
        {
            int edge = FindSegment(current, et);
            if (edge < 0) break;
            current = Segments[edge].Center;
            if (!targetPath.TryAppend(current, edge)) { cyclicTarget = true; break; }
        }

        current = observer;
        int targetEdgesUsed;
        while ((targetEdgesUsed = targetPath.DepthOf(current)) < 0)
        {
            int edge = FindSegment(current, et);
            if (edge < 0)
            {
                if (cyclicTarget) throw Invalid("Cycle in the SPK target center chain.");
                throw new SpkException("OutsideSpkCoverage", $"No common center for bodies {target} and {observer} at ET {et:R}.");
            }
            current = Segments[edge].Center;
            if (!observerPath.TryAppend(current, edge)) throw Invalid("Cycle in the SPK observer center chain.");
        }

        return targetEdgesUsed;
    }

    // Inspect the two paths only up to their first common center. Native SPICE can
    // rotate a supported segment into J2000 even when its descriptor uses another frame.
    private bool CheckNativePath(int target, int observer, double et)
    {
        var targetPath = new CenterPath(target, stackalloc (int, int)[8]);
        var observerPath = new CenterPath(observer, stackalloc (int, int)[8]);
        int count = ResolvePaths(target, observer, et, ref targetPath, ref observerPath);
        bool targetInJ2000 = CheckEdges(targetPath, count);
        bool observerInJ2000 = CheckEdges(observerPath, observerPath.Count);
        return targetInJ2000 && observerInJ2000;

        bool CheckEdges(CenterPath path, int length)
        {
            bool j2000 = true;
            for (int i = 0; i < length; i++)
            {
                int index = path.EdgeAt(i);
                var segment = Segments[index];
                if (segment.Type is not (2 or 3 or 8 or 13 or 21))
                    throw new SpkException("UnsupportedSpkType", $"Selected segment has SPK type {segment.Type}.");
                if (sampleTables[index] is { } samples) _ = samples.Value;
                if (differenceTables[index] is { } differences) _ = differences.Value;
                j2000 &= segment.Frame == 1;
            }
            return j2000;
        }
    }

    private int FindSegment(int body, double et)
    {
        for (int i = Segments.Count - 1; i >= 0; i--)
        {
            var segment = Segments[i];
            if (segment.Target == body && segment.StartEt <= et && et <= segment.EndEt) return i;
        }
        return -1;
    }

    // Depth zero is the initial body. Edge n leads to the body at depth n+1.
    // Beyond the inline capacity, retain indexed membership and unbounded path length.
    private ref struct CenterPath
    {
        private readonly int origin;
        private readonly Span<(int Body, int Edge)> inline;
        private Dictionary<int, int>? depths;
        private List<int>? extraEdges;
        public int Count { get; private set; }

        public CenterPath(int origin, Span<(int Body, int Edge)> inline)
        {
            this.origin = origin;
            this.inline = inline;
        }

        public int DepthOf(int body)
        {
            if (body == origin) return 0;
            if (depths is not null) return depths.GetValueOrDefault(body, -1);
            for (int i = 0; i < Count; i++)
                if (inline[i].Body == body) return i + 1;
            return -1;
        }

        public bool TryAppend(int body, int edge)
        {
            if (Count < inline.Length)
            {
                if (DepthOf(body) >= 0) return false;
                inline[Count++] = (body, edge);
                return true;
            }
            if (depths is null)
            {
                depths = new() { [origin] = 0 };
                for (int i = 0; i < inline.Length; i++) depths.Add(inline[i].Body, i + 1);
                extraEdges = [];
            }
            if (!depths.TryAdd(body, Count + 1)) return false;
            extraEdges!.Add(edge);
            Count++;
            return true;
        }

        public int EdgeAt(int index) => index < inline.Length ? inline[index].Edge : extraEdges![index - inline.Length];
    }

    private SpkState SumPath(CenterPath path, int count, int frame, double et)
    {
        SpkState result = default;
        for (int i = 0; i < count; i++)
        {
            int index = path.EdgeAt(i);
            if (Segments[index].Frame != frame)
                throw new SpkException("UnsupportedSpkFrame", $"Segment {index} uses frame {Segments[index].Frame}; requested frame {frame}.");
            var step = EvaluateSegment(index, et);
            result = new(Add(result.PositionKm, step.PositionKm), Add(result.VelocityKmPerSecond, step.VelocityKmPerSecond));
        }
        return result;
    }

    private static void ValidateTime(double et)
    {
        if (!double.IsFinite(et)) throw new SpkException("InvalidSpkEpoch", "ET must be finite.");
    }

    private static SpkState Checked(SpkState state)
    {
        if (!Finite(state.PositionKm) || !Finite(state.VelocityKmPerSecond))
            throw new SpkException("SpkNumericalRange", "SPK evaluation produced a nonfinite state.");
        return state;
    }

    private static bool Finite(Vector3d v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);
    private static Vector3d Add(Vector3d a, Vector3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    private static Vector3d Subtract(Vector3d a, Vector3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
}
