using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SpiceNet.Core;

internal static class SpkChecks
{
    public static void Run()
    {
        foreach (bool little in new[] { true, false })
        {
            var bytes = Fixture(little);
            var kernel = SpkKernel.Open(bytes);
            Require(Convert.ToHexString(SHA256.HashData(bytes)) == kernel.Sha256, "source SHA");
            Array.Clear(bytes);  // The caller may reuse its input buffer.
            Require(kernel.Segments.Count == 4 && kernel.Segments[3].Name == "EMB refinement", "linked summary/name records");
            foreach (double et in new[] { -4.0, -3.0, -2.0, -1.0, 0.0, 2.5, 4.0 })
            {
                // Independent power-basis polynomial and analytic derivative, evaluated in dyadic arithmetic.
                double u = et < 0 ? (et + 2) / 2 : (et - 2) / 2;
                double x = (et < 0 ? 100 : 900) - 3 + u * (-13 + u * (6 + u * 20));
                double dx = (-13 + 12 * u + 60 * u * u) / 2;
                SpkState expected = new(new(x, 2 * x, -x), new(dx, 2 * dx, -dx));
                Equal(expected, kernel.EvaluateSegment(0, et));
                Equal(expected, kernel.Evaluate(3, 0, 1, et));
            }
            foreach (double et in new[] { 1.0, 1.5, 2.0 })
                Equal(new(new(5000, 6000, 7000), default), kernel.Evaluate(3, 0, 1, et));

            double s = 2.0 / 4; // Type 3 domain [-4,+4]; independent velocity polynomials.
            SpkState moon = new(new(20 + 8 * s, -4 + 3 * s, 7 - 6 * s), new(1 + 4 * s, 3 - 2 * s, -8 + s));
            Equal(moon, kernel.Evaluate(301, 3, 1, 2));
            Equal(new(new(14, -22.5, -26), moon.VelocityKmPerSecond), kernel.Evaluate(301, 399, 1, 2));
            Equal(new(new(-14, 22.5, 26), new(-3, -2, 7.5)), kernel.Evaluate(399, 301, 1, 2));
            Equal(new(new(5024, 5997.5, 7004), moon.VelocityKmPerSecond), kernel.Evaluate(301, 0, 1, 2));
            Equal(default, kernel.Evaluate(399, 399, 1, 2));
            Reject("InvalidSpkEpoch", () => kernel.Evaluate(301, 0, 1, double.NaN));
            Reject("OutsideSpkCoverage", () => kernel.Evaluate(3, 0, 1, Math.BitIncrement(4)));
            Reject("OutsideSpkCoverage", () => kernel.Evaluate(3, 10, 1, 0));
            Reject("UnsupportedSpkFrame", () => kernel.Evaluate(301, 399, 17, 2));
            CheckLongPaths(little);
        }
        void BadHeader(Action<byte[]> change)
        {
            var invalid = Fixture();
            change(invalid);
            Reject("InvalidSpk", () => SpkKernel.Open(invalid));
        }
        BadHeader(a => Int(a, 8, 1));
        BadHeader(a => a[710] ^= 1);
        BadHeader(a => Double(a, 1024, 2));                  // Cyclic summary.
        BadHeader(a => Double(a, 1024, -1));                 // Negative record pointer.
        BadHeader(a => Double(a, 4096 + 8, 0));             // Broken back-link.
        BadHeader(a => Double(a, 1024 + 16, 25.5));          // Fractional descriptor count.
        BadHeader(a => Int(a, 1024 + 24 + 32, 257));        // Segment points into names.
        BadHeader(a => Int(a, 1024 + 24 + 32, -1));         // One-based signed DAF address.
        BadHeader(a => Int(a, 1024 + 24 + 36, int.MaxValue));
        BadHeader(a => Int(a, 1024 + 24 + 40 + 32, 400));   // Overlapping data.
        BadHeader(a => Int(a, 84, 500));
        BadHeader(a => Double(a, (416 - 1) * 8, 2.5));     // Fractional record count.
        BadHeader(a => Double(a, (415 - 1) * 8, 16));      // Wrong stride.
        BadHeader(a => Double(a, (386 - 1) * 8, 0));       // Zero first radius.
        BadHeader(a => Double(a, (399 - 1) * 8, 3));       // Second record is shifted.
        BadHeader(a => Double(a, 1024 + 24 + 8, 9));       // Descriptor beyond directory.
        Reject("InvalidSpk", () => SpkKernel.Open(Fixture().AsSpan(0, 3072)));
        var data = Fixture();
        data[88] = (byte)'V';
        Reject("UnsupportedSpkEncoding", () => SpkKernel.Open(data));
        data = Fixture();
        Int(data, 1024 + 24 + 40 + 16, -301);              // Negative NAIF body IDs retain their sign.
        var signed = SpkKernel.Open(data);
        Equal(new(new(14, -22.5, -26), new(3, 2, -7.5)), signed.Evaluate(-301, 399, 1, 2));
        Reject("OutsideSpkCoverage", () => signed.Evaluate(301, 399, 1, 2));
        data = Fixture();
        Int(data, 4096 + 24 + 28, 9);
        var unsupported = SpkKernel.Open(data);
        Reject("UnsupportedSpkType", () => unsupported.Evaluate(3, 0, 1, 2)); // No fallback from a higher-priority type.
        Equal(new(new(14, -22.5, -26), new(3, 2, -7.5)), unsupported.Evaluate(301, 399, 1, 2));
        data = Fixture();
        Int(data, 4096 + 24 + 24, 17);
        var otherFrame = SpkKernel.Open(data);
        Reject("UnsupportedSpkFrame", () => otherFrame.Evaluate(3, 0, 1, 2));
        data = Fixture();
        Int(data, 1024 + 24 + 20, 301);
        var cycle = SpkKernel.Open(data);
        Reject("InvalidSpk", () => cycle.Evaluate(3, 0, 1, -2));
        data = Fixture();
        Double(data, (387 - 1) * 8, double.NaN);
        var nonfinite = SpkKernel.Open(data);
        Reject("SpkNumericalRange", () => nonfinite.Evaluate(3, 0, 1, -2));
        Console.WriteLine("PASS  SPK Type 2/3: two IEEE byte orders, polynomial oracle, lunar/planetary centers, boundaries, segment priority and malformed DAFs");
    }

    private static void CheckLongPaths(bool little)
    {
        // 11 -> ... -> 1 -> 0 and 110 -> ... -> 101 -> 3. At ET 2, a higher
        // priority descriptor changes 1 -> 0 into 1 -> 11, closing a long cycle.
        byte[] data = new byte[5 * 1024];
        Fixture(little).AsSpan(0, 1024).CopyTo(data);
        Int(data, 80, 2, little);
        int count = 0, address = 385;
        void AddSegment(int body, int center, double start)
        {
            int ds = 1024 + 24 + 40 * count++;
            Double(data, ds, start, little);
            Double(data, ds + 8, 4, little);
            int[] descriptor = [body, center, 1, 2, address, address + 8];
            for (int i = 0; i < descriptor.Length; i++) Int(data, ds + 16 + 4 * i, descriptor[i], little);
            double[] words = [0, 4, 1, 2, 3, -4, 8, 5, 1];
            foreach (double word in words) Double(data, 8 * (address++ - 1), word, little);
        }
        for (int id = 1; id <= 11; id++) AddSegment(id, id - 1, -4);
        for (int id = 101; id <= 110; id++) AddSegment(id, id == 101 ? 3 : id - 1, -4);
        AddSegment(1, 11, 2);
        Int(data, 84, address, little);
        Double(data, 1024 + 16, count, little);
        var kernel = SpkKernel.Open(data);
        SpkState State(int edges) => new(new(edges, 2 * edges, 3 * edges), default);
        Equal(State(11), kernel.Evaluate(11, 0, 1, 0));
        Equal(State(-11), kernel.Evaluate(0, 11, 1, 0));
        Equal(State(-2), kernel.Evaluate(11, 110, 1, 0));
        Equal(State(2), kernel.Evaluate(110, 11, 1, 0));
        Equal(State(-2), kernel.Evaluate(11, 110, 1, 2)); // Intersection is reached before the cycle matters.
        Equal(State(8), kernel.Evaluate(11, 3, 1, 2));
        Equal(default, kernel.Evaluate(110, 110, 1, 4));
        Reject("InvalidSpk", () => kernel.Evaluate(11, 0, 1, 2));
        Reject("InvalidSpk", () => kernel.Evaluate(0, 11, 1, 2));
        Reject("OutsideSpkCoverage", () => kernel.Evaluate(11, 200, 1, 0));
        Reject("UnsupportedSpkFrame", () => kernel.Evaluate(110, 11, 2, 0));
    }

    // A standard physical-record DAF: header, summary, names, data, summary, names, data.
    // First three segments fit in record 4; a fourth higher-priority segment lives in record 7.
    internal static byte[] Fixture(bool little = true)
    {
        byte[] bytes = new byte[7 * 1024];
        "DAF/SPK "u8.CopyTo(bytes);
        (little ? "LTL-IEEE"u8 : "BIG-IEEE"u8).CopyTo(bytes.AsSpan(88));
        ReadOnlySpan<byte> marker = [70,84,80,83,84,82,58,13,58,10,58,13,10,58,13,0,58,129,58,16,206,58,69,78,68,70,84,80];
        marker.CopyTo(bytes.AsSpan(699));
        Int(bytes, 8, 2, little);
        Int(bytes, 12, 6, little);
        Int(bytes, 76, 2, little);
        Int(bytes, 80, 5, little);
        Double(bytes, 1024, 5, little);
        Double(bytes, 1024 + 16, 3, little);
        Double(bytes, 4096 + 8, 2, little);
        Double(bytes, 4096 + 16, 1, little);
        int address = 385;
        void Segment(int summary, int index, string name, int target, int center, int type, double lo, double hi, double[] data)
        {
            int offset = (summary - 1) * 1024 + 24 + index * 40;
            Double(bytes, offset, lo, little);
            Double(bytes, offset + 8, hi, little);
            int[] fields = [target, center, 1, type, address, address + data.Length - 1];
            for (int i = 0; i < fields.Length; i++) Int(bytes, offset + 16 + i * 4, fields[i], little);
            Encoding.ASCII.GetBytes(name.PadRight(40)).CopyTo(bytes, summary * 1024 + index * 40);
            foreach (double value in data) Double(bytes, (address++ - 1) * 8, value, little);
        }
        Segment(2, 0, "EMB polynomial", 3, 0, 2, -4, 4,
            [-2, 2, 100, 2, 3, 5, 200, 4, 6, 10, -100, -2, -3, -5,
              2, 2, 900, 2, 3, 5, 1800, 4, 6, 10, -900, -2, -3, -5, -4, 4, 14, 2]);
        Segment(2, 1, "Moon", 301, 3, 3, -4, 4,
            [0, 4, 20, 8, -4, 3, 7, -6, 1, 4, 3, -2, -8, 1, -4, 8, 14, 1]);
        Segment(2, 2, "Earth", 399, 3, 2, -4, 4, [0, 4, 10, 20, 30, -4, 8, 5, 1]);
        address = 769;
        Segment(5, 0, "EMB refinement", 3, 0, 2, 1, 2, [0, 4, 5000, 6000, 7000, -4, 8, 5, 1]);
        Int(bytes, 84, address, little);
        return bytes;
    }

    private static void Int(byte[] b, int offset, int value, bool little = true)
    {
        if (little) BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(offset), value);
        else BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(offset), value);
    }
    private static void Double(byte[] b, int offset, double value, bool little = true)
    {
        if (little) BinaryPrimitives.WriteDoubleLittleEndian(b.AsSpan(offset), value);
        else BinaryPrimitives.WriteDoubleBigEndian(b.AsSpan(offset), value);
    }
    private static void Reject(string code, Action action)
    {
        try { action(); }
        catch (SpkException ex) when (ex.Code == code) { return; }
        throw new InvalidOperationException($"Expected SPK rejection {code}.");
    }
    private static void Equal(SpkState expected, SpkState actual) => Require(expected == actual, $"expected {expected}, got {actual}");
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("SPK: " + message);
    }
}
