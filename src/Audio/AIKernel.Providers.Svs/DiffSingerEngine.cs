using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIKernel.Providers.Svs;

/// <summary>Runs the registered DiffSinger expression profile in an isolated child process per job.</summary>
public sealed class DiffSingerEngine(string pythonExecutable, string workerScript) : ISvsEngine
{
    /// <inheritdoc/>
    public bool IsAvailable => Path.IsPathFullyQualified(pythonExecutable) && File.Exists(pythonExecutable)
        && Path.IsPathFullyQualified(workerScript) && File.Exists(workerScript);

    internal static async Task CheckAssetsAsync(SvsSinger singer, CancellationToken token)
    {
        var manifest = Path.Combine(singer.BankDirectory,"conversion.json");
        await using var file = File.OpenRead(manifest);
        var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file,token));
        if (!string.Equals(actual,singer.ManifestSha256,StringComparison.OrdinalIgnoreCase))
            throw new SvsException("SVS_ASSET_MISMATCH","Unexpected conversion manifest digest.");
        file.Position=0;
        using var doc = await JsonDocument.ParseAsync(file,cancellationToken:token);
        var outputs = doc.RootElement.GetProperty("outputs");
        foreach (var name in new[]{"provider.json","condition.onnx","denoise.onnx","linguistic.onnx","dur.onnx","pitch.onnx","vocoder.onnx"})
        {
            var expected = outputs.GetProperty(name).GetString();
            await using var asset = File.OpenRead(Path.Combine(singer.BankDirectory,name));
            if (!string.Equals(Convert.ToHexStringLower(await SHA256.HashDataAsync(asset,token)),expected,StringComparison.OrdinalIgnoreCase))
                throw new SvsException("SVS_ASSET_MISMATCH","Invalid registered model asset: "+name);
        }
        using var profile = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(singer.BankDirectory,"provider.json"),token));
        if (profile.RootElement.GetProperty("provider").GetString()!=singer.Id ||
            profile.RootElement.GetProperty("version").GetString()!=singer.Revision ||
            profile.RootElement.GetProperty("engine").GetString()!="diffsinger" ||
            !profile.RootElement.TryGetProperty("dictionary",out var dict) || dict.ValueKind!=JsonValueKind.Object)
            throw new SvsException("SVS_ASSET_MISMATCH","Profile identity, revision or dictionary mismatch.");
    }

    /// <inheritdoc/>
    public async Task<SvsRenderResult> RenderAsync(SvsRenderRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!SvsRegistration.HasReviewedTerms(request.Singer))
            throw new SvsException("SVS_LICENSE_DENIED", "Registration requires a reviewed license record.");
        await CheckAssetsAsync(request.Singer,token);
        var info = new ProcessStartInfo(pythonExecutable) { UseShellExecute=false, CreateNoWindow=true,
            RedirectStandardInput=true, RedirectStandardOutput=true };
        info.ArgumentList.Add("-B");
        info.ArgumentList.Add(workerScript);
        info.Environment["PYTHONIOENCODING"]="utf-8";
        var receipt = request.OutputPath+".json";
        using var process=Process.Start(info) ?? throw new SvsException("SVS_WORKER_FAILURE","Cannot start worker.");
        try
        {
            var input = new WorkerJob(request.Singer.BankDirectory,request.OutputPath,receipt,request.Seed,request.Notes);
            // stdout is not a protocol channel. Drain it without retaining native runtime diagnostics.
            var log = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null,token);
            await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream,input,SvsJson.Default.WorkerJob,token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            await log;
            if (process.ExitCode!=0 || !File.Exists(receipt) || new FileInfo(receipt).Length>4096)
                throw new SvsException("SVS_WORKER_FAILURE","DiffSinger did not finish.");
            await using var file=File.OpenRead(receipt);
            return await JsonSerializer.DeserializeAsync(file,SvsJson.Default.SvsRenderResult,token)
                ?? throw new SvsException("SVS_WORKER_FAILURE","Missing worker receipt.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree:true); } catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync();
            }
            File.Delete(receipt);
        }
    }
}

internal sealed record WorkerJob(string Bank, string Output, string Receipt, int Seed, IReadOnlyList<SvsNote> Notes);
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(WorkerJob)), JsonSerializable(typeof(SvsRenderResult))]
internal sealed partial class SvsJson : JsonSerializerContext;
