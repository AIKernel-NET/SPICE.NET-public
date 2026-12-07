using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SpiceNet.Core;

internal sealed class De440sWorkload
{
    internal const int EpochCount = 10_000;
    internal const string AssetSha256 = "C1C7FEEAB882263FC493A9D5A5B2DDD71B54826CDF65D8D17A76126B260A49F2";
    private const int FileBytes = 32_726_016;
    internal SpkKernel Kernel { get; }
    internal ImmutableArray<SpkQuery> Queries { get; }
    internal int StateCount => Queries.Length;
    internal const int LogicalPayloadBytesPerState = 3 * sizeof(int) + 7 * sizeof(double);

    internal De440sWorkload(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length != FileBytes) throw new InvalidDataException("Wrong DE440s asset length.");
        byte[] bytes = new byte[FileBytes];
        stream.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != AssetSha256)
            throw new InvalidDataException("DE440s asset differs from the official SHA-256 pin.");
        Kernel = SpkKernel.Open(bytes);
        var inputs = ImmutableArray.CreateBuilder<SpkQuery>(EpochCount * 2);
        for (int i = 0; i < EpochCount; i++)
        {
            double et = i * 3600d;
            inputs.Add(new(301, 399, 1, et));
            inputs.Add(new(399, 301, 1, et));
        }
        Queries = inputs.MoveToImmutable();
    }

    internal ImmutableArray<SpkState> Evaluate(OrbitalEngineOptions options)
    {
        var result = Kernel.EvaluateBatch(Queries, options);
        if (!result.IsSuccess || result.FallbackCount != 0)
            throw new InvalidOperationException($"Unexpected DE440s failure or fallback: {result.ConditionViolation}.");
        return result.Outputs;
    }

    internal object Conditions(int warmup, int repetitions, int chunkSize)
    {
        var profile = new { operation = "SpkKernel.EvaluateBatch", frameNaifId = 1, frame = "J2000",
            correction = "geometric (NONE)", units = "km, km/s", time = "ET / TDB seconds past J2000",
            rowOrder = "ascending ET; at every epoch 301 relative to 399, then 399 relative to 301",
            failurePolicy = nameof(OrbitalFailurePolicy.StrictFailClosed) };
        var assets = new[] { new { file = "de440s.bsp", bytes = FileBytes, sha256 = AssetSha256,
            source = "https://naif.jpl.nasa.gov/pub/naif/generic_kernels/spk/planets/de440s.bsp" } };
        var etBytes = new byte[EpochCount * sizeof(double)];
        for (int i = 0; i < EpochCount; i++)
            BinaryPrimitives.WriteDoubleLittleEndian(etBytes.AsSpan(i * sizeof(double)), Queries[2 * i].Et);
        return new
        {
            workload = "DE440s Earth–Moon bidirectional geometric state",
            manifestDigestEncoding = "SHA-256 of compact System.Text.Json UTF-8, camelCase, properties in report order",
            profile, profileSha256 = Digest(profile), assets, assetSetSha256 = Digest(assets),
            timeGrid = new { count = EpochCount, first = Queries[0].Et, last = Queries[^1].Et, stepSeconds = 3600,
                sha256LittleEndianBinary64 = Convert.ToHexString(SHA256.HashData(etBytes)) },
            stateCount = StateCount, logicalPayloadBytesPerState = LogicalPayloadBytesPerState,
            hardware = new { processorsAvailable = Environment.ProcessorCount,
                cpu = CpuBrand(), RuntimeInformation.OSDescription,
                processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(), RuntimeInformation.FrameworkDescription },
            warmup, repetitions, chunkSize, timerFrequencyHz = Stopwatch.Frequency,
            coreAssemblySha256 = BinaryDigest(typeof(Vector3d)), runnerAssemblySha256 = BinaryDigest(typeof(De440sWorkload))
        };
    }

    private static string BinaryDigest(Type type) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(type.Assembly.Location)));

    private static readonly JsonSerializerOptions ManifestJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static string Digest<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, ManifestJson)));

    private static string? CpuBrand()
    {
        if (!X86Base.IsSupported || (uint)X86Base.CpuId(unchecked((int)0x80000000), 0).Eax < 0x80000004U)
            return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
        Span<byte> name = stackalloc byte[48];
        for (int i = 0; i < 3; i++)
        {
            var (a, b, c, d) = X86Base.CpuId(unchecked((int)0x80000002) + i, 0);
            var part = name[(16 * i)..];
            BinaryPrimitives.WriteInt32LittleEndian(part, a);
            BinaryPrimitives.WriteInt32LittleEndian(part[4..], b);
            BinaryPrimitives.WriteInt32LittleEndian(part[8..], c);
            BinaryPrimitives.WriteInt32LittleEndian(part[12..], d);
        }
        return Encoding.ASCII.GetString(name).Trim('\0', ' ');
    }
}
