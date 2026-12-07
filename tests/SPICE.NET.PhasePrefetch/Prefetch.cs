extern alias released;
global using Vector3d = released::SpiceNet.Core.Vector3d;
global using IterationLimitCause = released::SpiceNet.Core.IterationLimitCause;
using System.Runtime.Intrinsics.X86;

namespace SpiceNet.Core;

public sealed partial class SpkKernel
{
    // The probe hints the first records on the two sides of a future query.
    // The evaluator still resolves the center chain and reports errors at the current sample.
    internal unsafe void Prefetch(in SpkQuery query)
    {
        if (!Sse.IsSupported || !double.IsFinite(query.Et) || query.FrameNaifId == 0 ||
            query.TargetNaifId == query.ObserverNaifId) return;

        int targetOffset = PrefetchRecordOffset(query.TargetNaifId, query.FrameNaifId, query.Et);
        int observerOffset = PrefetchRecordOffset(query.ObserverNaifId, query.FrameNaifId, query.Et);
        fixed (byte* snapshot = data)
        {
            if (targetOffset >= 0) Sse.Prefetch0(snapshot + targetOffset);
            if (observerOffset >= 0 && observerOffset != targetOffset) Sse.Prefetch0(snapshot + observerOffset);
        }
    }

    internal int PrefetchRecordOffset(int body, int frame, double et)
    {
        int index = FindSegment(body, et);
        if (index < 0) return -1;
        var segment = Segments[index];
        if (segment.Frame != frame || segment.Type is not (2 or 3)) return -1;

        // Match EvaluateSegment at internal record boundaries and at the final inclusive endpoint.
        var layout = layouts[index];
        int recordIndex = (int)Math.Clamp(Math.Floor((et - layout.InitialEt) / layout.Interval), 0, layout.Count - 1);
        int recordAddress = segment.FirstAddress + recordIndex * layout.Size;
        return (recordAddress - 1) * sizeof(double);
    }
}
