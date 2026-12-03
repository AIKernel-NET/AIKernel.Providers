using AIKernel.Providers.DocumentSearch;

public sealed class LocalVectorCollectionTests
{
    [Fact]
    public async Task CanonicalSourceOrderAndQuantizedRowsAreIntegrityChecked()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            string path = Path.Combine(directory, "index.json");
            var model = new VectorModel("encoder", "v1", 3);
            var recipe = new VectorBuildRecipe(model, "one source per chunk",
                [VectorSource.FromText("x", "x"), VectorSource.FromText("y", "y")]);
            Task<string> Read(string id, CancellationToken _) => Task.FromResult(id);
            Task<float[]> Embed(string id, CancellationToken _) =>
                Task.FromResult<float[]>(id == "x" ? [1f, 0.5f, -1f] : [0f, 1f, 0f]);
            await LocalVectorCollection.BuildAsync(path, recipe, model, Read, Embed, ct);
            var index = LocalVectorCollection.Open(path, recipe with { Sources = recipe.Sources.Reverse().ToArray() }, model);
            var hits = await index.SearchAsync(model, [0, 1, 0], 2, Read, ct);
            Assert.Equal("y", hits[0].Source.Id);
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            var codes = json["Rows"]![0]!["Codes"]!;
            Assert.Equal(new byte[] { 254, 191, 0 }, Convert.FromBase64String(codes.GetValue<string>()));
            json["Rows"]![0]!["Codes"] = Convert.ToBase64String([254, 192, 0]);
            File.WriteAllText(path, json.ToJsonString());
            Assert.Throws<InvalidDataException>(() => LocalVectorCollection.Open(path, recipe, model));
            File.WriteAllText(path, "{");
            Assert.Contains("Rebuild", Assert.Throws<InvalidDataException>(() => LocalVectorCollection.Open(path, recipe, model)).Message);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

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
