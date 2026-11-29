using AIKernel.Kernel.Inference;
using AIKernel.Abstractions.Models;
using AIKernel.Abstractions.Providers;
using AIKernel.Common.Results;
using AIKernel.Dtos.Capabilities;
using AIKernel.Dtos.Core;
using AIKernel.Dtos.Routing;

namespace AIKernel.Providers.LocalLlm;

/// <summary>
/// [EN] Official AIKernel external provider for local LLM runtimes.
/// [JA] local LLM runtime 向けの AIKernel 公式外部 Provider です。
/// </summary>
public sealed class LocalLlmProvider(
    LocalLlmSettings settings) : IProvider
{
    internal readonly IDenseRegistrationLease Registration = LocalModelReader.Bind(settings);
    internal readonly LocalLlmSettings _settings = settings;

    /// <summary>
    /// [EN] Initializes the provider with default settings for dynamic loading.
    /// [JA] dynamic loading 用の default settings で Provider を初期化します。
    /// </summary>
    public LocalLlmProvider()
        : this(new LocalLlmSettings())
    {
    }

    /// <summary>
    /// [EN] Provides the ProviderId provider contract member.
    /// [JA] ProviderId の provider contract member を提供します。
    /// </summary>
    public string ProviderId => _settings.ProviderId;

    /// <summary>
    /// [EN] Provides the Name provider contract member.
    /// [JA] Name の provider contract member を提供します。
    /// </summary>
    public string Name => _settings.Name;

    /// <summary>
    /// [EN] Provides the Version provider contract member.
    /// [JA] Version の provider contract member を提供します。
    /// </summary>
    public string Version => _settings.Version;

    /// <summary>
    /// [EN] Provides the GetCapabilities provider contract member.
    /// [JA] GetCapabilities の provider contract member を提供します。
    /// </summary>
    public IProviderCapabilities GetCapabilities() => LocalLlmProviderCapabilities.Instance;

    /// <summary>
    /// [EN] Provides the IsAvailableAsync provider contract member.
    /// [JA] IsAvailableAsync の provider contract member を提供します。
    /// </summary>
    public Task<bool> IsAvailableAsync() => Registration.IsAvailableAsync();

    /// <summary>
    /// [EN] Provides the InitializeAsync provider contract member.
    /// [JA] InitializeAsync の provider contract member を提供します。
    /// </summary>
    public Task InitializeAsync() => SetRegistrationActive(true);

    /// <summary>
    /// [EN] Provides the ShutdownAsync provider contract member.
    /// [JA] ShutdownAsync の provider contract member を提供します。
    /// </summary>
    public Task ShutdownAsync() => SetRegistrationActive(false);

    private Task SetRegistrationActive(bool active)
    {
        Registration.SetActive(active);
        return Task.CompletedTask;
    }

    /// <summary>
    /// [EN] Provides the GetHealthAsync provider contract member.
    /// [JA] GetHealthAsync の provider contract member を提供します。
    /// </summary>
    public Task<ProviderHealthStatus> GetHealthAsync() => LocalRegistrationHealth.Snapshot(Registration.Initialized);

    /// <summary>
    /// [EN] Creates a provider capability descriptor from the current settings.
    /// [JA] 現在の設定から provider capability descriptor を作成します。
    /// </summary>
    public CapabilityModuleDescriptor ToCapabilityDescriptor()
        => LocalLlmCapabilityContracts.ToContract(
            new LocalLlmCapabilityDescriptor(
                ProviderId,
                _settings.Runtime,
                _settings.ToMetadata()));

    /// <summary>Creates a disposable chat invoker using this provider's host settings.</summary>
    public LocalLlmInvoker CreateInvoker() => new(this);
}

internal static class LocalRegistrationHealth
{
    internal static Task<ProviderHealthStatus> Snapshot(bool initialized) =>
        Task.FromResult(new ProviderHealthStatus(initialized,
            MonadicDecision.SelectText(initialized, "Provider is not initialized.", "Provider initialized."), DateTime.UtcNow, 0));
}

internal sealed class LocalLlmProviderCapabilities : IProviderCapabilities
{
    private static readonly string[] Operations =
    [
        "chat.local"
    ];

    private static readonly string[] DataTypes =
    [
        "text"
    ];

    private static readonly IReadOnlyList<string> OperationView = [.. Operations];
    private static readonly IReadOnlyList<string> DataTypeView = [.. DataTypes];
    internal static readonly LocalLlmProviderCapabilities Instance = new();

    /// <summary>
    /// [EN] Provides the SupportedOperations public provider contract surface.
    /// [JA] SupportedOperations の public provider contract surface を提供します。
    /// </summary>
    public IReadOnlyList<string> SupportedOperations => OperationView;

    /// <summary>
    /// [EN] Provides the SupportedDataTypes public provider contract surface.
    /// [JA] SupportedDataTypes の public provider contract surface を提供します。
    /// </summary>
    public IReadOnlyList<string> SupportedDataTypes => DataTypeView;

    /// <summary>
    /// [EN] Provides the MaxConcurrentConnections public provider contract surface.
    /// [JA] MaxConcurrentConnections の public provider contract surface を提供します。
    /// </summary>
    public int MaxConcurrentConnections => 1;

    /// <summary>
    /// [EN] Provides the RateLimit public provider contract surface.
    /// [JA] RateLimit の public provider contract surface を提供します。
    /// </summary>
    public RateLimitInfo? RateLimit => null;

    /// <summary>
    /// [EN] Provides the Vector public provider contract surface.
    /// [JA] Vector の public provider contract surface を提供します。
    /// </summary>
    public ModelCapacityVector Vector => new();

    /// <summary>
    /// [EN] Provides the GetDynamicCapacities public provider contract surface.
    /// [JA] GetDynamicCapacities の public provider contract surface を提供します。
    /// </summary>
    public IDictionary<string, float>? GetDynamicCapacities(
        IExecutionConstraints constraints)
        => null;

    /// <summary>
    /// [EN] Provides the GetCapabilityProfile public provider contract surface.
    /// [JA] GetCapabilityProfile の public provider contract surface を提供します。
    /// </summary>
    public ICapabilityProfile? GetCapabilityProfile() => null;

    /// <summary>
    /// [EN] Provides the SupportsOperation public provider contract surface.
    /// [JA] SupportsOperation の public provider contract surface を提供します。
    /// </summary>
    public bool SupportsOperation(string operation)
        => Operations.Contains(operation, StringComparer.Ordinal);

    /// <summary>
    /// [EN] Provides the SupportsDataType public provider contract surface.
    /// [JA] SupportsDataType の public provider contract surface を提供します。
    /// </summary>
    public bool SupportsDataType(string dataType)
        => DataTypes.Contains(dataType, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// [EN] Provides the SupportsQuantization public provider contract surface.
    /// [JA] SupportsQuantization の public provider contract surface を提供します。
    /// </summary>
    public bool SupportsQuantization(string quantizationLevel) => false;

    /// <summary>
    /// [EN] Provides the SupportsQueryAugmentation public provider contract surface.
    /// [JA] SupportsQueryAugmentation の public provider contract surface を提供します。
    /// </summary>
    public bool SupportsQueryAugmentation => false;

    /// <summary>
    /// [EN] Provides the SupportsQueryDecomposition public provider contract surface.
    /// [JA] SupportsQueryDecomposition の public provider contract surface を提供します。
    /// </summary>
    public bool SupportsQueryDecomposition => false;

    /// <summary>
    /// [EN] Provides the SupportsQueryRouting public provider contract surface.
    /// [JA] SupportsQueryRouting の public provider contract surface を提供します。
    /// </summary>
    public bool SupportsQueryRouting => false;

    /// <summary>
    /// [EN] Provides the MaxQueryParts public provider contract surface.
    /// [JA] MaxQueryParts の public provider contract surface を提供します。
    /// </summary>
    public int MaxQueryParts => 0;

    /// <summary>
    /// [EN] Provides the SupportedQueryProcessingOperations public provider contract surface.
    /// [JA] SupportedQueryProcessingOperations の public provider contract surface を提供します。
    /// </summary>
    public IReadOnlyList<string> SupportedQueryProcessingOperations => [];

    /// <summary>
    /// [EN] Provides the SupportsQueryProcessingOperation public provider contract surface.
    /// [JA] SupportsQueryProcessingOperation の public provider contract surface を提供します。
    /// </summary>
    public bool SupportsQueryProcessingOperation(string operation) => false;

    /// <summary>
    /// [EN] Provides the SupportsEmbedding public provider contract surface.
    /// [JA] SupportsEmbedding の public provider contract surface を提供します。
    /// </summary>
    public bool SupportsEmbedding => false;

    /// <summary>
    /// [EN] Provides the EmbeddingDimensions public provider contract surface.
    /// [JA] EmbeddingDimensions の public provider contract surface を提供します。
    /// </summary>
    public int? EmbeddingDimensions => null;

    /// <summary>
    /// [EN] Provides the SupportedEmbeddingModels public provider contract surface.
    /// [JA] SupportedEmbeddingModels の public provider contract surface を提供します。
    /// </summary>
    public IReadOnlyList<string> SupportedEmbeddingModels => [];
}
