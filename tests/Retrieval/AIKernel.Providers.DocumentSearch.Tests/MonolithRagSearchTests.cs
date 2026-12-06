using System.Net;
using System.Text;
using System.Text.Json;
using AIKernel.Providers.DocumentSearch;

namespace AIKernel.Providers.DocumentSearch.Tests;

public sealed class MonolithRagSearchTests
{
    [Fact]
    public async Task SearchPreservesTheSelectedIndexSourceAndScore()
    {
        const string response = """
            {"indexId":"manual","hits":[{"source":{"documentId":"a/b","chunkNumber":2,"source":"docs/a.md"},
            "text":"根拠","score":0.75}]}
            """;
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://example.invalid/api/v1/rag/indexes/manual/search", request.RequestUri!.AbsoluteUri);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("根拠", body.RootElement.GetProperty("query").GetString());
            Assert.Equal(1, body.RootElement.GetProperty("topK").GetInt32());
            return Json(response);
        }));
        var hit = Assert.Single(await Provider(client).SearchAsync("根拠", 1, TestContext.Current.CancellationToken));
        Assert.Equal("根拠", hit.RawData);
        Assert.Equal("monolith:manual/a%2Fb#chunk=2", hit.Source);
        Assert.Equal(0.75, hit.RelevanceScore);
        Assert.Equal("docs/a.md", hit.Metadata!["document_source"]);
        Assert.False(hit.Metadata.ContainsKey("document_sha256"));
    }

    [Theory]
    [InlineData("""{"indexId":"other","hits":[]}""")]
    [InlineData("""{"indexId":"manual","hits":[null]}""")]
    [InlineData("""{"indexId":"manual","hits":[{"source":{"documentId":"a","chunkNumber":1},"text":"ok"}]}""")]
    public async Task UnexpectedIndexOrIncompleteHitsFail(string json)
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Json(json))));
        await Assert.ThrowsAsync<InvalidDataException>(() => Provider(client).SearchAsync("x", 1, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InvalidInputsAndPreCancellationNeverSend()
    {
        using var client = new HttpClient(new Handler((_, _) => throw new InvalidOperationException()));
        var provider = Provider(client);
        Assert.Throws<ArgumentException>(() => new MonolithRagSearchProvider(client, new Uri("https://example.invalid/"), "../other"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => provider.SearchAsync("x", 11, TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SearchAsync("x", 1, new CancellationToken(true)));
    }

    private static MonolithRagSearchProvider Provider(HttpClient client) =>
        new(client, new Uri("https://example.invalid/api/"), "manual");

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
