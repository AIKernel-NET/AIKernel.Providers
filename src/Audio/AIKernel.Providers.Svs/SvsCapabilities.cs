using AIKernel.Abstractions.Models;
using AIKernel.Abstractions.Providers;
using AIKernel.Dtos.Core;
using AIKernel.Dtos.Routing;
namespace AIKernel.Providers.Svs;

internal sealed class SvsCapabilities : IProviderCapabilities
{
    public IReadOnlyList<string> SupportedOperations => ["svs.synthesize"];
    public IReadOnlyList<string> SupportedDataTypes => ["musicxml", "audio"];
    public int MaxConcurrentConnections => 1;
    public RateLimitInfo? RateLimit => null;
    public ModelCapacityVector Vector => new();
    public IDictionary<string, float>? GetDynamicCapacities(IExecutionConstraints constraints) => null;
    public ICapabilityProfile? GetCapabilityProfile() => null;
    public bool SupportsOperation(string operation) => operation == "svs.synthesize";
    public bool SupportsDataType(string dataType) => dataType is "musicxml" or "audio";
    public bool SupportsQuantization(string quantizationLevel) => false;
    public bool SupportsQueryAugmentation => false;
    public bool SupportsQueryDecomposition => false;
    public bool SupportsQueryRouting => false;
    public int MaxQueryParts => 0;
    public IReadOnlyList<string> SupportedQueryProcessingOperations => [];
    public bool SupportsQueryProcessingOperation(string operation) => false;
    public bool SupportsEmbedding => false;
    public int? EmbeddingDimensions => null;
    public IReadOnlyList<string> SupportedEmbeddingModels => [];
}
