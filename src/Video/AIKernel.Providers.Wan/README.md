# Wan 2.2 video generation

This development Provider accepts text or a single PNG/JPEG start image and returns a private H.264 clip with a JSON provenance record. Its engine implements UMT5, the TI2V diffusion transformer, the shifted flow-Euler sampler and the Wan video autoencoder. The evaluation profile uses four denoising steps and classifier-free guidance 5. Use the steps setting to select a different number of steps.

## Local setup

Use Linux, .NET 11, CUDA-capable PyTorch, and the Python packages in `engine/requirements.txt`. Build with adjacent AIKernel.NET and AIKernel.Providers checkouts. Publish `Runtime/Wan.Runtime.csproj` to a local directory with its runtime configuration and dependencies for Python.NET. Set `DOTNET_ROOT` when the .NET runtime uses a custom installation path.

Download the listed files for `Wan-AI/Wan2.2-TI2V-5B-Diffusers` at revision `b8fff7315c768468a5333511427288870b2e9635` to a private, operator-managed, read-only model directory. Retain the model license with the files. `engine/wan-ti2v-5b.json` gives sizes and SHA-256 for the required snapshot. During activation the registrar verifies each file. Generation verifies the opened snapshot before it passes weight pages to the selected CUDA device.

```csharp
var settings = new WanVideoSettings
{
    NodeId = nodeId, CudaOrdinal = ordinal, DeviceBudgetBytes = 8L << 30,
    PythonExecutable = pythonPath, RuntimeDirectory = publishedBridgeDirectory,
    ConfigurationRoot = privateConfigurationDirectory, OutputRoot = privateOutputDirectory
};
await new WanModelRegistration(settings.ConfigurationRoot).ActivateAsync(snapshotDirectory, cancellationToken);
var provider = new WanVideoProvider(settings);
var result = await provider.GenerateAsync(new VideoGenerationRequest
{
    Prompt = "A warm paper lantern sways slowly over a dark blue lake.",
    Seed = 72121, Width = 192, Height = 128, Frames = 9, FramesPerSecond = 8, SamplingSteps = 4
}, cancellationToken);
```

Set `StartFrame` to encoded image bytes for image-to-video. Read `VideoPath`, `VideoSha256` and `ProvenancePath` from the returned result. An error or cancellation before completion leaves no committed clip. Provision a private output directory because provenance contains the prompt. The peak CUDA allocator metric excludes the CUDA context and the separate driver page arena.

## Placement and model scope

For the 0.4.0 contracts, the operator selects the local node and CUDA ordinal. Provenance records the actual GPU, time, seed, settings, model revision, file and raw-frame digests, and virtual-memory counters. The next shared-contract revision is the integration point for a video Provider kind and GPU-only scheduling. The current footprint uses one AIKernel virtual memory arena for all shards with immutable backing, 64 MiB of RAM pages, and 128 MiB of CUDA pages. Live model tensors and activations consume additional device memory within the worker allocator budget.

TI2V-5B accepts one start image. The two-endpoint candidate is separately distributed as `alibaba-pai/Wan2.2-Fun-5B-InP` and requires its own profile, evaluation and provenance. A14B requires separate high- and low-noise expert evaluation. This project currently packages neither weights nor a release artifact.

[TI2V-5B official snapshot](https://huggingface.co/Wan-AI/Wan2.2-TI2V-5B-Diffusers/tree/b8fff7315c768468a5333511427288870b2e9635) · [Fun-5B-InP model card](https://huggingface.co/alibaba-pai/Wan2.2-Fun-5B-InP) · [A14B model card](https://huggingface.co/Wan-AI/Wan2.2-I2V-A14B)
