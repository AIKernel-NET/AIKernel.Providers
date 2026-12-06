using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIKernel.Abstractions.Providers;
using AIKernel.Dtos.Context;

namespace AIKernel.Providers.DocumentSearch;

/// <summary>Reads cited chunks from one host-selected Monolith knowledge index.</summary>
public sealed class MonolithRagSearchProvider : IRagSearchProvider
{
    private readonly HttpClient client;
    private readonly string indexId;
    private readonly Uri endpoint;

    /// <summary>Uses the supplied authenticated client and a server root ending in a slash.</summary>
    public MonolithRagSearchProvider(HttpClient client, Uri serverRoot, string indexId)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(serverRoot);
        if (!serverRoot.IsAbsoluteUri ||
            !(serverRoot.Scheme == Uri.UriSchemeHttps || serverRoot.Scheme == Uri.UriSchemeHttp && serverRoot.IsLoopback) ||
            serverRoot.UserInfo.Length != 0 || serverRoot.Query.Length != 0 || serverRoot.Fragment.Length != 0 ||
            !serverRoot.AbsolutePath.EndsWith('/'))
            throw new ArgumentException("Specify an HTTPS server root or a loopback HTTP root ending in '/'.", nameof(serverRoot));
        if (indexId is not { Length: > 0 and <= 64 } ||
            !indexId.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
            throw new ArgumentException("Invalid Monolith index ID.", nameof(indexId));

        this.client = client;
        this.indexId = indexId;
        endpoint = new Uri(serverRoot, $"v1/rag/indexes/{indexId}/search");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaterialContextDto>> SearchAsync(
        string query, int topK = 10, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (query.Length > 4000)
            throw new ArgumentException("Monolith accepts at most 4000 query characters.", nameof(query));
        if (topK is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(topK));

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new MonolithQuery(query, topK), MonolithSearchJson.Default.MonolithQuery)
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, cancellationToken);
        var result = await response.Content.ReadFromJsonAsync(MonolithSearchJson.Default.MonolithSearchResult, cancellationToken);
        if (result?.IndexId != indexId || result.Hits is null || result.Hits.Length > topK)
            throw new InvalidDataException("Monolith returned an unexpected index or result count.");

        var retrievedAt = DateTime.UtcNow;
        var materials = new List<MaterialContextDto>(result.Hits.Length);
        foreach (var hit in result.Hits)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (hit?.Source is not { ChunkNumber: > 0 } source || string.IsNullOrWhiteSpace(source.DocumentId) ||
                string.IsNullOrWhiteSpace(hit.Text) || hit.Score is not (>= 0 and <= 1))
                throw new InvalidDataException("Monolith returned an incomplete source or score.");

            var metadata = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["index_id"] = indexId,
                ["document_id"] = source.DocumentId,
                ["chunk_number"] = source.ChunkNumber,
                ["excerpt_sha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hit.Text)))
            };
            if (!string.IsNullOrEmpty(source.Source)) metadata["document_source"] = source.Source;
            if (!string.IsNullOrEmpty(source.Title)) metadata["document_title"] = source.Title;
            string chunk = source.ChunkNumber.ToString(CultureInfo.InvariantCulture);
            materials.Add(new MaterialContextDto
            {
                Source = $"monolith:{indexId}/{Uri.EscapeDataString(source.DocumentId)}#chunk={chunk}",
                RawData = hit.Text,
                RelevanceScore = hit.Score.Value,
                RetrievedAt = retrievedAt,
                Metadata = metadata
            });
        }
        return materials;
    }
}

internal sealed record MonolithQuery(string Query, int TopK);
internal sealed record MonolithSearchResult(string? IndexId, MonolithHit?[]? Hits);
internal sealed record MonolithHit(MonolithSource? Source, string? Text, double? Score);
internal sealed record MonolithSource(string? DocumentId, int ChunkNumber, string? Source, string? Title);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MonolithQuery))]
[JsonSerializable(typeof(MonolithSearchResult))]
internal sealed partial class MonolithSearchJson : JsonSerializerContext;
