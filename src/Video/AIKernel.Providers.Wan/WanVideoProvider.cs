using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AIKernel.Contracts.Video;

namespace AIKernel.Providers.Wan;

/// <summary>Local execution configuration supplied by the operator.</summary>
public sealed record WanVideoSettings
{
    /// <summary>Operator-private model registration directory.</summary>
    public required string ConfigurationRoot { get; init; }
    /// <summary>Root for atomic job results.</summary>
    public required string OutputRoot { get; init; }
    /// <summary>Absolute path of the configured engine interpreter.</summary>
    public required string PythonExecutable { get; init; }
    /// <summary>Directory containing the published .NET paging bridge.</summary>
    public required string RuntimeDirectory { get; init; }
    /// <summary>Operator-assigned identifier for the local execution node.</summary>
    public required string NodeId { get; init; }
    /// <summary>Explicit index among CUDA devices visible to the engine.</summary>
    public required int CudaOrdinal { get; init; }
    /// <summary>Process budget for CUDA tensors, weight pages and driver reserve.</summary>
    public long DeviceBudgetBytes { get; init; } = 8L << 30;
}

/// <summary>Runs the AIKernel Wan engine on the explicitly placed local CUDA device.</summary>
public sealed class WanVideoProvider(WanVideoSettings settings) : IVideoGenerationProvider
{
    readonly SemaphoreSlim execution = new(1,1);

    /// <inheritdoc />
    public async ValueTask<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        Validate(request);
        var snapshot = new WanModelRegistration(settings.ConfigurationRoot).ReadActive();
        if (!OperatingSystem.IsLinux() || settings.CudaOrdinal < 0 || settings.DeviceBudgetBytes < (1L<<30) ||
            !Path.IsPathFullyQualified(settings.PythonExecutable) || string.IsNullOrWhiteSpace(settings.NodeId))
            throw new InvalidOperationException("Wan requires a configured local Linux CUDA placement.");
        var root = Path.GetFullPath(settings.OutputRoot);
        Directory.CreateDirectory(root);
        await execution.WaitAsync(cancellationToken);
        var id = Guid.NewGuid().ToString("N");
        var work = Path.Combine(root,"."+id);
        var target = Path.Combine(root,id);
        try
        {
            Directory.CreateDirectory(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string? start = null;
            if (!request.StartFrame.IsEmpty)
            {
                start = Path.Combine(work,"input");
                await File.WriteAllBytesAsync(start,request.StartFrame.ToArray(),cancellationToken);
            }
            string video = Path.Combine(work,"clip.mp4");
            var input = new { prompt=request.Prompt, seed=request.Seed, width=request.Width,height=request.Height,
                frames=request.Frames, fps=request.FramesPerSecond, steps=request.SamplingSteps, startFrame=start,
                snapshot, output=video, deviceOrdinal=settings.CudaOrdinal, deviceBudgetBytes=settings.DeviceBudgetBytes };
            var command = new ProcessStartInfo(settings.PythonExecutable) { WorkingDirectory=work,UseShellExecute=false,
                RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true };
            command.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,"engine","wan_engine.py"));
            command.Environment["AIKERNEL_WAN_BRIDGE"] = Path.GetFullPath(settings.RuntimeDirectory);
            command.Environment["AIKERNEL_WAN_SWAP"] = work;
            command.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            command.Environment["HF_HUB_OFFLINE"] = "1";
            using var process = Process.Start(command) ?? throw new InvalidOperationException("Wan engine failed to start.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                await process.StandardInput.WriteAsync(JsonSerializer.Serialize(input).AsMemory(),cancellationToken);
                process.StandardInput.Close();
                await process.WaitForExitAsync(cancellationToken);
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree:true);
                await process.WaitForExitAsync(CancellationToken.None);
                await Task.WhenAll(stdout,stderr);
            }
            if (process.ExitCode!=0) throw new InvalidOperationException($"Wan generation failed (exit {process.ExitCode}).");
            using var record = JsonDocument.Parse(await stdout);
            var m = record.RootElement;
            using (var stream = File.OpenRead(video))
            {
                if (stream.Length==0 || m.GetProperty("rawSha256").GetString()?.Length!=64 ||
                    m.GetProperty("deviceOrdinal").GetInt32()!=settings.CudaOrdinal ||
                    m.GetProperty("profileSha256").GetString()!=WanModelRegistration.ProfileHash ||
                    m.GetProperty("devicePageIns").GetInt64()<=0 ||
                    Convert.ToHexStringLower(await SHA256.HashDataAsync(stream,cancellationToken))!=m.GetProperty("sha256").GetString())
                    throw new InvalidDataException("Wan output verification failed.");
            }
            if (start is not null) File.Delete(start);
            var provenance = new { model=m.Clone(), parameters=new {request.Prompt,request.Seed,request.Width,request.Height,
                request.Frames,request.FramesPerSecond,request.SamplingSteps,
                startFrameSha256=request.StartFrame.IsEmpty?null:Convert.ToHexStringLower(SHA256.HashData(request.StartFrame.Span))},
                placement=new {settings.NodeId,settings.CudaOrdinal,settings.DeviceBudgetBytes,mode="explicit-local"} };
            await File.WriteAllTextAsync(Path.Combine(work,"provenance.json"),JsonSerializer.Serialize(provenance),cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(work,target);
            return new(){ VideoPath=Path.Combine(target,"clip.mp4"),ProvenancePath=Path.Combine(target,"provenance.json"),
                VideoSha256=m.GetProperty("sha256").GetString()! };
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work,true); }
            finally { execution.Release(); }
        }
    }

    static void Validate(VideoGenerationRequest r)
    {
        if (!r.EndFrame.IsEmpty) throw new NotSupportedException("End-frame conditioning requires a separately registered model.");
        ReadOnlySpan<byte> image = r.StartFrame.Span;
        ReadOnlySpan<byte> png = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
        ReadOnlySpan<byte> jpeg = [0xff, 0xd8, 0xff];
        if (!image.IsEmpty && !image.StartsWith(png) && !image.StartsWith(jpeg))
            throw new ArgumentException("The start image must be PNG or JPEG.", nameof(r));

        if (string.IsNullOrWhiteSpace(r.Prompt) || r.Prompt.Length>8192 || r.Seed<0 ||
            r.Width is <32 or >1280 || r.Height is <32 or >1280 || r.Width%32!=0 || r.Height%32!=0 ||
            r.Frames is <5 or >121 || (r.Frames-1)%4!=0 || (long)r.Width*r.Height*r.Frames>832L*480*17 ||
            r.FramesPerSecond is <1 or >60 || r.SamplingSteps is <1 or >64 || r.StartFrame.Length>8*1024*1024)
            throw new ArgumentException("Invalid prompt, geometry, duration, seed or input size.",nameof(r));
    }
}
