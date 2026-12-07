using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SpiceNet.Core;
using SpiceNet.Data;

public static class AssetChecks
{
    private static readonly Uri FixtureSource = new("urn:spice-net:verification:scalar-gm");
    private const string UnitGmDigest = "6B86B273FF34FCE19D6B804EFF5A3F5747ADA4EAA22F1D49C01E52DDB7875B4B";

    public static GravityAsset RegisterFixture(string gmText, double from, double through)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(gmText);
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        var status = GravityAssetCatalog.Empty.Register("synthetic-gm", "1", FixtureSource, digest,
            from, through, bytes, out var catalog);
        Require(status == GravityAssetStatus.Success, $"synthetic GM registration: {status}");
        status = catalog.Resolve("synthetic-gm", "1", from, out var asset);
        Require(status == GravityAssetStatus.Success, $"synthetic GM lookup: {status}");
        return asset!;
    }

    public static void Run()
    {
        var empty = GravityAssetCatalog.Empty;
        byte[] mutable = [(byte)'1'];
        var status = empty.Register("gm", "v1", FixtureSource, UnitGmDigest.ToLowerInvariant(),
            -2, 3, mutable, out var catalog);
        Require(status == GravityAssetStatus.Success, "known SHA-256");
        mutable[0] = (byte)'2';
        Require(empty.Resolve("gm", "v1", 0, out var missing) == GravityAssetStatus.Missing && missing is null,
            "old snapshot");
        Require(catalog.Resolve("gm", "v1", -2, out var gm) == GravityAssetStatus.Success &&
            gm is { Id: "gm", Version: "v1", Km3PerSecond2: 1, Sha256: UnitGmDigest,
                ValidFromTdbSeconds: -2, ValidThroughTdbSeconds: 3 } && gm.Source == FixtureSource,
            "immutable content, provenance and lower bound");
        Require(catalog.Resolve("gm", "v1", 3, out _) == GravityAssetStatus.Success, "upper bound");
        foreach (var t in new[] { Math.BitDecrement(-2), Math.BitIncrement(3) })
        {
            Require(catalog.Resolve("gm", "v1", t, out var result) == GravityAssetStatus.OutOfCoverage &&
                result is null, "expired or not yet valid");
        }
        foreach (var t in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Require(catalog.Resolve("gm", "v1", t, out var result) == GravityAssetStatus.InvalidEpoch &&
                result is null && !gm!.Covers(t), "nonfinite epoch");
        }
        Require(catalog.Resolve("GM", "v1", 0, out _) == GravityAssetStatus.Missing &&
            catalog.Resolve("gm", "v2", 0, out _) == GravityAssetStatus.Missing, "exact identifiers");
        Require(catalog.Register("gm", "v1", FixtureSource, UnitGmDigest, -2, 3, "1"u8, out var identical) ==
            GravityAssetStatus.Success && ReferenceEquals(identical, catalog), "idempotent registration");
        Require(catalog.Register("gm", "v1", FixtureSource, UnitGmDigest, -2, 4, "1"u8, out var conflict) ==
            GravityAssetStatus.VersionConflict && ReferenceEquals(conflict, catalog), "conflicting provenance");
        Require(catalog.Register("gm", "v2", FixtureSource, UnitGmDigest, -2, 3, mutable, out var tampered) ==
            GravityAssetStatus.HashMismatch && ReferenceEquals(tampered, catalog), "tampered input");
        Require(catalog.Register("gm", "v1", FixtureSource, new string('z', 64), -2, 3, "1"u8, out _) ==
            GravityAssetStatus.InvalidDigest, "invalid digest encoding");
        Require(catalog.Register(" ", "v1", FixtureSource, UnitGmDigest, -2, 3, "1"u8, out _) ==
            GravityAssetStatus.InvalidMetadata, "empty identifier");
        Require(catalog.Register("gm", "v2", new Uri("relative", UriKind.Relative), UnitGmDigest, -2, 3, "1"u8, out _) ==
            GravityAssetStatus.InvalidMetadata, "relative source");
        Require(catalog.Register("gm", "v2", FixtureSource, UnitGmDigest, 4, 3, "1"u8, out _) ==
            GravityAssetStatus.InvalidMetadata, "reversed interval");
        Require(catalog.Register("gm", "v2", FixtureSource, UnitGmDigest, -2, double.NaN, "1"u8, out _) ==
            GravityAssetStatus.InvalidMetadata, "nonfinite coverage");
        foreach (string text in new[] { "", "0", "-1", "1e309", "NaN", "0x11", "1e", " 1", "1\0", "1\n1",
            "1\r", "１", "1" + new string('0', GravityAsset.MaxContentBytes) })
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            Require(catalog.Register("gm", "v2", FixtureSource, hash, -2, 3, bytes, out var invalid) ==
                GravityAssetStatus.InvalidContent && ReferenceEquals(catalog, invalid), "invalid scalar");
        }
        foreach (string ending in new[] { "", "\n", "\r\n" })
            Require(RegisterFixture("3.9860044E+5" + ending, 0, 0).Km3PerSecond2 == 398600.44,
                "invariant exponent and line ending");
        Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ =>
        {
            Require(catalog.Resolve("gm", "v1", 0, out var shared) == GravityAssetStatus.Success &&
                ReferenceEquals(gm, shared), "parallel snapshot lookup");
        });
        CheckStoredReplay(catalog, gm!);
    }

    private static void CheckStoredReplay(GravityAssetCatalog catalog, GravityAsset gm)
    {
        var elements = new EllipticElements(1, 0.125, 0.25, 0.1, 0.2, 0.05, 0);
        var initial = TwoBodyPropagator.Propagate(elements, 0.25, gm, new SolverSettings(1e-12, 128, 1e-6, 1e-6));
        Require(initial.IsSuccess, "initial replay fixture evaluation");
        var archive = StoredPropagationReplay.Capture(initial, "1"u8);
        var standalone = JsonSerializer.Deserialize<StoredPropagationReplay>(JsonSerializer.Serialize(archive))!;
        Require(standalone.Reproduce(out var verified) == StoredReplayStatus.Success &&
            StoredStateBits.Capture(verified!.State!) == StoredStateBits.Capture(initial.State!) &&
            StoredDiagnosticsBits.Capture(verified.Diagnostics!) == StoredDiagnosticsBits.Capture(initial.Diagnostics!),
            "record-only replay checks six binary64 state components and all diagnostics");
        string flipped = (BitConverter.DoubleToUInt64Bits(initial.State!.PositionKm.X) ^ 1).ToString("X16");
        var damaged = standalone with { ExpectedState = standalone.ExpectedState! with {
            PositionKm = standalone.ExpectedState.PositionKm with { X = flipped } } };
        Require(damaged.Reproduce(out var leaked) == StoredReplayStatus.OutputMismatch && leaked is null,
            "one-bit state mismatch is rejected without output");
        Require((standalone with { GravityContent = "2"u8.ToArray() }).Reproduce(out leaked) == StoredReplayStatus.AssetMismatch &&
            leaked is null, "embedded file must hash to the recorded GM pin");
        Require((standalone with { ExpectedDiagnostics = null }).Reproduce(out leaked) == StoredReplayStatus.InvalidRecord &&
            leaked is null, "a missing output witness cannot pass for a verified record");
        var saved = StoredPropagationReplay.Capture(initial.Replay!);
        foreach (var invalidHeader in new[] { standalone with { NumericRuntime = " " }, standalone with { AlgorithmVersion = "" } })
            Require(invalidHeader.Reproduce(out var noRecord) == StoredReplayStatus.InvalidRecord && noRecord == null &&
                invalidHeader.Reproduce(catalog, out noRecord) == StoredReplayStatus.InvalidRecord && noRecord == null,
                "both schema 2 replay entry points reject a blank version stamp");
        foreach (var badEpoch in new[] { double.NaN, Math.BitDecrement(gm.ValidFromTdbSeconds), Math.BitIncrement(gm.ValidThroughTdbSeconds) })
        {
            var invalid = standalone with { EpochTdbSeconds = badEpoch };
            Require(invalid.Reproduce(out var unavailable) == StoredReplayStatus.AssetUnavailable && unavailable == null &&
                invalid.Reproduce(catalog, out unavailable) == StoredReplayStatus.AssetUnavailable && unavailable == null,
                "schema 2 replay requires a finite epoch covered by the embedded GM");
        }
        foreach (var unknown in new[] { standalone with { AlgorithmVersion = "unavailable" }, standalone with { NumericRuntime = "unavailable" } })
            Require(unknown.Reproduce(out var unavailableModel) == StoredReplayStatus.PropagationFailed &&
                unavailableModel?.Error == PropagationError.ReplayEnvironmentMismatch && unavailableModel.State == null,
                "unknown version on standalone replay produces no state");
        Require(saved.Reproduce(out _) == StoredReplayStatus.InvalidRecord, "schema 1 requires its original catalog");
        Require(saved.MaxEstimatedPositionErrorKm == 1e-6 && saved.MaxEstimatedVelocityErrorKmPerSecond == 1e-6,
            "accuracy requirements are pinned");
        string json = JsonSerializer.Serialize(saved);
        var restored = JsonSerializer.Deserialize<StoredPropagationReplay>(json)!;
        Require(saved == restored, "JSON round trip of all pins and inputs");
        Require(restored.Reproduce(catalog, out var repeated) == StoredReplayStatus.Success &&
            repeated!.State == initial.State && repeated.Diagnostics == initial.Diagnostics, "durable replay");
        Require(restored.Reproduce(GravityAssetCatalog.Empty, out var absent) == StoredReplayStatus.AssetUnavailable &&
            absent is null, "missing replay asset");
        var differentDigest = Convert.ToHexString(SHA256.HashData("2"u8));
        Require(GravityAssetCatalog.Empty.Register(gm.Id, gm.Version, gm.Source, differentDigest,
            gm.ValidFromTdbSeconds, gm.ValidThroughTdbSeconds, "2"u8, out var substituted) == GravityAssetStatus.Success &&
            restored.Reproduce(substituted, out var wrongAsset) == StoredReplayStatus.AssetMismatch && wrongAsset is null,
            "different catalog containing a substituted asset");
        foreach (var alteredPin in new[] {
            restored.Gravity with { Sha256 = new string('F', 64) },
            restored.Gravity with { Km3PerSecond2 = Math.BitIncrement(gm.Km3PerSecond2) },
            restored.Gravity with { ValidThroughTdbSeconds = 900 },
            restored.Gravity with { Source = "urn:spice-net:different" } })
        {
            Require((restored with { Gravity = alteredPin }).Reproduce(catalog, out var rejected) ==
                StoredReplayStatus.AssetMismatch && rejected is null, "altered replay pin");
        }
        Require((restored with { Gravity = restored.Gravity with { Version = "v2" } }).Reproduce(catalog,
            out var wrongVersion) == StoredReplayStatus.AssetUnavailable && wrongVersion is null, "absent pinned version");
        Require((restored with { NumericRuntime = "other" }).Reproduce(catalog, out var wrongRuntime) ==
            StoredReplayStatus.PropagationFailed && wrongRuntime is { IsSuccess: false, State: null }, "runtime mismatch");
        Require((restored with { SchemaVersion = 2 }).Reproduce(catalog, out var unknownSchema) ==
            StoredReplayStatus.InvalidRecord && unknownSchema is null, "unknown replay schema");
        var partial = JsonNode.Parse(json)!.AsObject();
        partial.Remove(nameof(StoredPropagationReplay.InclinationRad));
        try
        {
            JsonSerializer.Deserialize<StoredPropagationReplay>(partial.ToJsonString());
        }
        catch (JsonException)
        {
            return;
        }
        throw new InvalidOperationException("Incomplete persisted replay was accepted.");
    }

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"Gravity asset check failed: {description}");
    }
}
