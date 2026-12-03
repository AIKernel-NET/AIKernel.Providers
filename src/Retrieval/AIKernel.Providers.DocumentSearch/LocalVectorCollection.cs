using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIKernel.Providers.DocumentSearch;

/// <summary>Encoder identity, immutable revision and output size used for both passages and queries.</summary>
public sealed record VectorModel(string Id, string Revision, int Dimensions);

/// <summary>Stable chunk identifier and SHA-256 of its exact UTF-8 text.</summary>
public sealed record VectorSource(string Id, string Sha256)
{
    /// <summary>Registers one already-split chunk in a build recipe.</summary>
    public static VectorSource FromText(string id, string text) =>
        new(id, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
}

/// <summary>Keep this recipe alongside the original chunks so the index can be rebuilt.</summary>
public sealed record VectorBuildRecipe(VectorModel Model, string Preparation, VectorSource[] Sources,
    string Quantization = "symmetric-int8/per-vector-max/127/nearest-even");

/// <summary>A cosine similarity and a reference back to the original chunk.</summary>
public sealed record VectorMatch(VectorSource Source, double Score, string Text);

/// <summary>An exhaustive cosine search over quantized passages in a small local collection.</summary>
public sealed class LocalVectorCollection
{
    private sealed record Row(string Id, double Scale, byte[] Codes);
    private sealed record IndexFile(string Format, string Checksum, Row[] Rows);
    private const string Format = "aikernel-int8-cosine-v2";
    private readonly VectorBuildRecipe recipe;
    private readonly Row[] rows;

    private LocalVectorCollection(VectorBuildRecipe recipe, Row[] rows) => (this.recipe, this.rows) = (recipe, rows);

    /// <summary>Builds a complete replacement from checked source text. A failed build preserves the last complete index.</summary>
    public static async Task<LocalVectorCollection> BuildAsync(string path, VectorBuildRecipe recipe, VectorModel encoder,
        Func<string, CancellationToken, Task<string>> readSource,
        Func<string, CancellationToken, Task<float[]>> embedDocument, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readSource);
        ArgumentNullException.ThrowIfNull(embedDocument);
        recipe = Validate(recipe, encoder);
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var rows = new Row[recipe.Sources.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = recipe.Sources[i];
            string text = await readSource(source.Id, cancellationToken).ConfigureAwait(false);
            VerifyText(source, text);
            var vector = await embedDocument(text, cancellationToken).ConfigureAwait(false);
            Norm(vector, encoder.Dimensions);
            double scale = vector.Max(value => (double)Math.Abs(value)) / 127;
            rows[i] = new(source.Id, scale, vector.Select(value =>
                checked((byte)(127 + Math.Round(value / scale, MidpointRounding.ToEven)))).ToArray());
        }
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(output, new IndexFile(Format, Checksum(recipe, rows), rows), cancellationToken: cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
        return new(recipe, rows);
    }

    /// <summary>Reopens the persisted collection only with its original recipe and model.</summary>
    public static LocalVectorCollection Open(string path, VectorBuildRecipe recipe, VectorModel encoder)
    {
        recipe = Validate(recipe, encoder);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        IndexFile? index;
        try { index = JsonSerializer.Deserialize<IndexFile>(file); }
        catch (JsonException error)
        {
            throw new InvalidDataException("Invalid index JSON. Rebuild from the recorded sources and recipe.", error);
        }
        if (index is null || index.Format != Format || index.Rows?.Length != recipe.Sources.Length)
            throw new InvalidDataException("Index does not match its build recipe. Rebuild from the recorded sources.");
        for (int i = 0; i < index.Rows.Length; i++)
        {
            if (index.Rows[i]?.Id != recipe.Sources[i].Id)
                throw new InvalidDataException("Index source order is invalid. Rebuild the index.");
            var row = index.Rows[i];
            if (!double.IsFinite(row.Scale) || row.Scale <= 0 || row.Codes?.Length != encoder.Dimensions ||
                row.Codes.Contains(byte.MaxValue) || !row.Codes.Any(x => x is 0 or 254))
                throw new InvalidDataException("Invalid quantized vector. Rebuild from the source recipe.");
        }
        if (index.Checksum != Checksum(recipe, index.Rows))
            throw new InvalidDataException("Index checksum differs from the recipe or vectors. Rebuild from the recorded sources.");
        return new(recipe, index.Rows);
    }

    /// <summary>Searches using the query encoder and breaks equal scores by ordinal source ID.</summary>
    public async Task<IReadOnlyList<VectorMatch>> SearchAsync(VectorModel encoder, float[] query, int limit,
        Func<string, CancellationToken, Task<string>> readSource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readSource);
        CheckModel(recipe.Model, encoder);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        double queryNorm = Norm(query, encoder.Dimensions);
        var nearest = rows.Select((row, i) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            double dot = 0, squares = 0;
            // The positive per-vector scale cancels in cosine similarity.
            for (int j = 0; j < query.Length; j++)
            {
                int code = row.Codes[j] - 127;
                dot += (double)query[j] * code;
                squares += code * code;
            }
            return (Source: recipe.Sources[i], Score: dot / (queryNorm * Math.Sqrt(squares)));
        }).OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Source.Id, StringComparer.Ordinal).Take(limit);
        var hits = new List<VectorMatch>();
        foreach (var hit in nearest)
        {
            string text = await readSource(hit.Source.Id, cancellationToken).ConfigureAwait(false);
            VerifyText(hit.Source, text);
            hits.Add(new(hit.Source, hit.Score, text));
        }
        return hits;
    }

    private static VectorBuildRecipe Validate(VectorBuildRecipe recipe, VectorModel encoder)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(recipe.Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(recipe.Model.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(recipe.Model.Revision);
        ArgumentOutOfRangeException.ThrowIfLessThan(recipe.Model.Dimensions, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(recipe.Preparation);
        if (recipe.Quantization != "symmetric-int8/per-vector-max/127/nearest-even")
            throw new InvalidDataException("Unsupported quantization. Use the int8 recipe or rebuild with a compatible implementation.");
        ArgumentNullException.ThrowIfNull(recipe.Sources);
        CheckModel(recipe.Model, encoder);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in recipe.Sources)
            if (source is null || string.IsNullOrWhiteSpace(source.Id) || !seen.Add(source.Id) ||
                source.Sha256 is not { Length: 64 } || !source.Sha256.All(char.IsAsciiHexDigitLower))
                throw new InvalidDataException("Register unique source IDs with lowercase UTF-8 SHA-256 digests.");
        return recipe with { Sources = recipe.Sources.OrderBy(s => s.Id, StringComparer.Ordinal).ToArray() };
    }

    private static void CheckModel(VectorModel expected, VectorModel actual)
    {
        if (expected != actual)
            throw new InvalidDataException($"Encoder mismatch. Expected {expected}; received {actual}. Use the recorded encoder or rebuild a new collection.");
    }

    // v2 uses BinaryWriter's length-prefixed UTF-8 strings and little-endian primitive encoding.
    private static string Checksum(VectorBuildRecipe recipe, Row[] rows)
    {
        using var hash = SHA256.Create();
        using var sink = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        using (var writer = new BinaryWriter(sink, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Format);
            writer.Write(recipe.Model.Id);
            writer.Write(recipe.Model.Revision);
            writer.Write(recipe.Model.Dimensions);
            writer.Write(recipe.Preparation);
            writer.Write(recipe.Quantization);
            writer.Write(rows.Length);
            for (int i = 0; i < rows.Length; i++)
            {
                writer.Write(recipe.Sources[i].Id);
                writer.Write(recipe.Sources[i].Sha256);
                writer.Write(rows[i].Scale);
                writer.Write(rows[i].Codes);
            }
        }
        sink.FlushFinalBlock();
        return Convert.ToHexStringLower(hash.Hash!);
    }

    private static void VerifyText(VectorSource source, string text)
    {
        if (text is null || VectorSource.FromText(source.Id, text) != source)
            throw new InvalidDataException($"Source hash mismatch for '{source.Id}'. Restore the recorded text or register its new hash.");
    }

    private static double Norm(float[] values, int dimensions)
    {
        if (values is null || values.Length != dimensions)
            throw new InvalidDataException($"Expected a {dimensions}-dimensional vector. Check the encoder and rebuild if it changed.");
        double sum = 0;
        foreach (float value in values) sum += (double)value * value;
        if (!double.IsFinite(sum) || sum <= 0)
            throw new InvalidDataException("A cosine vector must be finite and nonzero. Re-embed the original text.");
        return Math.Sqrt(sum);
    }
}
