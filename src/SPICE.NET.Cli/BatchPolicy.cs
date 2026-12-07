using System.Globalization;

internal static class BatchPolicy
{
    internal const string Setting = "SPICENET_MAX_PARALLELISM";

    internal static string? Check(int requested, out int ceiling)
    {
        ceiling = 4;
        string? setting = Environment.GetEnvironmentVariable(Setting);
        if (setting is not null &&
            (!int.TryParse(setting, NumberStyles.None, CultureInfo.InvariantCulture, out ceiling) || ceiling < 1))
            return "InvalidHostParallelism";
        if (requested < 1) return "InvalidOptions";
        return requested > ceiling ? "ParallelismLimitExceeded" : null;
    }

    internal static int Reject(string command, string error, int requested, int ceiling) =>
        CliOutput.Failure(new { schemaVersion = 1, ok = false, command, error, requested,
            ceiling = error == "InvalidHostParallelism" ? (int?)null : ceiling });
}
