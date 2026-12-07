using System.Security.Cryptography;
using SpiceNet.Core;

namespace SpiceNet.Cspice;

internal static class Worker
{
    internal const string Switch = "--isolated-cspice";
    internal const string OrbitMode = "conics";
    internal const string KernelFile = "kernel.bsp";
    internal const string QueryFile = "queries.bin";
    internal const string ResultFile = "states.bin";
    internal const string ErrorFile = "worker-error.txt";
    internal static string LibraryFile => OperatingSystem.IsWindows() ? "cspice.dll" :
        OperatingSystem.IsMacOS() ? "libcspice.dylib" : "libcspice.so";

    internal static int Main(string[] args)
    {
        if (args.Length is not (2 or 3) || args[0] != Switch) return 2;
        try
        {
            var orbit = args[1] == OrbitMode;
            if (!orbit && !string.Equals(Digest(KernelFile), args[1], StringComparison.OrdinalIgnoreCase))
                throw new SpkException("CspiceKernelHashMismatch", "The SPK snapshot does not match the requested digest.");
            // Hash the private copy that is about to be loaded, independently of the mutable host path.
            // Keep it open for read sharing only throughout the native library lifetime on Windows.
            string libraryPath = Path.GetFullPath(LibraryFile);
            using var file = File.OpenRead(libraryPath);
            string librarySha256 = Convert.ToHexString(SHA256.HashData(file));
            if (args.Length == 3 && librarySha256 != args[2])
                throw new SpkException(nameof(PropagationError.ReplayEnvironmentMismatch),
                    "The CSPICE library snapshot differs from the archived digest.");
            using var api = NativeToolkit.Open(libraryPath);
            using var queries = new BinaryReader(File.OpenRead(QueryFile));
            using var output = new BinaryWriter(File.Create(ResultFile));
            int count = queries.ReadInt32();
            if (count < 0 || queries.BaseStream.Length - queries.BaseStream.Position != (orbit ? 72L : 20L) * count)
                throw new InvalidDataException("Invalid query file length.");
            output.Write(api.Version);
            output.Write(librarySha256);
            int handle = orbit ? 0 : api.LoadSpk(KernelFile);
            try
            {
                double[] elements = new double[8], state = new double[6];
                for (int i = 0; i < count; i++)
                {
                    if (orbit)
                    {
                        for (int j = 0; j < elements.Length; j++) elements[j] = queries.ReadDouble();
                        api.Propagate(elements, queries.ReadDouble(), state);
                    }
                    else
                    {
                        int target = queries.ReadInt32(), observer = queries.ReadInt32();
                        double et = queries.ReadDouble();
                        api.Evaluate(target, observer, et, (SpkCorrection)queries.ReadInt32(), state);
                    }
                    foreach (double component in state)
                    {
                        if (!double.IsFinite(component))
                            throw new SpkException("CspiceNumericalRange", "CSPICE produced a nonfinite state.");
                        output.Write(component);
                    }
                }
            }
            finally
            {
                if (!orbit) api.UnloadSpk(handle);
            }
            return 0;
        }
        catch (Exception ex) when (ex is SpkException or IOException or UnauthorizedAccessException)
        {
            File.WriteAllLines(ErrorFile, [ex is SpkException error ? error.Code : "CspiceWorkerFailed",
                ex.Message.ReplaceLineEndings(" ")]);
            return 2;
        }
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
