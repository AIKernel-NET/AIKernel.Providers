using AIKernel.Dtos.Retrieval;
using AIKernel.Enums.Retrieval;
using AIKernel.Abstractions.Providers;
using AIKernel.Providers.DocumentSearch;
using AIKernel.Providers.Reranker;

internal static class ScoreAcceptance
{
    internal static async Task<List<object>> MeasureAsync(string root, string catalog, RagPublicationScope scope, string[] questions, string model)
    {
        await using var ranker = new LocalRerankerProvider(new() { ModelDirectory = model, CpuThreads = 2 });
        await ranker.InitializeAsync();
        var provider = new ScopedDocumentSearchProvider(new() { RootDirectory = root, MaxTopK = 3 }, catalog,
            vector: new AllEligible(), reranker: ranker);
        var rows = new List<object>();
        foreach (string question in questions)
        {
            var result = await provider.SearchAsync(new(question, scope, 3, RagSearchStages.Vector | RagSearchStages.Rerank));
            var distribution = result.Distribution ?? throw new InvalidDataException("Missing score distribution");
            if (result.EligibleCount != 3 || result.Materials.Count != 3 || distribution.RawScores.Count != 3
                || !result.Materials.Select(x => x.RelevanceScore).SequenceEqual(distribution.RawScores))
                throw new InvalidDataException("Unexpected scores or candidate set");
            rows.Add(new { question, distribution.ModelId, materials = result.Materials.Select(m => new { m.Source, m.RelevanceScore }).ToArray() });
        }
        return rows;
    }

    // Present all authorized passages to the real reranker to capture positive and competing scores.
    private sealed class AllEligible : IScopedVectorIndex
    {
        public Task<IReadOnlyList<string>> SearchAsync(RagPublicationScope scope, IReadOnlyList<string> eligible,
            string query, int limit, CancellationToken token) => Task.FromResult<IReadOnlyList<string>>(eligible.Take(limit).ToArray());
    }
}
