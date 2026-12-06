using AIKernel.Contracts.Video;
using AIKernel.Providers.Wan;

namespace Wan.Tests;

public sealed class WanGateTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("wan-gate-");
    private static readonly VideoGenerationRequest Clip = new()
    {
        Prompt = "A lantern", Seed = 1, Width = 192, Height = 128,
        Frames = 9, FramesPerSecond = 8, SamplingSteps = 4
    };

    private WanVideoProvider CreateProvider() => new(new WanVideoSettings
    {
        NodeId = "test", CudaOrdinal = 0, ConfigurationRoot = root.FullName,
        OutputRoot = Path.Combine(root.FullName, "results"), RuntimeDirectory = root.FullName,
        PythonExecutable = Path.Combine(root.FullName, "must-never-run")
    });

    [Theory]
    [InlineData(31, 128, 9)]
    [InlineData(192, 126, 9)]
    [InlineData(192, 128, 8)]
    [InlineData(1280, 1280, 121)]
    public async Task RejectsInvalidClipBeforeRegistration(int w, int h, int n)
    {
        var provider = CreateProvider();
        await Assert.ThrowsAsync<ArgumentException>(() => provider.GenerateAsync(
            Clip with { Width = w, Height = h, Frames = n }, TestContext.Current.CancellationToken).AsTask());
        Assert.Empty(root.GetFileSystemInfos());
    }

    [Fact]
    public async Task RejectsEndFrameBeforeStartingWorker()
    {
        var provider = CreateProvider();
        await Assert.ThrowsAsync<NotSupportedException>(() => provider.GenerateAsync(
            Clip with { EndFrame = new byte[] { 1 } }, TestContext.Current.CancellationToken).AsTask());
        Assert.Empty(root.GetFileSystemInfos());
    }

    [Fact]
    public async Task RejectsUnsupportedStartImageBeforeOpeningTheCatalog()
    {
        var input = Clip with { StartFrame = "not-an-image"u8.ToArray() };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            CreateProvider().GenerateAsync(input, TestContext.Current.CancellationToken).AsTask());
        Assert.Empty(root.GetFileSystemInfos());
    }

    [Fact]
    public async Task CancelledRequestCreatesNoOutput()
    {
        var provider = CreateProvider();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.GenerateAsync(Clip, new CancellationToken(true)).AsTask());
        Assert.Empty(root.GetFileSystemInfos());
    }

    [Fact]
    public async Task RequiresActivationBeforeGeneration()
    {
        await Assert.ThrowsAnyAsync<IOException>(() => CreateProvider().GenerateAsync(Clip, TestContext.Current.CancellationToken).AsTask());
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "results")));
    }

    [Fact]
    public async Task CorruptSnapshotCannotReplacePreviousReceipt()
    {
        var registry = new WanModelRegistration(root.FullName);
        var catalog = root.CreateSubdirectory("standard-models");
        var receipt = Path.Combine(catalog.FullName, "wan-ai--wan2.2-ti2v-5b-diffusers.active.json");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(receipt, "previous registration", token);
        // Same 499-byte length as the pinned upstream model index.
        await File.WriteAllBytesAsync(Path.Combine(root.FullName, "model_index.json"), new byte[499], token);
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.ActivateAsync(root.FullName, token));
        Assert.Equal("previous registration", await File.ReadAllTextAsync(receipt, token));
        Assert.Single(catalog.GetFiles());
    }

    public void Dispose() => root.Delete(recursive: true);
}
