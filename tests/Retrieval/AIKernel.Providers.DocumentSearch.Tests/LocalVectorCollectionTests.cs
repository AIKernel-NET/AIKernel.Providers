using AIKernel.Providers.DocumentSearch;

public sealed class LocalVectorCollectionTests
{
    [Fact]
    public async Task RejectsChangedSourcesAndEncoderAndKeepsPreviousIndexOnFailedRebuild()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            string path = Path.Combine(directory, "test.index");
            var encoder = new VectorModel("test", "revision-1", 2);
            var recipe = new VectorBuildRecipe(encoder, "UTF-8, one passage per source",
                [VectorSource.FromText("b", "beta"), VectorSource.FromText("a", "alpha")]);
            Task<string> Read(string id, CancellationToken ct) => Task.FromResult(id == "a" ? "alpha" : "beta");
            Task<float[]> Embed(string text, CancellationToken ct) => Task.FromResult<float[]>([1, 0]);
            await LocalVectorCollection.BuildAsync(path, recipe, encoder, Read, Embed, ct);
            var original = File.ReadAllBytes(path);
            var index = LocalVectorCollection.Open(path, recipe, encoder);
            var hits = await index.SearchAsync(encoder, [1, 0], 2, Read, ct);
            Assert.Equal(new[] { "a", "b" }, hits.Select(h => h.Source.Id));
            Assert.Throws<InvalidDataException>(() => LocalVectorCollection.Open(path, recipe, encoder with { Revision = "v2" }));
            await Assert.ThrowsAsync<InvalidDataException>(() => index.SearchAsync(encoder with { Id = "other" }, [1, 0], 1, Read, ct));
            await Assert.ThrowsAsync<InvalidDataException>(() => index.SearchAsync(encoder, [1], 1, Read, ct));
            await Assert.ThrowsAsync<InvalidDataException>(() => index.SearchAsync(encoder, [float.NaN, 0], 1, Read, ct));
            await Assert.ThrowsAsync<InvalidDataException>(() => index.SearchAsync(encoder, [1, 0], 1, (_, _) => Task.FromResult("changed"), ct));
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalVectorCollection.BuildAsync(path, recipe, encoder, Read,
                (_, _) => Task.FromResult<float[]>([0, 0]), ct));
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
