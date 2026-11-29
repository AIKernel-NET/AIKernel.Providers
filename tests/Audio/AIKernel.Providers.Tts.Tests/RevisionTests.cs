using AIKernel.Dtos.Capabilities;
namespace AIKernel.Providers.Tts.Tests;

public sealed class RevisionTests
{
    private static readonly byte[] Wave = Convert.FromHexString("524946462C00000057415645666D74201000000001000100C05D000080BB00000200100064617461080000001000F0FF1000F0FF");

    private sealed class Engine(string behavior) : ITtsEngine
    {
        public Task<TtsRuntimeHealth?> GetHealthAsync(CancellationToken token) =>
            Task.FromResult<TtsRuntimeHealth?>(new("test", ["ja"], ["nano"],
                behavior == "legacy" ? null : ["preset_id", "preset_revision", "fallback_policy"]));

        public Task<TtsRenderResult> SynthesizeAsync(TtsRenderRequest request, CancellationToken token)
        {
            if (behavior == "missing") throw new TtsEngineException("TTS_REVISION_NOT_FOUND", "Unknown revision.");
            var fallback = behavior is "fallback" or "wrong-fallback";
            return Task.FromResult(new TtsRenderResult(Wave, fallback ? "alternate" : "test", "nano",
                "model", "r2", "broadcast", behavior is "wrong" or "wrong-fallback" ? "B" : "A",
                null, fallback, fallback ? "primary_unavailable" : null));
        }
    }

    [Theory]
    [InlineData("normal", "forbid", null)]
    [InlineData("legacy", "forbid", "TTS_SELECTION_UNSUPPORTED")]
    [InlineData("wrong", "forbid", "TTS_SELECTION_MISMATCH")]
    [InlineData("missing", "forbid", "TTS_REVISION_NOT_FOUND")]
    [InlineData("fallback", "allow", null)]
    [InlineData("fallback", "forbid", "TTS_FALLBACK_FORBIDDEN")]
    [InlineData("wrong-fallback", "allow", "TTS_SELECTION_MISMATCH")]
    public async Task PinSurvivesRuntimeSelection(string behavior, string policy, string? error)
    {
        var provider = new TtsProvider(new() { Engine = "test", Language = "ja", Voice = "nano" }, new Engine(behavior));
        await provider.InitializeAsync();
        var result = await provider.InvokeAsync(new("call", "tts", "tts.synthesize",
            new Dictionary<string,string> { ["text"]="おかえりなさい。", ["preset_id"]="broadcast", ["preset_revision"]="A", ["fallback_policy"]=policy },
            null, null, new Dictionary<string,string>()), TestContext.Current.CancellationToken);
        Assert.Equal(error, result.ErrorCode);
        Assert.Equal(error is null, result.Succeeded);
        if (result.Succeeded)
        {
            Assert.Equal("A", result.Metadata["preset_revision"]);
            Assert.Equal(behavior == "fallback" ? "primary_unavailable" : "none", result.Metadata["fallback_reason"]);
        }
        else { Assert.Null(result.OutputHash); Assert.False(result.Metadata.ContainsKey("audio_base64")); }
    }
}
