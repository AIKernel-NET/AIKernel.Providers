using AIKernel.Dtos.Retrieval;
using AIKernel.Enums.Retrieval;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIKernel.Providers.DocumentSearch;
using AIKernel.Abstractions.Providers;

string kind=args[0];var endpoint=new Uri(args[1]);
using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(20)};
var scope=new RagPublicationScope("test-program","nano","v1");
var root=Directory.CreateTempSubdirectory("rag-store-");
try
{
    var docs=new List<PublicationEntry>();
    var lines=new[]{"桜の合図は青い鈴です。","続きは曲棚の日誌です。","桜の合図の未公開版","桜の合図のリア専用版"};
    for(int i=0;i<lines.Length;i++)
    {
        var bytes=Encoding.UTF8.GetBytes(lines[i]);var path=i+".txt";File.WriteAllBytes(Path.Combine(root.FullName,path),bytes);
        docs.Add(new(scope.ProgramId,i==3?"ria":"nano",scope.PublicationVersion,"published",i==2?2:1,path,1,Convert.ToHexStringLower(SHA256.HashData(bytes))));
    }
    var manifest=Path.Combine(root.FullName,"catalog.json");
    void Save(PublicationWithdrawal[] withdrawn)=>File.WriteAllText(manifest,JsonSerializer.Serialize(new PublicationManifest(
        [new(scope.ProgramId,"nano","v1",1,true),new(scope.ProgramId,"ria","v1",1,true)],docs.ToArray(),withdrawn),
        new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower}));
    Save([]);
    var keys=docs.Select(ScopedDocumentSearchProvider.IndexKey).ToArray();
    async Task<JsonDocument> Send(HttpMethod method,string url,object obj)
    {
        using var msg=new HttpRequestMessage(method,url){Content=JsonContent.Create(obj)};
        using var res=await http.SendAsync(msg);var text=await res.Content.ReadAsStringAsync();
        if(!res.IsSuccessStatusCode)throw new Exception(res.StatusCode+" "+text);
        return JsonDocument.Parse(text);
    }
    IScopedGraphIndex? graph=null;IScopedVectorIndex? vector=null;
    if(kind=="qdrant")
    {
        var url=new Uri(endpoint,"collections/acceptance").AbsoluteUri;
        using var collection=await Send(HttpMethod.Put,url,new{vectors=new{size=2,distance="Cosine"}});
        var points=docs.Select((doc,i)=>new{id=i+1,vector=i<2?new[]{0.8,0.2}:new[]{1.0,0.0},
            payload=new{chunk_key=keys[i],program_id=doc.ProgramId,character_id=doc.CharacterId,publication_version="v1",state="published"}}).ToArray();
        using var write=await Send(HttpMethod.Put,url+"/points?wait=true",new{points});
        vector=new QdrantScopedIndex(http,new Uri(url+"/points/query"),(_,_)=>Task.FromResult(new[]{1f,0f}));
    }
    else
    {
        string url=kind=="neo4j"?new Uri(endpoint,"db/neo4j/tx/commit").AbsoluteUri:endpoint.AbsoluteUri;
        if(kind=="neo4j")
        {
            async Task Cypher(string statement,object parameters)
            {
                using var result=await Send(HttpMethod.Post,url,new{statements=new[]{new{statement,parameters}}});
                if(result.RootElement.GetProperty("errors").GetArrayLength()!=0)throw new Exception(result.RootElement.ToString());
            }
            for(int i=0;i<docs.Count;i++)await Cypher("CREATE (:RagChunk {chunk_key:$key,program_id:'test-program',character_id:$who,publication_version:'v1',state:'published'})",new{key=keys[i],who=docs[i].CharacterId});
            for(int i=1;i<docs.Count;i++)await Cypher("MATCH (a:RagChunk {chunk_key:$a}),(b:RagChunk {chunk_key:$b}) CREATE (a)-[:RAG_LINK {program_id:'test-program',character_id:'nano',publication_version:'v1',state:'published'}]->(b)",new{a=keys[0],b=keys[i]});
            graph=new Neo4jScopedGraph(http,new Uri(url));
        }
        else
        {
            async Task Gremlin(string gremlin,object bindings)
            {
                using var result=await Send(HttpMethod.Post,url,new{gremlin,bindings});
                if(result.RootElement.GetProperty("status").GetProperty("code").GetInt32() is not (200 or 204))throw new Exception(result.RootElement.ToString());
            }
            for(int i=0;i<docs.Count;i++)await Gremlin("g.addV('RagChunk').property('chunk_key',k).property('program_id','test-program').property('character_id',who).property('publication_version','v1').property('state','published').iterate()",new{k=keys[i],who=docs[i].CharacterId});
            for(int i=1;i<docs.Count;i++)await Gremlin("g.V().has('chunk_key',a).as('a').V().has('chunk_key',b).addE('RAG_LINK').from('a').property('program_id','test-program').property('character_id','nano').property('publication_version','v1').property('state','published').iterate()",new{a=keys[0],b=keys[i]});
            graph=new JanusScopedGraph(http,new Uri(url));
        }
    }
    var provider=new ScopedDocumentSearchProvider(new(){RootDirectory=root.FullName},manifest,vector,graph);
    var req=new ScopedRagRequest("桜の合図",scope,2,vector!=null?RagSearchStages.Vector:RagSearchStages.Graph);
    var first=await provider.SearchAsync(req);if(first.EligibleCount!=2 ||
        !first.Materials.Select(x=>x.Source).Order().SequenceEqual(new[]{"0.txt#L1","1.txt#L1"}))throw new Exception("Invalid initial scope.");
    Save([new(scope.ProgramId,docs[1].Path,docs[1].DocumentSha256)]);
    var second=await provider.SearchAsync(req);if(second.EligibleCount!=1 || second.Materials.Single().Source!="0.txt#L1")throw new Exception("Stale source included.");
    Console.WriteLine(JsonSerializer.Serialize(new{kind,initial=first.Materials.Select(x=>x.Source),afterRevocation=second.Materials.Select(x=>x.Source)}));
}
finally {root.Delete(true);}
