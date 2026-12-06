using System.Text.Json;

namespace AIKernel.Providers.Reranker;

internal sealed class RerankerRegistration
{
    private const string ProfileHash = "4bbf08867336262d23a5cdcde7c9136042ef7f30e6a1a5d8f71957cce59a7c8e";
    private readonly string? receipt;
    private readonly string? configuredDirectory;

    internal RerankerRegistration(LocalRerankerSettings settings)
    {
        var root = settings.RegistrationRoot ?? Environment.GetEnvironmentVariable("AIKERNEL_STANDARD_MODEL_CONFIG_ROOT");
        if (!string.IsNullOrWhiteSpace(root))
            receipt = Path.Combine(Path.GetFullPath(root), "standard-models",
                MiniLmModel.ModelId.Replace("/", "--") + ".active.json");
        if (!string.IsNullOrWhiteSpace(settings.ModelDirectory))
            configuredDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.ModelDirectory));
    }

    internal string? ApprovedDirectory()
    {
        if (receipt is null) return null;
        try
        {
            using var stream = new FileStream(receipt, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > 65536) return null;
            using var document = JsonDocument.Parse(stream);
            var record = document.RootElement;
            var gate = record.GetProperty("gate");
            if (!record.GetProperty("gatePassed").GetBoolean() || record.GetProperty("gateVersion").GetInt32() != 1 ||
                record.GetProperty("vramMiB").GetInt32() != 0 || record.GetProperty("modelId").GetString() != MiniLmModel.ModelId ||
                record.GetProperty("revision").GetString() != MiniLmModel.Revision || record.GetProperty("profileSha256").GetString() != ProfileHash ||
                !gate.GetProperty("matched").GetBoolean() || gate.GetProperty("engine").GetString() != "onnxruntime-cpu" ||
                gate.GetProperty("weightsSha256").GetString() != MiniLmModel.WeightsSha256 ||
                gate.GetProperty("tokenizerSha256").GetString() != MiniLmModel.TokenizerSha256)
                return null;
            var snapshot = record.GetProperty("snapshot").GetString();
            if (string.IsNullOrEmpty(snapshot) || !Path.IsPathFullyQualified(snapshot)) return null;
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot));
            return configuredDirectory is null || SamePath(configuredDirectory, directory) ? directory : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static bool SamePath(string directory, string? other) =>
        string.Equals(directory, other, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
