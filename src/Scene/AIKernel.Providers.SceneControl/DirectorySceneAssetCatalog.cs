using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using AIKernel.Contracts.SceneControl;

namespace AIKernel.Providers.SceneControl;

/// <summary>Observes regular files in operator-owned source directories. IDs are relative paths with forward slashes.</summary>
public sealed class DirectorySceneAssetCatalog : ISceneAssetCatalogProvider
{
    private readonly FrozenDictionary<string,string> roots;
    private readonly FrozenSet<string> formats;

    /// <summary>Configures trusted roots and allowed filename extensions, without leading dots.</summary>
    public DirectorySceneAssetCatalog(IReadOnlyDictionary<string,string> sources, IEnumerable<string> formats)
    {
        if (sources.Any(x => string.IsNullOrWhiteSpace(x.Key) || !Path.IsPathFullyQualified(x.Value)))
            throw new ArgumentException("A source needs an ID and an absolute directory.", nameof(sources));
        roots = sources.ToFrozenDictionary(x => x.Key, x => Path.GetFullPath(x.Value), StringComparer.Ordinal);
        this.formats = formats.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        if (this.formats.Count == 0 || this.formats.Any(x => string.IsNullOrWhiteSpace(x) || !x.All(char.IsAsciiLetterOrDigit)))
            throw new ArgumentException("Specify at least one alphanumeric extension.", nameof(formats));
    }

    private static SceneResult<T> Refuse<T>(SceneFailure reason) => new SceneResult<T>.Refused(reason);

    private static bool Ordinary(FileSystemInfo entry) =>
        (File.GetAttributes(entry.FullName) & FileAttributes.ReparsePoint) == 0;

    private static IEnumerable<FileInfo> Enumerate(DirectoryInfo root, CancellationToken token)
    {
        if (!Ordinary(root)) throw new IOException("Source root is a link.");
        var directories = new Stack<DirectoryInfo>();
        directories.Push(root);
        while (directories.TryPop(out var directory))
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (!Ordinary(entry)) continue;
                if (entry is DirectoryInfo child) directories.Push(child);
                else if (entry is FileInfo file) yield return file;
            }
        }
    }

    private static async ValueTask<SceneAsset> ReadFile(string source, string id, FileInfo file, CancellationToken token)
    {
        long length = file.Length;
        var updated = file.LastWriteTimeUtc;
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        file.Refresh();
        if (!file.Exists || !Ordinary(file) || file.Length != length || file.LastWriteTimeUtc != updated)
            throw new IOException("The observed file changed.");
        return new(new(source, id, digest), file.Extension[1..].ToLowerInvariant(), updated,
            [new(id, length, updated, digest)]);
    }

    /// <inheritdoc/>
    public async ValueTask<SceneResult<SceneAssetPage>> FindAsync(SceneAssetQuery query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (query is null || string.IsNullOrWhiteSpace(query.SourceId) || query.Limit is < 1 or > 1024)
            return Refuse<SceneAssetPage>(SceneFailure.InvalidInput);
        if (!roots.TryGetValue(query.SourceId, out var root)) return Refuse<SceneAssetPage>(SceneFailure.NotFound);
        if (query.Format is { } format && !formats.Contains(format)) return Refuse<SceneAssetPage>(SceneFailure.Unsupported);
        var offset = 0;
        if (query.Cursor is not null && !int.TryParse(query.Cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset))
            return Refuse<SceneAssetPage>(SceneFailure.InvalidInput);
        try
        {
            var files = Enumerate(new(root), cancellationToken)
                .Where(f => f.Extension.Length > 1 && formats.Contains(f.Extension[1..])
                    && (query.Format is null || f.Extension[1..].Equals(query.Format, StringComparison.OrdinalIgnoreCase)))
                .Select(f => (File: f, Id: Path.GetRelativePath(root, f.FullName).Replace(Path.DirectorySeparatorChar, '/')))
                .OrderByDescending(x => x.File.LastWriteTimeUtc).ThenBy(x => x.Id, StringComparer.Ordinal)
                .Skip(offset).Take(query.Limit + 1).ToArray();
            var page = new List<SceneAsset>();
            foreach (var entry in files.Take(query.Limit))
                page.Add(await ReadFile(query.SourceId, entry.Id, entry.File, cancellationToken).ConfigureAwait(false));
            return new SceneResult<SceneAssetPage>.Succeeded(new(page.AsReadOnly(), files.Length <= query.Limit
                ? null : checked(offset + query.Limit).ToString(CultureInfo.InvariantCulture)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Refuse<SceneAssetPage>(SceneFailure.SourceUnavailable); }
    }

    /// <inheritdoc/>
    public async ValueTask<SceneResult<SceneAsset>> ObserveAsync(SceneAssetReference registeredAsset, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (registeredAsset is null || string.IsNullOrWhiteSpace(registeredAsset.SourceId)
            || string.IsNullOrWhiteSpace(registeredAsset.AssetId)) return Refuse<SceneAsset>(SceneFailure.InvalidInput);
        if (!roots.TryGetValue(registeredAsset.SourceId, out var root)) return Refuse<SceneAsset>(SceneFailure.NotFound);
        var parts = registeredAsset.AssetId.Split('/');
        if (parts.Any(x => x is "" or "." or ".." || x.Contains('\\') || x.Contains(':') || x.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return Refuse<SceneAsset>(SceneFailure.InvalidInput);
        if (!formats.Contains(Path.GetExtension(parts[^1]).TrimStart('.'))) return Refuse<SceneAsset>(SceneFailure.Unsupported);
        try
        {
            var directory = new DirectoryInfo(root);
            if (!Ordinary(directory)) return Refuse<SceneAsset>(SceneFailure.SourceUnavailable);
            foreach (var part in parts[..^1])
            {
                directory = new(Path.Combine(directory.FullName, part));
                if (!Ordinary(directory)) return Refuse<SceneAsset>(SceneFailure.InvalidAsset);
            }
            var file = new FileInfo(Path.Combine(directory.FullName, parts[^1]));
            if (!Ordinary(file)) return Refuse<SceneAsset>(SceneFailure.InvalidAsset);
            return new SceneResult<SceneAsset>.Succeeded(await ReadFile(registeredAsset.SourceId, registeredAsset.AssetId,
                file, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return Refuse<SceneAsset>(Directory.Exists(root) ? SceneFailure.NotFound : SceneFailure.SourceUnavailable); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Refuse<SceneAsset>(SceneFailure.SourceUnavailable); }
    }
}
