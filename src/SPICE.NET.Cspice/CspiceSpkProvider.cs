using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SpiceNet.Core;

namespace SpiceNet.Cspice;

/// <summary>Evaluates each batch in its own process and NAIF kernel pool using the operator's CSPICE library.</summary>
public sealed class CspiceSpkProvider(string? libraryPath) : ICspiceSpkProvider, ICspiceOrbitProvider
{
    public const string LibraryPathSetting = "SPICENET_CSPICE_LIBRARY";
    public const string SupportedVersion = CspiceIdentity.SupportedToolkitVersion;
    private string? ReplayLibrarySha256 { get; init; }
    public bool SupportsCorrection(SpkCorrection correction) => Enum.IsDefined(correction);

    public ICspiceSpkProvider? BindSpkReplay(CspiceIdentity expected) => BindLibrary(expected);
    public ICspiceOrbitProvider? BindOrbitReplay(CspiceIdentity expected) => BindLibrary(expected);

    private CspiceSpkProvider? BindLibrary(CspiceIdentity expected)
    {
        if (expected?.ToolkitVersion != SupportedVersion ||
            (ReplayLibrarySha256 is not null && ReplayLibrarySha256 != expected.LibrarySha256)) return null;

        string path = GetLibraryPath();
        try
        {
            using var file = File.OpenRead(path);
            string digest = Convert.ToHexString(SHA256.HashData(file));
            return digest == expected.LibrarySha256 ? new CspiceSpkProvider(path) { ReplayLibrarySha256 = digest } : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw LibraryAccessError(ex);
        }
    }

    private string GetLibraryPath() => !string.IsNullOrWhiteSpace(libraryPath) && Path.IsPathFullyQualified(libraryPath)
        ? libraryPath : throw new SpkException("CspiceLibraryNotFound", $"Set {LibraryPathSetting} to an absolute shared-library path.");

    private static SpkException LibraryAccessError(Exception ex) =>
        new(ex is FileNotFoundException or DirectoryNotFoundException ? "CspiceLibraryNotFound" : "CspiceLibraryLoadFailed",
            "Could not open the configured shared library.");

    public CspiceSpkEvaluation Evaluate(ReadOnlySpan<byte> kernel, string kernelSha256,
        ImmutableArray<SpkQuery> queries, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (queries.IsDefault) throw new ArgumentException("A query snapshot is required.", nameof(queries));
        if (kernelSha256 is null || kernelSha256.Length != 64 || !kernelSha256.All(Uri.IsHexDigit))
            throw new SpkException("CspiceKernelHashMismatch", "A SHA-256 pin is required for the SPK snapshot.");
        var snapshot = SpkKernel.Open(kernel);
        if (!StringComparer.OrdinalIgnoreCase.Equals(snapshot.Sha256, kernelSha256))
            throw new SpkException("CspiceKernelHashMismatch", "The SPK snapshot does not match the requested digest.");
        return snapshot.EvaluateNativeBatch(queries, this, cancellationToken);
    }

    CspiceSpkEvaluation ICspiceSpkProvider.EvaluateValidated(ReadOnlySpan<byte> kernel, string kernelSha256,
        ImmutableArray<SpkQuery> queries, CancellationToken cancellationToken) =>
        EvaluateValidated(kernel, kernelSha256, queries, cancellationToken);

    private CspiceSpkEvaluation EvaluateValidated(ReadOnlySpan<byte> kernel, string kernelSha256,
        ImmutableArray<SpkQuery> queries, CancellationToken cancellationToken)
    {
        var batch = Run(kernel, kernelSha256, queries.Length, writer =>
        {
            foreach (var query in queries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.Write(query.TargetNaifId);
                writer.Write(query.ObserverNaifId);
                writer.Write(query.Et);
                writer.Write((int)query.Correction);
            }
        }, static (p, v) => new SpkState(p, v), cancellationToken);
        return new(batch.States, batch.Identity);
    }

    public CspiceOrbitEvaluation EvaluateOrbits(ImmutableArray<CspiceOrbitQuery> queries, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (queries.IsDefault) throw new ArgumentException("A query snapshot is required.", nameof(queries));
        var batch = Run([], null, queries.Length, writer =>
        {
            foreach (var query in queries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var e = query?.Elements;
                if (e is null || !double.IsFinite(e.SemiMajorAxisKm) || e.SemiMajorAxisKm <= 0 ||
                    !double.IsFinite(e.Eccentricity) || e.Eccentricity is < 0 or >= 1 ||
                    !double.IsFinite(e.InclinationRad) || !double.IsFinite(e.AscendingNodeRad) ||
                    !double.IsFinite(e.ArgumentOfPeriapsisRad) || !double.IsFinite(e.MeanAnomalyRad) ||
                    !double.IsFinite(e.EpochTdbSeconds) || !double.IsFinite(query!.TargetTdbSeconds) ||
                    !double.IsFinite(query.Mu) || query.Mu <= 0)
                    throw new SpkException("CspiceInvalidOrbit", "Expected finite elliptic elements, epochs and positive GM.");
                writer.Write(e.SemiMajorAxisKm * (1 - e.Eccentricity));
                writer.Write(e.Eccentricity);
                writer.Write(e.InclinationRad);
                writer.Write(e.AscendingNodeRad);
                writer.Write(e.ArgumentOfPeriapsisRad);
                writer.Write(e.MeanAnomalyRad);
                writer.Write(e.EpochTdbSeconds);
                writer.Write(query.Mu);
                writer.Write(query.TargetTdbSeconds);
            }
        }, static (p, v) => new CartesianState(p, v), cancellationToken);
        return new(batch.States, batch.Identity);
    }

    private (ImmutableArray<T> States, CspiceIdentity Identity) Run<T>(ReadOnlySpan<byte> kernel, string? kernelSha256,
        int count, Action<BinaryWriter> writeQueries, Func<Vector3d, Vector3d, T> makeState, CancellationToken cancellationToken)
    {
        string path = GetLibraryPath();
        DirectoryInfo? directory = null;
        bool completed = false;
        try
        {
            directory = Directory.CreateTempSubdirectory("spicenet-cspice-");
            string At(string name) => Path.Combine(directory.FullName, name);
            try
            {
                File.Copy(path, At(Worker.LibraryFile));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw LibraryAccessError(ex);
            }
            if (kernelSha256 is not null) File.WriteAllBytes(At(Worker.KernelFile), kernel);
            using (var writer = new BinaryWriter(File.Create(At(Worker.QueryFile))))
            {
                writer.Write(count);
                writeQueries(writer);
            }
            RunWorker(directory.FullName, kernelSha256 ?? Worker.OrbitMode, ReplayLibrarySha256, cancellationToken);
            using var reader = new BinaryReader(File.OpenRead(At(Worker.ResultFile)));
            var identity = new CspiceIdentity(reader.ReadString(), reader.ReadString());
            if (identity.ToolkitVersion != SupportedVersion || reader.BaseStream.Length - reader.BaseStream.Position != 48L * count)
                throw new SpkException("CspiceWorkerFailed", "The worker returned an inconsistent result.");
            var states = ImmutableArray.CreateBuilder<T>(count);
            for (int i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                states.Add(makeState(ReadVector(reader), ReadVector(reader)));
            }
            cancellationToken.ThrowIfCancellationRequested();
            completed = true;
            return (states.MoveToImmutable(), identity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw new SpkException("CspiceWorkerFailed", $"Could not run the isolated CSPICE worker ({ex.GetType().Name}).");
        }
        finally
        {
            try { directory?.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (completed) throw new SpkException("CspiceWorkerFailed", "Could not remove the worker's private files.");
                // Keep the original native failure or cancellation if cleanup also failed.
            }
        }
    }

    private static Vector3d ReadVector(BinaryReader reader) => new(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());

    private static void RunWorker(string directory, string kernelPinOrMode, string? libraryPin, CancellationToken token)
    {
        // Use just these two managed assemblies. The worker has no application plugins or shared SPICE state.
        var adapter = typeof(CspiceSpkProvider).Assembly.Location;
        var core = typeof(SpkQuery).Assembly.Location;
        if (!File.Exists(adapter) || !File.Exists(core))
            throw new SpkException("CspiceWorkerFailed", "The worker needs disk-backed adapter and Core assemblies.");
        File.Copy(adapter, Path.Combine(directory, "SPICE.NET.Cspice.dll"));
        File.Copy(core, Path.Combine(directory, "SPICE.NET.Core.dll"));
        File.WriteAllText(Path.Combine(directory, "SPICE.NET.Cspice.runtimeconfig.json"),
            """{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}""");
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        var hostFile = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var host = Path.Combine(runtime.Parent?.Parent?.Parent?.FullName ?? string.Empty, hostFile);
        if (!Path.IsPathFullyQualified(host) || !File.Exists(host))
            host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? string.Empty;
        if (!Path.IsPathFullyQualified(host) || !File.Exists(host))
            throw new SpkException("CspiceWorkerFailed", "The worker needs a .NET 10 dotnet host.");
        var start = new ProcessStartInfo(host)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add(Path.Combine(directory, "SPICE.NET.Cspice.dll"));
        start.ArgumentList.Add(Worker.Switch);
        start.ArgumentList.Add(kernelPinOrMode);
        if (libraryPin is not null) start.ArgumentList.Add(libraryPin);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new SpkException("CspiceWorkerFailed", "Could not start the worker.");
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            process.WaitForExitAsync(token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(); }
            catch (InvalidOperationException) when (process.HasExited) { }
            process.WaitForExit();
            throw;
        }
        finally
        {
            Task.WhenAll(stdout, stderr).GetAwaiter().GetResult();
        }
        token.ThrowIfCancellationRequested();
        if (process.ExitCode == 0) return;
        string errorPath = Path.Combine(directory, Worker.ErrorFile);
        if (File.Exists(errorPath))
        {
            var error = File.ReadAllLines(errorPath);
            if (error.Length >= 2) throw new SpkException(error[0], error[1]);
        }
        throw new SpkException("CspiceWorkerFailed", $"The isolated worker exited with code {process.ExitCode}.");
    }
}
