using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SpiceNet.Core;

/// <summary>NAIF descriptor for one SPK segment, in file order. Addresses count 64-bit words starting at one.</summary>
public sealed record SpkSegment(int Target, int Center, int Frame, int Type, double StartEt, double EndEt,
    int FirstAddress, int LastAddress, string Name);

public sealed class SpkException(string code, string message) : FormatException(message)
{
    public string Code { get; } = code;
    public IterationLimitCause? IterationCause { get; }
    internal SpkException(IterationLimitCause cause) : this("IterationLimit", cause.ToString()) => IterationCause = cause;
}

/// <summary>Immutable DAF/SPK snapshot with native-frame segment evaluation.</summary>
public sealed partial class SpkKernel
{
    private const int RecordBytes = 1024;
    private const int WordsPerRecord = 128;
    private readonly byte[] data;
    private readonly bool little;
    private readonly Layout[] layouts;
    private readonly Lazy<SampleTable>?[] sampleTables;
    private readonly Lazy<DifferenceTable>?[] differenceTables;
    public IReadOnlyList<SpkSegment> Segments { get; }
    public string Sha256 { get; }

    public static SpkKernel Open(ReadOnlySpan<byte> bytes) => new(bytes.ToArray());

    private SpkKernel(byte[] contents)
    {
        data = contents;
        if (data.Length < 3 * RecordBytes || data.Length % RecordBytes != 0)
            throw Invalid("Expected a DAF/SPK file of complete 1024-byte records.");
        var identifier = data.AsSpan(0, 8);
        bool legacyDaf = identifier.SequenceEqual("NAIF/DAF"u8);
        if (!legacyDaf && !identifier.SequenceEqual("DAF/SPK "u8)) throw Invalid("Expected a DAF/SPK identifier.");

        little = Encoding.ASCII.GetString(data, 88, 8) switch
        {
            "LTL-IEEE" => true,
            "BIG-IEEE" => false,
            _ => throw new SpkException("UnsupportedSpkEncoding", "Expected LTL-IEEE or BIG-IEEE.")
        };
        if (IntAt(8) != 2 || IntAt(12) != 6)
            throw Invalid("SPK descriptors require two floating-point and six integer components.");
        // Pre-FTP-validation DAFs may have padding in this field; check the complete marker when present.
        ReadOnlySpan<byte> ftp = [70, 84, 80, 83, 84, 82, 58, 13, 58, 10, 58, 13, 10, 58,
            13, 0, 58, 129, 58, 16, 206, 58, 69, 78, 68, 70, 84, 80];
        var marker = data.AsSpan(699, ftp.Length);
        if (marker.ContainsAnyExcept((byte)0, (byte)32) && !marker.SequenceEqual(ftp))
            throw Invalid("The DAF FTP validation string is damaged.");

        int first = IntAt(76), last = IntAt(80), free = IntAt(84);
        int records = data.Length / RecordBytes;
        if (first < 2 || first >= records || last < 2 || last >= records ||
            free < 1 || free > data.Length / 8 + 1)
            throw Invalid("The DAF file record contains an invalid address.");
        var occupied = new List<(int First, int Last)> { (1, (first - 1) * WordsPerRecord) };
        var entries = new List<SpkSegment>();
        var visited = new HashSet<int>();
        int previous = 0, current = first;
        while (current != 0)
        {
            if (current < first || current >= records || !visited.Add(current))
                throw Invalid("Invalid or cyclic DAF summary record pointer.");
            int offset = (current - 1) * RecordBytes;
            occupied.Add(((current - 1) * WordsPerRecord + 1, (current + 1) * WordsPerRecord));
            int next = Natural(DoubleAt(offset)), back = Natural(DoubleAt(offset + 8));
            int count = Natural(DoubleAt(offset + 16));
            if (back != previous || count > 25 || (next == 0) != (current == last))
                throw Invalid("Inconsistent DAF summary links or descriptor count.");
            for (int i = 0; i < count; i++)
            {
                int descriptor = offset + 24 + 40 * i;
                double start = DoubleAt(descriptor), end = DoubleAt(descriptor + 8);
                int target = IntAt(descriptor + 16), center = IntAt(descriptor + 20);
                int frame = IntAt(descriptor + 24), type = IntAt(descriptor + 28);
                int from = IntAt(descriptor + 32), to = IntAt(descriptor + 36);
                if (!double.IsFinite(start) || !double.IsFinite(end) || start > end || target == center ||
                    frame == 0 || type <= 0 || from < 1 || from > to || to >= free)
                    throw Invalid("Invalid SPK segment descriptor.");
                var name = data.AsSpan(offset + RecordBytes + i * 40, 40);
                while (!name.IsEmpty && name[^1] is 0 or 32) name = name[..^1];
                foreach (byte character in name)
                    if (character is < 32 or > 126) throw Invalid("Non-printable SPK segment identifier.");
                entries.Add(new(target, center, frame, type, start, end, from, to, Encoding.ASCII.GetString(name)));
                occupied.Add((from, to));
            }
            previous = current;
            current = next;
        }
        occupied.Sort();
        int used = 0;
        foreach (var range in occupied)
        {
            if (range.First <= used || range.Last >= free)
                throw Invalid("DAF data and metadata addresses overlap or exceed the first free address.");
            used = range.Last;
        }
        Segments = entries.AsReadOnly();
        // The old generic ID also denotes CK. In a CK descriptor the fourth integer is
        // an angular-velocity flag (0 or 1). Require an unambiguous SPK descriptor.
        if (legacyDaf && !entries.Any(segment => segment.Type > 1))
            throw Invalid("Generic DAF has no unambiguous SPK descriptor.");
        layouts = new Layout[entries.Count];
        sampleTables = new Lazy<SampleTable>?[entries.Count];
        differenceTables = new Lazy<DifferenceTable>?[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Type is 2 or 3) layouts[i] = ReadLayout(entry);
            if (entry.Type is 8 or 13) sampleTables[i] = new(() => ReadSampleTable(entry));
            if (entry.Type == 21) differenceTables[i] = new(() => ReadDifferenceTable(entry));
        }
        Sha256 = Convert.ToHexString(SHA256.HashData(data));
    }

    private readonly record struct Layout(double InitialEt, double Interval, int Size, int Count, int Coefficients);

    private Layout ReadLayout(SpkSegment segment)
    {
        int length = segment.LastAddress - segment.FirstAddress + 1;
        if (length < 4) throw Invalid("Missing Chebyshev directory.");
        double init = Word(segment.LastAddress - 3), interval = Word(segment.LastAddress - 2);
        int size = Natural(Word(segment.LastAddress - 1)), count = Natural(Word(segment.LastAddress));
        int axes = segment.Type == 2 ? 3 : 6;
        if (!double.IsFinite(init) || !double.IsFinite(interval) || interval <= 0 ||
            count == 0 || size < 2 + axes || (size - 2) % axes != 0 ||
            (long)count * size + 4 != length)
            throw Invalid("Invalid Chebyshev record layout.");
        double stop = init + count * interval;
        // NAIF spkw02/spkw03 uses TOLSCL = 1e-13 for descriptor coverage vs. directory endpoints.
        double tolerance = 1e-13 * Math.Max(Math.Abs(segment.StartEt), Math.Abs(segment.EndEt));
        if (!double.IsFinite(stop) || stop <= init || init - segment.StartEt > tolerance || segment.EndEt - stop > tolerance)
            throw Invalid("Chebyshev records do not cover their descriptor.");
        for (int i = 0; i < count; i++)
        {
            int record = segment.FirstAddress + i * size;
            double midpoint = Word(record), radius = Word(record + 1);
            double expected = (init + i * interval) + interval / 2;
            // Different writer evaluation orders can round the centre by a few ULPs.
            double rounding = 4 * 2.220446049250313e-16 * Math.Max(Math.Abs(init) + i * interval, interval);
            if (!double.IsFinite(midpoint) || !double.IsFinite(radius) || !double.IsFinite(expected) ||
                radius <= 0 || radius != interval / 2 || Math.Abs(midpoint - expected) > rounding)
                throw Invalid("Chebyshev record midpoint or radius disagrees with its directory.");
        }
        return new(init, interval, size, count, (size - 2) / axes);
    }

    private static SpkException Invalid(string message) => new("InvalidSpk", message);

    private static int Natural(double number) =>
        double.IsFinite(number) && number >= 0 && number <= int.MaxValue && number == Math.Truncate(number) ?
            (int)number : throw Invalid("Expected a nonnegative integer in a DAF word.");

    private int IntAt(int offset) => little ? BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset)) :
        BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset));
    private double DoubleAt(int offset) => little ? BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(offset)) :
        BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(offset));
    private double Word(int address) => DoubleAt((address - 1) * 8);
}
