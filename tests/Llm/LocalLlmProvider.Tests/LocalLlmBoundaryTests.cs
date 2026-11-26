using System.Text.Json;
using AIKernel.Dtos.Capabilities;
using AIKernel.Providers.LocalLlm;
using Provider = AIKernel.Providers.LocalLlm.LocalLlmProvider;

namespace AIKernel.Providers.Tests;

public sealed class LocalLlmBoundaryTests
{
    [Theory]
    [InlineData("chat.local", true, "provider.model_not_registered")]
    [InlineData("CHAT.LOCAL", false, "LOCAL_LLM_OPERATION_NOT_SUPPORTED")]
    [InlineData("embedding.local", false, "provider.model_not_registered")]
    public async Task CapabilityLookupAndExecutionUseTheDeclaredOperationId(
        string operation, bool supported, string expectedError)
    {
        var provider = new Provider();
        Assert.Equal(supported, provider.GetCapabilities().SupportsOperation(operation));
        using var invoker = provider.CreateInvoker();
        var result = await invoker.InvokeAsync(Request(operation), TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Assert.Equal(expectedError, result.ErrorCode);
    }

    [Fact]
    public void ProvidersShareStableReadOnlyCapabilityLists()
    {
        var capabilities = new Provider().GetCapabilities();
        var other = new Provider().GetCapabilities();
        Assert.Same(capabilities, other);
        Assert.Same(capabilities.SupportedOperations, other.SupportedOperations);
        Assert.Same(capabilities.SupportedDataTypes, other.SupportedDataTypes);
        CheckList(capabilities.SupportedOperations, "chat.local");
        CheckList(capabilities.SupportedDataTypes, "text");
        Assert.True(other.SupportsDataType("TEXT"));
    }

    private static void CheckList(IReadOnlyList<string> list, string expected)
    {
        Assert.IsNotType<string[]>(list);
        Assert.Equal(expected, Assert.Single(list));
        if (list is IList<string> mutable)
            Assert.Throws<NotSupportedException>(() => mutable[0] = "replacement");
        Assert.Equal(expected, list[0]);
    }

    [Fact]
    public async Task InitializedDefaultProviderReportsMissingModelOnInvocation()
    {
        var provider = new Provider();
        Assert.Equal("providers.local-llm", provider.ProviderId);
        Assert.False(await provider.IsAvailableAsync());
        await provider.InitializeAsync();
        try
        {
            Assert.True(await provider.IsAvailableAsync());
            using var invoker = provider.CreateInvoker();
            var result = await invoker.InvokeAsync(Request("chat.local"), TestContext.Current.CancellationToken);
            Assert.False(result.Succeeded);
            Assert.Equal("provider.model_not_registered", result.ErrorCode);
        }
        finally
        {
            await provider.ShutdownAsync();
        }
        Assert.False(await provider.IsAvailableAsync());
    }

    [Fact]
    public void ManifestVersionMatchesDefaultDescriptorAndPreservesExplicitVersion()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "local-llm.provider.json")));
        Assert.Equal("local-llm", manifest.RootElement.GetProperty("providerId").GetString());
        Assert.Equal(manifest.RootElement.GetProperty("version").GetString(),
            new Provider().ToCapabilityDescriptor().Version);
        var provider = new Provider(new LocalLlmSettings { ProviderId = "local-llm", Version = "host-selected" });
        var descriptor = provider.ToCapabilityDescriptor();
        Assert.Equal("local-llm", descriptor.CapabilityId);
        Assert.Equal("host-selected", descriptor.Version);
        Assert.Equal(new Version(0, 1, 4, 0), typeof(Provider).Assembly.GetName().Version);
    }

    private static CapabilityInvocationRequest Request(string operation) => new(
        "local-test", "local-llm", operation, new Dictionary<string, string> { ["prompt"] = "hello" },
        null, null, new Dictionary<string, string>());
}
