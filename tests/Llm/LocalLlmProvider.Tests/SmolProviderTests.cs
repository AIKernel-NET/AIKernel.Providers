using AIKernel.Dtos.Capabilities;
using AIKernel.Providers.LocalLlm;

namespace AIKernel.Providers.Tests;

public sealed class SmolProviderTests
{
    public static bool HasSnapshot => Directory.Exists(Environment.GetEnvironmentVariable("AIKERNEL_TEST_SMOL_SNAPSHOT"));

    [Fact(SkipUnless = nameof(HasSnapshot), Skip = "Requires the registered SmolLM2 SafeTensors snapshot.")]
    public async Task ChatLocalLoadsThePinnedLlamaSnapshotFromItsWeights()
    {
        string folder = Environment.GetEnvironmentVariable("AIKERNEL_TEST_SMOL_SNAPSHOT")!;
        using var invoker = new LocalLlmInvoker(new LocalLlmSettings
        {
            BonsaiModelPath = Path.Combine(folder, "model.safetensors"),
            SystemPrompt = "You are a helpful assistant.",
            ContextTokens = 256,
            MaxNewTokens = 16
        });
        var request = new CapabilityInvocationRequest("smollm2", "local-llm", "chat.local",
            new Dictionary<string, string> { ["prompt"] = "What is the capital of France?" },
            null, null, new Dictionary<string, string>());
        var reply = await invoker.InvokeAsync(request, TestContext.Current.CancellationToken);
        Assert.True(reply.Succeeded, reply.ErrorMessage);
        Assert.Equal("The capital of France is Paris.", reply.Metadata["text"]);
    }
}
