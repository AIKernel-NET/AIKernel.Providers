using AIKernel.Dtos.Retrieval;
using AIKernel.Enums.Retrieval;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIKernel.Abstractions.Providers;

namespace AIKernel.Providers.DocumentSearch;

/// <summary>Publication entry supplied by the application. State is published, draft or revoked.</summary>
public sealed record PublicationEntry(string ProgramId, string CharacterId, string PublicationVersion, string State,
    int DisclosureVolume, string Path, int Line, string DocumentSha256);

/// <summary>The publication owner can lower the volume or withdraw an entire edition.</summary>
public sealed record PublishedEdition(string ProgramId, string CharacterId, string PublicationVersion, int PublishedVolumes, bool Active);

/// <summary>Revokes a particular source revision across all published editions and characters of a program.</summary>
public sealed record PublicationWithdrawal(string ProgramId, string Path, string DocumentSha256);

/// <summary>An atomically replaced snapshot of application publication decisions.</summary>
public sealed record PublicationManifest(PublishedEdition[] Editions, PublicationEntry[] Entries, PublicationWithdrawal[] Withdrawn);

internal sealed record VisibleChunk(string Key, string Path, int Line, string DocumentSha256, string Text);

internal sealed class PublicationCatalog(string path, string root, DocumentSearchSettings limits)
{
    internal static ProviderOperationException Error(string code, string message) => new(new AIKernel.Dtos.Execution.ExecutionError(code, message));
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private async Task<byte[]> ReadAsync(CancellationToken token)
    {
        await using var stream = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(stream.Length is < 1 or > 4194304) throw Error("RAG_SCOPE_UNAVAILABLE","Invalid publication manifest.");
        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes,token);
        if(stream.ReadByte()!=-1) throw Error("RAG_SCOPE_CHANGED","Manifest changed during read.");
        return bytes;
    }
    internal async Task<(byte[] Stamp, List<VisibleChunk> Chunks)> LoadAsync(RagPublicationScope scope,CancellationToken token)
    {
        var bytes=await ReadAsync(token);
        var manifest=JsonSerializer.Deserialize(bytes,RagJson.Default.PublicationManifest)
            ?? throw Error("RAG_SCOPE_UNAVAILABLE","Empty publication manifest.");
        if (manifest.Editions == null || manifest.Entries == null || manifest.Withdrawn == null || manifest.Withdrawn.Any(w => w is null) || manifest.Editions.Any(e=>e is null)
            || manifest.Entries.Any(e=>e is null)) throw Error("RAG_SCOPE_UNAVAILABLE","Incomplete publication manifest.");
        var editions=manifest.Editions.Where(e=>e.ProgramId==scope.ProgramId && e.CharacterId==scope.CharacterId
            && e.PublicationVersion==scope.PublicationVersion).ToArray();
        if(editions.Length!=1 || !editions[0].Active || editions[0].PublishedVolumes is <0 or >=999)
            throw Error("RAG_SCOPE_UNAVAILABLE","Unknown or withdrawn publication scope.");
        var entries=manifest.Entries.Where(e=>e.ProgramId==scope.ProgramId && e.CharacterId==scope.CharacterId
            && e.PublicationVersion==scope.PublicationVersion).ToArray();
        if(entries.Any(e=>e.State is not ("published" or "revoked" or "draft") || e.DisclosureVolume is <0 or >999) ||
            entries.GroupBy(e=>(e.Path,e.Line)).Any(g=>g.Count()!=1))
            throw Error("RAG_SCOPE_UNAVAILABLE","Conflicting publication decisions.");
        if (manifest.Withdrawn.Any(w => string.IsNullOrWhiteSpace(w.ProgramId) || string.IsNullOrWhiteSpace(w.Path)
            || w.DocumentSha256.Length != 64 || w.DocumentSha256.Any(ch => !char.IsAsciiHexDigitLower(ch))))
            throw Error("RAG_SCOPE_UNAVAILABLE", "Invalid source withdrawal.");
        var withdrawn=manifest.Withdrawn.ToHashSet();
        var eligible=entries.Where(e=>e.State=="published" && e.DisclosureVolume<=editions[0].PublishedVolumes &&
            !withdrawn.Contains(new(scope.ProgramId,e.Path,e.DocumentSha256))).ToArray();
        if(eligible.Length>limits.MaxTraversalEntries) throw Error("RAG_SCOPE_LIMIT","Scope exceeds chunk limit.");
        var files=eligible.GroupBy(e=>e.Path,StringComparer.Ordinal).ToArray();
        if(files.Length>limits.MaxDocuments) throw Error("RAG_SCOPE_LIMIT","Scope exceeds document limit.");
        long remaining=limits.MaxCorpusBytes;
        var chunks=new List<VisibleChunk>();
        foreach(var group in files)
        {
            var relative=group.Key;
            if(string.IsNullOrWhiteSpace(relative) || relative.Contains('\\') || relative.Contains(':') ||
                relative.Split('/').Any(p=>p is "" or "." or ".." || p.StartsWith('.')) ||
                Path.IsPathRooted(relative) || Path.GetExtension(relative).ToLowerInvariant() is not (".md" or ".markdown" or ".txt"))
                throw Error("RAG_SOURCE_INVALID","Invalid source locator.");
            string full=Path.Combine(root,relative);
            bool insideCorpus=true;
            for (FileSystemInfo? component=new FileInfo(full); component is not null;
                component=component is FileInfo f?f.Directory:((DirectoryInfo)component).Parent)
            {
                if (string.Equals(component.FullName,Path.TrimEndingDirectorySeparator(root),
                    OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)) insideCorpus=false;
                if ((component.Attributes & FileAttributes.ReparsePoint)!=0 ||
                    insideCorpus && (component.Attributes & (FileAttributes.Hidden|FileAttributes.System))!=0)
                    throw Error("RAG_SOURCE_INVALID","Unsupported source path.");
            }
            await using var file=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(file.Length>limits.MaxDocumentBytes || file.Length>remaining || file.Length>int.MaxValue)
                throw Error("RAG_SCOPE_LIMIT","Scope exceeds byte limits.");
            byte[] contents=new byte[(int)file.Length];
            await file.ReadExactlyAsync(contents,token);
            remaining-=contents.Length;
            var hash=Convert.ToHexStringLower(SHA256.HashData(contents));
            if(group.Any(e=>e.DocumentSha256!=hash)) throw Error("RAG_SOURCE_CHANGED","Document differs from the authorized revision.");
            var byLine=group.ToDictionary(e=>e.Line);
            using var reader=new StringReader(Utf8.GetString(contents).TrimStart('\uFEFF'));
            int row=0;
            while(reader.ReadLine() is {} line)
            {
                token.ThrowIfCancellationRequested();
                if(!byLine.Remove(++row,out var entry))continue;
                if(line.Length==0 || line.Contains('\0')) throw Error("RAG_SOURCE_INVALID","Invalid source line.");
                chunks.Add(new(ScopedDocumentSearchProvider.IndexKey(entry),relative,row,hash,line));
            }
            if(byLine.Count!=0) throw Error("RAG_SOURCE_INVALID","Missing source line.");
        }
        return (SHA256.HashData(bytes),chunks);
    }
    internal async Task CheckCurrentAsync(byte[] stamp,CancellationToken token)
    {
        if(!SHA256.HashData(await ReadAsync(token)).AsSpan().SequenceEqual(stamp))
            throw Error("RAG_SCOPE_CHANGED","Publication decisions changed. Retry with a new snapshot.");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.SnakeCaseLower, RespectRequiredConstructorParameters=true, RespectNullableAnnotations=true, AllowDuplicateProperties=false)]
[JsonSerializable(typeof(PublicationManifest))]
internal sealed partial class RagJson : JsonSerializerContext;
