using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpiceNet.Core;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "operation")]
[JsonDerivedType(typeof(EulerToMatrix), "euler-to-matrix")]
[JsonDerivedType(typeof(MatrixToEuler), "matrix-to-euler")]
[JsonDerivedType(typeof(RotationAxis), "rotation-axis")]
[JsonDerivedType(typeof(TwoVectorFrame), "two-vector-frame")]
[JsonDerivedType(typeof(ConicToState), "conic-to-state")]
[JsonDerivedType(typeof(StateToConic), "state-to-conic")]
[JsonDerivedType(typeof(EllipticToConic), "elliptic-to-conic")]
[JsonDerivedType(typeof(ConicToElliptic), "conic-to-elliptic")]
[JsonDerivedType(typeof(FormatEt), "time-format")]
public abstract record UtilityRequest
{
    internal abstract string Version { get; }
    internal abstract (object? Value, string? Error) Compute(LeapSecondsKernel? kernel, bool legacy);

    internal bool SupportsVersion(string version) => version == Version || this switch
    {
        RotationRequest => version == RotationGeometry.Version1,
        FormatEt => version == UtcFormatting.Version1,
        ConicRequest => version == OsculatingConics.Version1,
        _ => false
    };

    public UtilityResult Evaluate(LeapSecondsKernel? kernel = null) => Evaluate(kernel, Version);

    internal UtilityResult Evaluate(LeapSecondsKernel? kernel, string version)
    {
        if (kernel != null && this is not FormatEt) return new(null, "UnexpectedKernel", null);
        var (value, error) = Compute(kernel, legacy: version != Version);
        if (value == null) return new(null, error, null);
        var pin = kernel == null ? null : TimeKernelPin.Capture(kernel);
        var replay = new UtilityReplay(1, version, PropagationReplay.CurrentRuntime, this, pin,
            Digest<UtilityRequest>(this), Digest(value));
        return new(value, null, replay);
    }

    private static string Digest<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}

public abstract record RotationRequest : UtilityRequest
{
    internal override string Version => RotationGeometry.AlgorithmVersion;
    protected static (object?, string?) Result<T>(RotationResult<T> result) where T : struct =>
        (result.Value, result.Error?.ToString());
}
public sealed record EulerToMatrix(CartesianAxis A, CartesianAxis B, CartesianAxis C, EulerAngles Angles) : RotationRequest
{
    internal override (object?, string?) Compute(LeapSecondsKernel? kernel, bool legacy) => Result(RotationGeometry.FromEuler(A, B, C, Angles));
}
public sealed record MatrixToEuler(CartesianAxis A, CartesianAxis B, CartesianAxis C, Matrix3d Matrix) : RotationRequest
{
    internal override (object?, string?) Compute(LeapSecondsKernel? kernel, bool legacy) =>
        Result(legacy ? RotationGeometry.ExtractEuler(Matrix, A, B, C) : RotationGeometry.ToEuler(Matrix, A, B, C));
}
public sealed record RotationAxis(Matrix3d Matrix) : RotationRequest
{
    internal override (object?, string?) Compute(LeapSecondsKernel? kernel, bool legacy) => Result(RotationGeometry.ToAxisAngle(Matrix));
}
public sealed record TwoVectorFrame(Vector3d Primary, CartesianAxis A, Vector3d InPlane, CartesianAxis B) : RotationRequest
{
    internal override (object?, string?) Compute(LeapSecondsKernel? kernel, bool legacy) =>
        Result(RotationGeometry.FromTwoVectors(Primary, A, InPlane, B, legacy));
}

public abstract record ConicRequest : UtilityRequest
{
    internal override string Version => OsculatingConics.AlgorithmVersion;
}
public sealed record StateToConic(CartesianState State, double EpochTdbSeconds, double Gm, bool KnownParabola = false) : ConicRequest
{
    internal override (object?, string?) Compute(LeapSecondsKernel? kernel, bool legacy)
    {
        var error = OsculatingConics.FromState(State, EpochTdbSeconds, Gm, out var value, KnownParabola);
        return (value, error?.ToString());
    }
}
public sealed record ConicToState(ConicElements Elements) : ConicRequest
{
    internal override (object?, string?) Compute(LeapSecondsKernel? kernel, bool legacy)
    {
        var error = OsculatingConics.ToState(Elements, out var value);
        return (value, error?.ToString());
    }
}
public sealed record EllipticToConic(EllipticElements Elements, double Gm) : ConicRequest
{
    internal override (object?, string?) Compute(LeapSecondsKernel? kernel, bool legacy)
    {
        var error = OsculatingConics.FromElliptic(Elements, Gm, out var value, legacy);
        return (value, error?.ToString());
    }
}
public sealed record ConicToElliptic(ConicElements Elements) : ConicRequest
{
    internal override (object?, string?) Compute(LeapSecondsKernel? kernel, bool legacy)
    {
        var error = OsculatingConics.ToElliptic(Elements, out var value, legacy);
        return (value, error?.ToString());
    }
}

public sealed record FormatEt(TimeValue Et, UtcDisplay? Format = null, int? Precision = null, string? Picture = null) : UtilityRequest
{
    internal override string Version => UtcFormatting.AlgorithmVersion;
    internal override (object?, string?) Compute(LeapSecondsKernel? kernel, bool legacy)
    {
        UtcFormatResult result;
        if (Format is { } format && Precision is { } precision && Picture == null)
            result = UtcFormatting.Format(Et, kernel, format, precision, legacy);
        else if (Format == null && Precision == null && Picture != null)
            result = UtcFormatting.Picture(Et, kernel, Picture, legacy);
        else return (null, "InvalidArguments");
        return (result.Text, result.Error?.ToString() ?? result.ConversionError?.ToString());
    }
}

public sealed record UtilityResult(object? Value, string? Error, UtilityReplay? Replay);
public sealed record UtilityReplay(int SchemaVersion, string AlgorithmVersion, string NumericRuntime, UtilityRequest Request,
    TimeKernelPin? Kernel, string InputSha256, string ExpectedOutputSha256)
{
    public UtilityResult Reproduce(LeapSecondsKernel? kernel = null)
    {
        if (SchemaVersion != 1 || Request == null || !Request.SupportsVersion(AlgorithmVersion) ||
            PropagationReplay.CurrentRuntime != NumericRuntime || InputSha256 is not { Length: 64 } || ExpectedOutputSha256 is not { Length: 64 })
            return new(null, "ReplayMismatch", null);
        if ((Request is FormatEt) != (Kernel != null) || Kernel != (kernel == null ? null : TimeKernelPin.Capture(kernel)))
            return new(null, "ReplayKernelMismatch", null);
        var result = Request.Evaluate(kernel, AlgorithmVersion);
        return result.Replay?.ExpectedOutputSha256 == ExpectedOutputSha256 && result.Replay.InputSha256 == InputSha256
            ? result : new(null, "ReplayMismatch", null);
    }
}
