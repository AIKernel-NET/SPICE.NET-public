namespace SpiceNet.Core;

public sealed partial class SpkKernel
{
    private readonly record struct SampleTable(int Count, int Window, int TimeAddress, double Start, double Step);

    private SampleTable ReadSampleTable(SpkSegment s)
    {
        int length = s.LastAddress - s.FirstAddress + 1;
        bool uniform = s.Type == 8;
        if (length < (uniform ? 4 : 2)) throw Invalid("Missing SPK sample directory.");
        int count = Natural(Word(s.LastAddress)), order = Natural(Word(s.LastAddress - 1));
        // The last-but-one word is degree for type 8 and (degree-1)/2 for type 13.
        if (count == 0 || order >= count || (uniform ? order is < 1 or > 27 : order > 13))
            throw Invalid("Invalid SPK interpolation window.");
        int directories = (count - 1) / 100;
        if (length != (uniform ? 6L * count + 4 : 7L * count + directories + 2))
            throw Invalid("SPK sample count disagrees with segment length.");
        int times = s.FirstAddress + 6 * count;
        double start = Word(times);
        double step = uniform ? Word(times + 1) : 0;
        double last = uniform ? start + (count - 1) * step : Word(times + count - 1);
        if (!double.IsFinite(start) || !double.IsFinite(last) || uniform && !(step > 0 && double.IsFinite(step)) ||
            s.StartEt < start || s.EndEt > last) throw Invalid("Invalid SPK sample coverage.");
        if (!uniform)
        {
            double previous = double.NegativeInfinity;
            for (int i = 0; i < count; i++)
            {
                double time = Word(times + i);
                if (!double.IsFinite(time) || time <= previous) throw Invalid("Unordered SPK sample times.");
                previous = time;
            }
            for (int i = 0; i < directories; i++)
                if (Word(times + count + i) != Word(times + 100 * (i + 1) - 1))
                    throw Invalid("Invalid SPK sample directory epoch.");
        }
        return new(count, order + 1, times, start, step);
    }

    private int SampleWindow(SampleTable table, double et)
    {
        int center;
        if (table.Step > 0)
        {
            double index = (et - table.Start) / table.Step;
            center = (int)Math.Floor(index + (table.Window % 2 == 1 ? 0.5 : 0));
        }
        else
        {
            int lo = 0, hi = table.Count - 1;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (Word(table.TimeAddress + mid) < et) lo = mid + 1;
                else hi = mid;
            }
            center = Math.Max(0, lo - 1);
            if (table.Window % 2 == 1 && et - Word(table.TimeAddress + center) >= Word(table.TimeAddress + lo) - et)
                center = lo;
        }
        return Math.Clamp(center - (table.Window - 1) / 2, 0, table.Count - table.Window);
    }

    private SpkState Interpolate(SpkSegment segment, SampleTable table, double et)
    {
        int first = SampleWindow(table, et);
        bool hermite = segment.Type == 13;
        int size = hermite ? 2 * table.Window : table.Window;
        Span<double> times = stackalloc double[size], values = stackalloc double[size], rates = stackalloc double[size];
        Span<double> state = stackalloc double[6];
        for (int i = 0; i < size; i++)
            times[i] = hermite ? Word(table.TimeAddress + first + i / 2) : table.Start + (first + i) * table.Step;
        for (int axis = 0; axis < (hermite ? 3 : 6); axis++)
        {
            for (int i = 0; i < size; i++)
            {
                int address = segment.FirstAddress + 6 * (first + (hermite ? i / 2 : i)) + axis;
                values[i] = Word(address);
                rates[i] = 0;
            }
            // Neville interpolation; duplicate abscissae supply the tangent in Hermite's first column.
            for (int width = 1; width < size; width++)
                for (int i = 0; i < size - width; i++)
                {
                    double left = times[i], right = times[i + width], interval = right - left;
                    if (hermite && width == 1 && i % 2 == 0)
                    {
                        rates[i] = Word(segment.FirstAddress + 6 * (first + i / 2) + axis + 3);
                        values[i] += (et - left) * rates[i];
                    }
                    else
                    {
                        double a = right - et, b = et - left;
                        if (hermite) rates[i] = (a * rates[i] + b * rates[i + 1] + (values[i + 1] - values[i])) / interval;
                        values[i] = (a * values[i] + b * values[i + 1]) / interval;
                    }
                }
            state[axis] = values[0];
            if (hermite) state[axis + 3] = rates[0];
        }
        return Checked(new(new(state[0], state[1], state[2]), new(state[3], state[4], state[5])));
    }
}
