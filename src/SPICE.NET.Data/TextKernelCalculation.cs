using System.Text.Json;
using System.Text.Json.Serialization;
using SpiceNet.Core;

namespace SpiceNet.Data;

public enum TextKernelOperation
{
    // Numeric identities 0..11 are part of the schema 1 digest.
    Unspecified = -1, Variable = 0, Radii = 1, GM = 2, PoleRa = 3, PoleDec = 4, PrimeMeridian = 5,
    EncodeClock = 6, DecodeClock = 7, TicksToEt = 8, EtToTicks = 9, ClockToEt = 10, EtToClock = 11,
    EvaluatePoleRa, EvaluatePoleDec, EvaluatePrimeMeridian, J2000ToIau, IauToJ2000
}

public sealed record TextKernelQuery(TextKernelOperation Operation = TextKernelOperation.Unspecified, string? Name = null, int? Body = null,
    int? Spacecraft = null, double? Number = null, string? Reading = null)
{
    internal bool HasValidShape() => Operation switch
    {
        TextKernelOperation.Variable => !string.IsNullOrWhiteSpace(Name) && Body == null && Spacecraft == null &&
            Number == null && Reading == null,
        TextKernelOperation.Radii or TextKernelOperation.GM or TextKernelOperation.PoleRa or
        TextKernelOperation.PoleDec or TextKernelOperation.PrimeMeridian => Body != null && Name == null &&
            Spacecraft == null && Number == null && Reading == null,
        TextKernelOperation.EvaluatePoleRa or TextKernelOperation.EvaluatePoleDec or
        TextKernelOperation.EvaluatePrimeMeridian or TextKernelOperation.J2000ToIau or TextKernelOperation.IauToJ2000 =>
            Body != null && Name == null && Spacecraft == null &&
            Number is double seconds && double.IsFinite(seconds) && Reading == null,
        TextKernelOperation.EncodeClock or TextKernelOperation.ClockToEt => Spacecraft != null && Name == null &&
            Body == null && Number == null && Reading != null,
        TextKernelOperation.DecodeClock or TextKernelOperation.TicksToEt or TextKernelOperation.EtToTicks or
        TextKernelOperation.EtToClock => Spacecraft != null && Name == null && Body == null &&
            Number is double time && double.IsFinite(time) && Reading == null,
        _ => false
    };
}

public sealed record TextKernelLimits(int PerAssetBytes, int OrderedBytes)
{
    public const int DefaultBytes = (int)DbSetManager.DefaultMaxSetBytes;
    internal bool Valid => PerAssetBytes is > 0 and <= DefaultBytes && OrderedBytes is > 0 and <= DefaultBytes;
}

public sealed record TextKernelCalculationReplay(int SchemaVersion, string AlgorithmVersion, DbSetReplay Database,
    TextKernelSelection Selection, ResolvedTextKernel[] ResolvedMembers, TextKernelQuery Query, string ExpectedSha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextKernelLimits? Limits { get; init; }

    public TextKernelCalculationResult Reproduce(long maxSetBytes = DbSetManager.DefaultMaxSetBytes)
    {
        if (SchemaVersion is < 1 or > 5 || Database is null || Query is null || Selection is null || ResolvedMembers is null ||
            (SchemaVersion >= 4) != TextKernelCalculation.IsOrientation(Query.Operation) ||
            (SchemaVersion == 1 ? Limits != null || Query.Operation is < TextKernelOperation.Variable or > TextKernelOperation.EtToClock
                : Limits?.Valid != true) ||
            AlgorithmVersion != TextKernelCalculation.Algorithm(Query.Operation, SchemaVersion))
            return new("InvalidReplay");
        var result = TextKernelCalculation.Calculate(Database, Selection, Query, maxSetBytes, Limits, SchemaVersion);
        if (result.Error != null) return result;
        var actual = result.Replay!;
        if (actual.ResolvedMembers.Length != ResolvedMembers.Length ||
            !DbSetFormat.SameDigest(actual.ExpectedSha256, ExpectedSha256)) return new("ReplayMismatch");
        for (int i = 0; i < actual.ResolvedMembers.Length; i++)
            if (ResolvedMembers[i]?.Role != actual.ResolvedMembers[i].Role ||
                !DbSetFormat.Matches(ResolvedMembers[i].Pin, actual.ResolvedMembers[i].Pin))
                return new("ReplayMismatch");
        return result;
    }
}

public sealed record TextKernelCalculationResult(string? Error = null, string? Detail = null,
    KernelVariable? Value = null, TextKernelCalculationReplay? Replay = null);

public static class TextKernelCalculation
{
    internal static bool IsOrientation(TextKernelOperation? operation) =>
        operation is TextKernelOperation.J2000ToIau or TextKernelOperation.IauToJ2000;

    private static readonly JsonSerializerOptions NamedQuery = new()
    {
        Converters = { new JsonStringEnumConverter<TextKernelOperation>(allowIntegerValues: false) }
    };

    internal static string Algorithm(TextKernelOperation operation, int schema)
    {
        if (IsOrientation(operation)) return schema == 4 ? "meridian-iau-rotation/1" : "meridian-iau-rotation/2";
        string family = operation switch
        {
            TextKernelOperation.Variable => "meridian-text-pool",
            >= TextKernelOperation.EncodeClock and <= TextKernelOperation.EtToClock => "meridian-sclk-type1",
            _ => "meridian-text-pck"
        };
        return family + "/" + schema.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public static TextKernelCalculationResult Evaluate(DbSetReplay database, TextKernelSelection selection,
        TextKernelQuery query, long maxSetBytes = DbSetManager.DefaultMaxSetBytes) =>
        Evaluate(database, selection, query, new(TextKernelLimits.DefaultBytes, TextKernelLimits.DefaultBytes), maxSetBytes);

    public static TextKernelCalculationResult Evaluate(DbSetReplay database, TextKernelSelection selection,
        TextKernelQuery query, TextKernelLimits? limits, long maxSetBytes = DbSetManager.DefaultMaxSetBytes) =>
        Calculate(database, selection, query, maxSetBytes, limits, IsOrientation(query?.Operation) ? 5 : 3);

    internal static TextKernelCalculationResult Calculate(DbSetReplay database, TextKernelSelection selection,
        TextKernelQuery query, long maxSetBytes, TextKernelLimits? limits, int schema)
    {
        if (query?.HasValidShape() != true) return new("InvalidQuery");
        if (schema != 1 && limits?.Valid != true) return new("ResourceLimit", "text kernel limits");
        if (database == null || selection == null) return new("InvalidSelection");
        var loaded = database.Reproduce(maxSetBytes: maxSetBytes);
        if (loaded.Error != null) return new(loaded.Error, loaded.Detail);
        var snapshot = loaded.Replay!;
        try
        {
            selection = selection with { Roles = selection.Roles?.ToArray() };
            bool legacyReplay = schema == 1;
            if (schema == 2 && snapshot.Payloads.Any(bytes => bytes.Length > limits!.PerAssetBytes))
                return new("ResourceLimit", "single asset");
            long orderedBudget = limits?.OrderedBytes ?? Math.Max(maxSetBytes, TextKernelLimits.DefaultBytes);
            int[] indices = TextKernelResolver.Resolve(snapshot, selection, orderedBudget, limits?.PerAssetBytes ?? int.MaxValue, schema);
            var ordered = indices.Select(i => snapshot.Registration.Manifest.Members[i])
                .Select(m => new ResolvedTextKernel(m.Role, m.Pin)).ToArray();
            var pool = TextKernelPool.ReadOrdered(indices.Select(i => (ReadOnlyMemory<byte>)snapshot.Payloads[i]), legacyReplay);
            var value = Evaluate(pool, query, schema);
            string algorithm = Algorithm(query.Operation, schema);
            string digest = DbSetFormat.Hash(algorithm, writer =>
            {
                writer.Write(snapshot.OutputSha256);
                writer.Write(selection.MetaKernelRole ?? "");
                writer.Write(ordered.Length);
                foreach (var member in ordered) writer.Write(member.Role);
                if (limits != null)
                {
                    writer.Write(limits.PerAssetBytes);
                    writer.Write(limits.OrderedBytes);
                }
                writer.Write(JsonSerializer.Serialize(query, legacyReplay ? null : NamedQuery));
                writer.Write(value.IsNumeric);
                writer.Write(value.Numbers.Length + value.Strings.Length);
                foreach (double number in value.Numbers) writer.Write(number);
                foreach (string text in value.Strings) writer.Write(text);
            });
            return new(Value: value, Replay: new(schema, algorithm, snapshot, selection, ordered, query, digest) { Limits = limits });
        }
        catch (TextKernelException error) { return new(error.Code.ToString(), error.Message); }
    }

    private static KernelVariable Evaluate(TextKernelPool pool, TextKernelQuery query, int schema)
    {
        bool legacyReplay = schema == 1;
        if (query.Operation == TextKernelOperation.Variable) return pool.Get(query.Name!);
        if (query.Body is { } body)
        {
            if (IsOrientation(query.Operation))
            {
                var matrix = TextPck.J2000ToIau(pool, body, query.Number!.Value, archivedRemainder: schema == 4);
                if (query.Operation == TextKernelOperation.IauToJ2000) matrix = matrix.Transpose();
                return new([matrix.RowX.X, matrix.RowX.Y, matrix.RowX.Z, matrix.RowY.X, matrix.RowY.Y,
                    matrix.RowY.Z, matrix.RowZ.X, matrix.RowZ.Y, matrix.RowZ.Z], []);
            }
            var quantity = query.Operation switch
            {
                TextKernelOperation.Radii => PckQuantity.Radii,
                TextKernelOperation.GM => PckQuantity.GM,
                TextKernelOperation.PoleRa or TextKernelOperation.EvaluatePoleRa => PckQuantity.PoleRa,
                TextKernelOperation.PoleDec or TextKernelOperation.EvaluatePoleDec => PckQuantity.PoleDec,
                TextKernelOperation.PrimeMeridian or TextKernelOperation.EvaluatePrimeMeridian => PckQuantity.PrimeMeridian,
                _ => throw new TextKernelException(TextKernelError.InvalidValue, "query")
            };
            if (query.Number is double elapsed) return new([TextPck.EvaluatePolynomial(pool, body, quantity, elapsed)], []);
            var values = TextPck.Read(pool, body, quantity);
            if (legacyReplay && quantity is not (PckQuantity.GM or PckQuantity.Radii) && values.Length != 3)
                throw new TextKernelException(TextKernelError.InvalidValue, "schema 1 orientation coefficients");
            return new(values, []);
        }
        if (query is { Spacecraft: { } spacecraft, Body: null, Name: null })
        {
            var clock = new SpacecraftClock(pool, spacecraft, legacyReplay);
            return (query.Operation, query.Number, query.Reading) switch
            {
                (TextKernelOperation.EncodeClock, null, { } reading) => new([clock.Encode(reading)], []),
                (TextKernelOperation.DecodeClock, { } ticks, null) => new([], [clock.Decode(ticks)]),
                (TextKernelOperation.TicksToEt, { } ticks, null) => new([clock.ToEt(ticks)], []),
                (TextKernelOperation.EtToTicks, { } et, null) => new([clock.FromEt(et)], []),
                (TextKernelOperation.ClockToEt, null, { } reading) => new([clock.ToEt(clock.Encode(reading))], []),
                (TextKernelOperation.EtToClock, { } et, null) => new([], [clock.Decode(clock.FromEt(et))]),
                _ => throw new TextKernelException(TextKernelError.InvalidValue, "clock query")
            };
        }
        throw new TextKernelException(TextKernelError.InvalidValue, "query");
    }
}
