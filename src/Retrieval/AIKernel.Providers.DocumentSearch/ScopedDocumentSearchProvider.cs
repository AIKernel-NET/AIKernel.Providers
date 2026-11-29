using AIKernel.Dtos.Retrieval;
using AIKernel.Enums.Retrieval;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIKernel.Abstractions.Providers;
using AIKernel.Dtos.Providers.Reranking;

namespace AIKernel.Providers.DocumentSearch;

/// <summary>A storage adapter must restrict search to the supplied keys before scoring or applying limits.</summary>
public interface IScopedVectorIndex
{
    /// <summary>Returns ranked immutable chunk keys from an exact, prefiltered query.</summary>
    Task<IReadOnlyList<string>> SearchAsync(RagPublicationScope scope,IReadOnlyList<string> eligible,string query,int limit,CancellationToken token);
}

/// <summary>One-hop expansion, restricted on both endpoints and the relationship.</summary>
public interface IScopedGraphIndex
{
    /// <summary>Returns related eligible keys in deterministic order.</summary>
    Task<IReadOnlyList<string>> ExpandAsync(RagPublicationScope scope,IReadOnlyList<string> eligible,IReadOnlyList<string> seeds,int limit,CancellationToken token);
}

/// <summary>Searches a host-authorized publication snapshot using the configured retrieval stages.</summary>
public sealed class ScopedDocumentSearchProvider : IScopedRagSearchProvider
{
    private readonly PublicationCatalog catalog;
    private readonly DocumentSearchSettings limits;
    private readonly IScopedVectorIndex? vector;
    private readonly IScopedGraphIndex? graph;
    private readonly IRerankProvider? reranker;
    /// <summary>Construct using a trusted catalog path and private document root. Missing requested backends fail closed.</summary>
    public ScopedDocumentSearchProvider(DocumentSearchSettings settings,string manifestPath,IScopedVectorIndex? vector=null,
        IScopedGraphIndex? graph=null,IRerankProvider? reranker=null)
    {
        _=new LocalDocumentSearchProvider(settings);
        catalog=new(Path.GetFullPath(manifestPath),Path.GetFullPath(settings.RootDirectory),settings);
        limits=settings; this.vector=vector;this.graph=graph;this.reranker=reranker;
    }
    /// <summary>Payload key for the external indexes. Changes with any identity, version, line or source digest.</summary>
    public static string IndexKey(PublicationEntry e)
    {
        var identity=JsonSerializer.SerializeToUtf8Bytes(new[]{e.ProgramId,e.CharacterId,e.PublicationVersion,e.Path,
            e.Line.ToString(System.Globalization.CultureInfo.InvariantCulture),e.DocumentSha256});
        return Convert.ToHexStringLower(SHA256.HashData(identity));
    }
    /// <inheritdoc/>
    public async Task<ScopedRagResult> SearchAsync(ScopedRagRequest request,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var token=cancellationToken;
        token.ThrowIfCancellationRequested();
        var scope=request.Scope;
        if(scope is null || new[]{scope.ProgramId,scope.CharacterId,scope.PublicationVersion}.Any(string.IsNullOrWhiteSpace))
            throw PublicationCatalog.Error("RAG_SCOPE_REQUIRED","Program, character and published version are required.");
        if(string.IsNullOrWhiteSpace(request.Query) || request.Query.Length>limits.MaxQueryCharacters || request.TopK<1 || request.TopK>limits.MaxTopK)
            throw new ArgumentException("Invalid query or result limit.");
        var flags=request.Stages;
        if((flags & ~(RagSearchStages.Vector|RagSearchStages.Graph|RagSearchStages.Rerank))!=0 ||
            flags.HasFlag(RagSearchStages.Vector)&&vector==null || flags.HasFlag(RagSearchStages.Graph)&&graph==null ||
            flags.HasFlag(RagSearchStages.Rerank)&&reranker==null)
            throw PublicationCatalog.Error("RAG_STAGE_UNSUPPORTED","A requested scoped backend is unavailable.");
        try
        {
            var (stamp,chunks)=await catalog.LoadAsync(scope,token);
            var byKey=chunks.ToDictionary(c=>c.Key,StringComparer.Ordinal);
            var allowed=byKey.Keys.ToArray();
            var matcher=new KeywordMatcher(request.Query,limits.MaxExcerptCharacters);
            var ranks=new Dictionary<string,double>(StringComparer.Ordinal);
            var excerpts=new Dictionary<string,KeywordMatcher.Excerpt>(StringComparer.Ordinal);
            foreach(var chunk in chunks)
                if(matcher.Match(chunk.Text,token) is {} match) excerpts.Add(chunk.Key,match);
            if (excerpts.Count == 0 && JapaneseQuery.BigramMatcher(request.Query, limits.MaxExcerptCharacters) is {} grams)
                foreach (var chunk in chunks)
                    if (grams.Match(chunk.Text, token) is { Score: >= 0.35 } partial)
                        excerpts.Add(chunk.Key, partial);
            // Reciprocal rank fusion avoids interpreting lexical, cosine and graph values on one scale.
            Add(excerpts.OrderByDescending(x=>x.Value.Score).ThenBy(x=>x.Key,StringComparer.Ordinal).Select(x=>x.Key).Take(limits.MaxTopK));
            if(allowed.Length>0 && flags.HasFlag(RagSearchStages.Vector))
            {
                await catalog.CheckCurrentAsync(stamp,token);
                Add(await vector!.SearchAsync(scope,allowed,request.Query,limits.MaxTopK,token));
            }
            if(ranks.Count>0 && flags.HasFlag(RagSearchStages.Graph))
            {
                await catalog.CheckCurrentAsync(stamp,token);
                Add(await graph!.ExpandAsync(scope,allowed,Ranked().Take(limits.MaxTopK).ToArray(),limits.MaxTopK,token));
            }
            var keys=Ranked().Take(limits.MaxTopK).ToArray();
            var candidates=keys.Length;
            RagScoreDistribution? distribution=null;
            if(keys.Length>0 && flags.HasFlag(RagSearchStages.Rerank))
            {
                await catalog.CheckCurrentAsync(stamp,token);
                var result=await reranker!.RerankAsync(new RerankRequest { Query=request.Query,
                    Candidates=keys.Select(key=>new RerankCandidate(byKey[key].Text)).ToArray() },token);
                var items=result.Scores.Items;
                if(items.Count!=keys.Length || items.Select(x=>x.Index).Distinct().Count()!=keys.Length ||
                    items.Any(x=>x.Index<0 || x.Index>=keys.Length || !double.IsFinite(x.Score.Value)))
                    throw PublicationCatalog.Error("RAG_STAGE_INVALID","Invalid reranker result.");
                distribution=new(result.ModelId,items.Select(x=>(double)x.Score.Value).ToArray());
                foreach(var item in items)ranks[keys[item.Index]]=item.Score.Value;
                keys=items.Select(x=>keys[x.Index]).ToArray();
            }
            var now=DateTime.UtcNow;
            var materials=keys.Take(request.TopK).Select(key=>{
                var c=byKey[key];
                var start=excerpts.TryGetValue(key,out var ex)?ex.Start:0;
                var length=ex.Length>0?ex.Length:Math.Min(c.Text.Length,limits.MaxExcerptCharacters);
                if (start+length<c.Text.Length && char.IsHighSurrogate(c.Text[start+length-1]))length--;
                return new SearchHit(c.Path,c.Line,start,c.Text.Substring(start,length),ranks[key],c.DocumentSha256).ToMaterial(now);
            }).ToArray();
            foreach(var m in materials)m.Metadata!["retrieval_kind"]="scoped";
            await catalog.CheckCurrentAsync(stamp,token);
            return new(materials,allowed.Length,candidates,distribution);

            IEnumerable<string> Ranked()=>ranks.OrderByDescending(x=>x.Value).ThenBy(x=>x.Key,StringComparer.Ordinal).Select(x=>x.Key);
            void Add(IEnumerable<string> returned)
            {
                var seen=new HashSet<string>(StringComparer.Ordinal);
                foreach(var key in returned)
                {
                    if(!byKey.ContainsKey(key) || !seen.Add(key) || seen.Count>limits.MaxTopK)
                        throw PublicationCatalog.Error("RAG_STAGE_INVALID","Backend violated the authorized candidate set.");
                    ranks[key]=ranks.GetValueOrDefault(key)+1d/(60+seen.Count);
                }
            }
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested)
        {throw PublicationCatalog.Error("RAG_STORE_UNAVAILABLE","A scoped stage timed out.");}
        catch(Exception e) when(e is KeyNotFoundException or IndexOutOfRangeException)
        {throw PublicationCatalog.Error("RAG_STAGE_INVALID","A scoped backend returned invalid data.");}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException)
        {throw PublicationCatalog.Error("RAG_SCOPE_UNAVAILABLE","Cannot verify the current catalog or its sources.");}
    }
}
