using AIKernel.Dtos.Retrieval;
using AIKernel.Enums.Retrieval;
using System.Net.Http.Json;
using System.Text.Json;
using AIKernel.Abstractions.Providers;

namespace AIKernel.Providers.DocumentSearch;

/// <summary>Qdrant Query API with exact search over authorized immutable chunk keys.</summary>
public sealed class QdrantScopedIndex(HttpClient client,Uri queryEndpoint,
    Func<string,CancellationToken,Task<float[]>> embedQuery) : IScopedVectorIndex
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> SearchAsync(RagPublicationScope scope,IReadOnlyList<string> eligible,
        string query,int limit,CancellationToken token)
    {
        if(eligible.Count==0)return [];
        var vector=await embedQuery(query,token);
        if(vector.Length==0 || vector.Any(x=>!float.IsFinite(x)))throw PublicationCatalog.Error("RAG_VECTOR_INVALID","Invalid query embedding.");
        static object Eq(string key,string value)=>new{key,match=new{value}};
        object[] must=[Eq("program_id",scope.ProgramId),Eq("character_id",scope.CharacterId),
            Eq("publication_version",scope.PublicationVersion),Eq("state","published"),
            new{key="chunk_key",match=new{any=eligible}}];
        using var result=await ScopedStorage.PostAsync(client,queryEndpoint,new{query=vector,filter=new{must},limit,
            @params=new{exact=true},with_payload=new[]{"chunk_key"},with_vector=false},token);
        return result.RootElement.GetProperty("result").GetProperty("points").EnumerateArray()
            .Select(item=>item.GetProperty("payload").GetProperty("chunk_key").GetString()!).ToArray();
    }
}

/// <summary>One-hop Neo4j transactional HTTP lookup. Scope is enforced on both vertices and the edge.</summary>
public sealed class Neo4jScopedGraph(HttpClient client,Uri transactionCommitEndpoint) : IScopedGraphIndex
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ExpandAsync(RagPublicationScope scope,IReadOnlyList<string> eligible,
        IReadOnlyList<string> seeds,int limit,CancellationToken token)
    {
        const string statement="""
            MATCH (a:RagChunk)-[r:RAG_LINK]->(b:RagChunk)
            WHERE a.chunk_key IN $seeds AND a.chunk_key IN $eligible AND b.chunk_key IN $eligible
              AND all(x IN [a,r,b] WHERE x.program_id=$program AND x.character_id=$character
                 AND x.publication_version=$version AND x.state='published')
            RETURN DISTINCT b.chunk_key AS chunk_key ORDER BY chunk_key LIMIT $limit
            """;
        var parameters=new{program=scope.ProgramId,character=scope.CharacterId,version=scope.PublicationVersion,eligible,seeds,limit};
        using var doc=await ScopedStorage.PostAsync(client,transactionCommitEndpoint,new{statements=new[]{new{statement,parameters}}},token);
        if(doc.RootElement.GetProperty("errors").GetArrayLength()!=0) throw PublicationCatalog.Error("RAG_GRAPH_ERROR","Neo4j rejected the scoped search.");
        return doc.RootElement.GetProperty("results")[0].GetProperty("data").EnumerateArray().Select(row=>row.GetProperty("row")[0].GetString()!).ToArray();
    }
}

/// <summary>One-hop JanusGraph lookup via a host-configured Gremlin Server HTTP endpoint.</summary>
public sealed class JanusScopedGraph(HttpClient client,Uri gremlinEndpoint) : IScopedGraphIndex
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ExpandAsync(RagPublicationScope scope,IReadOnlyList<string> eligible,
        IReadOnlyList<string> seeds,int limit,CancellationToken token)
    {
        const string gremlin="""
            g.V().hasLabel('RagChunk').has('program_id',prg).has('character_id',who).has('publication_version',ver)
            .has('state','published').has('chunk_key',within(seedKeys)).has('chunk_key',within(allowKeys))
            .outE('RAG_LINK').has('program_id',prg).has('character_id',who).has('publication_version',ver).has('state','published')
            .inV().hasLabel('RagChunk').has('program_id',prg).has('character_id',who).has('publication_version',ver)
            .has('state','published').has('chunk_key',within(allowKeys)).values('chunk_key').dedup().order().limit(maxHits)
            """;
        var bindings=new{prg=scope.ProgramId,who=scope.CharacterId,ver=scope.PublicationVersion,seedKeys=seeds,allowKeys=eligible,maxHits=limit};
        using var doc=await ScopedStorage.PostAsync(client,gremlinEndpoint,new{gremlin,bindings},token);
        if(doc.RootElement.GetProperty("status").GetProperty("code").GetInt32()!=200)
            throw PublicationCatalog.Error("RAG_GRAPH_ERROR","JanusGraph rejected the scoped search.");
        var data=doc.RootElement.GetProperty("result").GetProperty("data");
        if(data.ValueKind==JsonValueKind.Object && data.GetProperty("@type").GetString()=="g:List") data=data.GetProperty("@value");
        return data.EnumerateArray().Select(x=>x.GetString()!).ToArray();
    }
}

internal static class ScopedStorage
{
    internal static async Task<JsonDocument> PostAsync(HttpClient client,Uri endpoint,object body,CancellationToken token)
    {
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,endpoint){Content=JsonContent.Create(body)};
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(2*1024*1024,token);
            using var stream=await response.Content.ReadAsStreamAsync(token);
            return await JsonDocument.ParseAsync(stream,cancellationToken:token);
        }
        catch(HttpRequestException){throw PublicationCatalog.Error("RAG_STORE_UNAVAILABLE","Scoped index query failed.");}
    }
}
