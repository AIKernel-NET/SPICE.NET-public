using System.Security.Cryptography;
using System.Text;

namespace SpiceNet.Data;

public sealed record DbSetMember(string Role, KernelPin Pin, DateTimeOffset ValidFromUtc, DateTimeOffset ValidThroughUtc)
{
    internal string Describe() =>
        $"{Role}: {Pin.Id}/{Pin.Version} [{ValidFromUtc:O}, {ValidThroughUtc:O}]";
}

public sealed record DbSetManifest(string Id, string Version, DbSetMember[] Members);

/// <summary>An immutable store event. Members and their verified acquisition receipts have the same ordinal role order.</summary>
public sealed record DbSetRegistration(int SchemaVersion, DbSetManifest Manifest, DateTimeOffset RegisteredUtc,
    KernelRegistration[] Assets, string SetSha256, string EventSha256)
{
    /// <summary>Checks the inclusive applicability interval of every member in a verified registration.</summary>
    public string? CheckCoverage(DateTimeOffset targetUtc, out string? detail)
    {
        detail = null;
        if (!DbSetFormat.Utc(targetUtc)) return "InvalidTargetUtc";
        if (Manifest?.Members is not { Length: > 0 }) return "InvalidManifest";
        foreach (var member in Manifest.Members)
        {
            if (member?.Pin is null) return "InvalidManifest";
            if (targetUtc < member.ValidFromUtc || targetUtc > member.ValidThroughUtc)
            {
                detail = $"{member.Describe()}; target {targetUtc:O}";
                return "OutsideCoverage";
            }
        }
        return null;
    }
}

public sealed record DbSetResult(string? Error = null, string? Detail = null,
    DbSetRegistration? Registration = null, DbSetReplay? Replay = null, KernelStoreResult? Acquisition = null);

/// <summary>Record of a DB load, with exact bytes and expected output digest. Replay performs no I/O.</summary>
public sealed record DbSetReplay(int SchemaVersion, DbSetRegistration Registration, DateTimeOffset TargetUtc,
    byte[][] Payloads, string OutputSha256)
{
    public DbSetResult Reproduce(int maxMembers = DbSetManager.DefaultMaxMembers,
        long maxSetBytes = DbSetManager.DefaultMaxSetBytes)
    {
        if (SchemaVersion != 1 || Registration is null || Payloads is null ||
            maxMembers < 1 || maxSetBytes < 1) return new("InvalidReplay");
        if (DbSetFormat.Verify(Registration, maxMembers, maxSetBytes, out var verified) is { } failure)
            return failure;
        var registration = verified!;
        if (registration.CheckCoverage(TargetUtc, out var detail) is { } error) return new(error, detail);
        if (Payloads.Length != registration.Assets.Length) return new("InvalidReplay");
        var inputs = (byte[][])Payloads.Clone();
        var outputs = new byte[inputs.Length][];
        for (int i = 0; i < inputs.Length; i++)
        {
            var member = registration.Manifest.Members[i];
            if (inputs[i]?.Length != registration.Assets[i].Length) return new("HashMismatch", member.Describe());
            byte[] snapshot = (byte[])inputs[i].Clone();
            if (Convert.ToHexString(SHA256.HashData(snapshot)) != member.Pin.Sha256)
                return new("HashMismatch", member.Describe());
            outputs[i] = snapshot;
        }
        var replay = Create(registration, TargetUtc, outputs);
        if (!DbSetFormat.SameDigest(replay.OutputSha256, OutputSha256)) return new("ReplayOutputMismatch");
        return new(Registration: registration, Replay: replay);
    }

    internal static DbSetReplay Create(DbSetRegistration registration, DateTimeOffset targetUtc, byte[][] verifiedBytes)
    {
        // Each payload was verified against its role's digest; the event binds the complete ordered set.
        string digest = DbSetFormat.Hash("SPICE.NET/db-load/1", writer =>
        {
            writer.Write(registration.EventSha256);
            writer.Write(targetUtc.UtcTicks);
        });
        return new(1, registration, targetUtc, verifiedBytes, digest);
    }
}

internal static class DbSetFormat
{
    internal static bool Utc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;
    internal static bool ValidId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 256 &&
        !id.Any(char.IsControl) && HasValidUnicode(id);

    // Length-prefixed UTF-8 must distinguish every accepted name and URI.
    private static bool HasValidUnicode(string value)
    {
        for (int i = 0; i < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, i, out var rune)) return false;
            i += rune.Utf16SequenceLength;
        }
        return true;
    }
    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    internal static bool SameDigest(string? a, string? b) => IsDigest(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static DbSetResult? Normalize(DbSetManifest? input, int maxMembers, out DbSetManifest? result)
    {
        result = null;
        if (input is null || !ValidId(input.Id) || !ValidId(input.Version) ||
            input.Members is not { Length: > 0 }) return new("InvalidManifest");
        if (input.Members.Length > maxMembers) return new("MemberLimitExceeded");
        var members = (DbSetMember[])input.Members.Clone();
        var roles = new HashSet<string>(StringComparer.Ordinal);
        var pins = new Dictionary<(string Id, string Version), KernelPin>();
        for (int i = 0; i < members.Length; i++)
        {
            var member = members[i];
            if (member is null || !ValidId(member.Role) || !roles.Add(member.Role) ||
                !KernelAssetStore.Valid(member.Pin) || !ValidId(member.Pin.Id) || !ValidId(member.Pin.Version) ||
                !HasValidUnicode(member.Pin.Source.OriginalString))
                return new("InvalidManifest", member?.Role);
            if (!Utc(member.ValidFromUtc) || !Utc(member.ValidThroughUtc) || member.ValidFromUtc > member.ValidThroughUtc)
                return new("InvalidManifest", member.Describe());
            var key = (member.Pin.Id, member.Pin.Version);
            if (!pins.TryAdd(key, member.Pin) && !Matches(pins[key], member.Pin))
                return new("VersionConflict", member.Describe());
            members[i] = member with { Pin = member.Pin with { Sha256 = member.Pin.Sha256.ToUpperInvariant() } };
        }
        Array.Sort(members, (x, y) => StringComparer.Ordinal.Compare(x.Role, y.Role));
        result = input with { Members = members };
        return null;
    }

    internal static string Membership(DbSetManifest manifest) => Hash("SPICE.NET/db-set/1", w =>
    {
        w.Write(manifest.Members.Length);
        foreach (var m in manifest.Members)
        {
            w.Write(m.Role);
            w.Write(m.Pin.Id);
            w.Write(m.Pin.Version);
            w.Write(m.Pin.Source.OriginalString);
            w.Write(m.Pin.Sha256);
            w.Write(m.ValidFromUtc.UtcTicks);
            w.Write(m.ValidThroughUtc.UtcTicks);
        }
    });

    internal static string Event(DbSetRegistration reg) => Hash("SPICE.NET/db-event/1", w =>
    {
        w.Write(reg.Manifest.Id);
        w.Write(reg.Manifest.Version);
        w.Write(reg.RegisteredUtc.UtcTicks);
        w.Write(reg.SetSha256);
        foreach (var receipt in reg.Assets)
        {
            w.Write(receipt.AcquiredUtc.UtcTicks);
            w.Write(receipt.Length);
        }
    });

    internal static DbSetResult? Verify(DbSetRegistration? reg, int maxMembers, long maxSetBytes,
        out DbSetRegistration? verified)
    {
        verified = null;
        if (reg is null || reg.SchemaVersion != 1 || !Utc(reg.RegisteredUtc) || reg.Assets is null)
            return new("InvalidRegistration");
        if (Normalize(reg.Manifest, maxMembers, out var canonical) is { } invalid) return invalid;
        var members = canonical!.Members;
        if (reg.Assets.Length != members.Length) return new("InvalidRegistration");
        var receipts = (KernelRegistration[])reg.Assets.Clone();
        var acquisitions = new Dictionary<(string Id, string Version), (DateTimeOffset AcquiredUtc, int Length)>();
        long size = 0;
        for (int i = 0; i < members.Length; i++)
        {
            var member = members[i];
            var receipt = receipts[i];
            if (reg.Manifest.Members[i]?.Role != member.Role || receipt is null || receipt.Length <= 0 ||
                !Utc(receipt.AcquiredUtc) || !Matches(receipt.Pin, member.Pin))
                return new("InvalidRegistration", member.Describe());
            var key = (member.Pin.Id, member.Pin.Version);
            var acquisition = (receipt.AcquiredUtc, receipt.Length);
            if (!acquisitions.TryAdd(key, acquisition) && acquisitions[key] != acquisition)
                return new("InvalidRegistration", member.Describe());
            size += receipt.Length;
            if (size > maxSetBytes) return new("SetSizeLimitExceeded", member.Describe());
        }
        var copy = reg with { Manifest = canonical, Assets = receipts };
        if (!SameDigest(Membership(canonical), reg.SetSha256) || !SameDigest(Event(copy), reg.EventSha256))
            return new("SetHashMismatch");
        verified = copy;
        return null;
    }

    internal static bool Matches(KernelPin? left, KernelPin right) => left != null && left.Id == right.Id &&
        left.Version == right.Version && left.Source?.OriginalString == right.Source.OriginalString &&
        SameDigest(right.Sha256, left.Sha256);

    // BinaryWriter uses length-prefixed UTF-8 strings and little-endian integers. Digests have distinct domains.
    internal static string Hash(string domain, Action<BinaryWriter> encode)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write(domain);
        encode(writer);
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
    }
}
