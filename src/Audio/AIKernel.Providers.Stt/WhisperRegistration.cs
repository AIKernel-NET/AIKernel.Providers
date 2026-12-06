using System.Text.Json;

namespace AIKernel.Providers.Stt;

internal sealed class WhisperRegistration
{
    private const string ProfileHash = "db1eb7605b8ff7553e251bcb76584586943650e1001f4f1c91ff59aba1d17c29";
    private readonly string? receiptPath;
    private readonly string? configuredPath;

    internal WhisperRegistration(LocalSpeechRecognitionSettings settings)
    {
        var root = settings.RegistrationRoot ?? Environment.GetEnvironmentVariable("AIKERNEL_STANDARD_MODEL_CONFIG_ROOT");
        if (!string.IsNullOrWhiteSpace(root))
            receiptPath = Path.Combine(Path.GetFullPath(root), "standard-models", "openai--whisper-small.active.json");
        if (!string.IsNullOrWhiteSpace(settings.ModelPath))
            configuredPath = Path.GetFullPath(settings.ModelPath);
    }

    internal string? GetModelPath()
    {
        if (receiptPath is null) return null;
        try
        {
            using var file = new FileStream(receiptPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is 0 or > 65536) return null;
            using var doc = JsonDocument.Parse(file);
            var root = doc.RootElement;
            if (root.GetProperty("modelId").GetString() != WhisperModel.ModelId ||
                root.GetProperty("revision").GetString() != WhisperModel.ModelRevision ||
                root.GetProperty("profileSha256").GetString() != ProfileHash ||
                !root.GetProperty("gatePassed").GetBoolean() || root.GetProperty("gateVersion").GetInt32() != 1 ||
                root.GetProperty("gate").GetProperty("sha256").GetString() != WhisperModel.ModelSha256 ||
                root.GetProperty("vramMiB").GetInt32() != 0) return null;
            var snapshot = root.GetProperty("snapshot").GetString();
            if (string.IsNullOrEmpty(snapshot) || !Path.IsPathFullyQualified(snapshot)) return null;
            var approved = Path.GetFullPath(Path.Combine(snapshot, "ggml-small.bin"));
            return configuredPath is null || string.Equals(approved, configuredPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? approved : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
