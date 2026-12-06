using System.Security.Cryptography;
using System.Text.Json;

namespace AIKernel.Providers.Wan;

/// <summary>Maintains the operator's active receipt for the pinned TI2V model.</summary>
public sealed class WanModelRegistration(string configurationRoot)
{
    /// <summary>Pinned public Wan-AI model identity.</summary>
    public const string ModelId = "Wan-AI/Wan2.2-TI2V-5B-Diffusers";
    internal const string Revision = "b8fff7315c768468a5333511427288870b2e9635";
    internal const string ProfileHash = "de8a8013c82d28d95af96e11df68dd86970e1ab185abb1d9f43115a98174df58";
    readonly string receipt = Path.Combine(Path.GetFullPath(configurationRoot), "standard-models", "wan-ai--wan2.2-ti2v-5b-diffusers.active.json");

    /// <summary>Hash every official component before atomically replacing the active receipt.</summary>
    public async Task ActivateAsync(string snapshot, CancellationToken token = default)
    {
        var root = Path.GetFullPath(snapshot);
        using var resource = typeof(WanModelRegistration).Assembly.GetManifestResourceStream("AIKernel.Wan.Profile")!;
        using var profile = JsonDocument.Parse(resource);
        if (profile.RootElement.GetProperty("modelId").GetString() != ModelId ||
            profile.RootElement.GetProperty("revision").GetString() != Revision) throw new InvalidDataException("Model identity mismatch.");
        resource.Position = 0;
        if (Convert.ToHexStringLower(SHA256.HashData(resource)) != ProfileHash) throw new InvalidDataException("Untrusted model profile.");
        foreach (var file in profile.RootElement.GetProperty("files").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(root, file.GetProperty("path").GetString()!);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length != file.GetProperty("bytes").GetInt64() ||
                Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token)) != file.GetProperty("sha256").GetString())
                throw new InvalidDataException("Wan checkpoint verification failed.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
        var tmp = receipt + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(new { modelId=ModelId, revision=Revision,
                license="Apache-2.0", profileSha256=ProfileHash, snapshot=root, gatePassed=true, gateVersion=1,
                gate=new { kind="snapshot-sha256", sha256=ProfileHash } }),token);
            token.ThrowIfCancellationRequested();
            File.Move(tmp, receipt, true);
        }
        finally { File.Delete(tmp); }
    }

    internal string ReadActive()
    {
        using var stream = File.OpenRead(receipt);
        if (stream.Length is 0 or > 65536) throw new InvalidDataException("Invalid Wan registration.");
        using var doc = JsonDocument.Parse(stream);
        var r = doc.RootElement;
        var path = r.GetProperty("snapshot").GetString();
        if (r.GetProperty("modelId").GetString()!=ModelId || r.GetProperty("revision").GetString()!=Revision ||
            r.GetProperty("license").GetString()!="Apache-2.0" || r.GetProperty("profileSha256").GetString()!=ProfileHash ||
            !r.GetProperty("gatePassed").GetBoolean() || r.GetProperty("gateVersion").GetInt32()!=1 ||
            r.GetProperty("gate").GetProperty("sha256").GetString()!=ProfileHash ||
            r.GetProperty("gate").GetProperty("kind").GetString()!="snapshot-sha256" ||
            path is null || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("No approved Wan snapshot.");
        return path;
    }
}
