using AIKernel.Dtos.Retrieval;
using AIKernel.Enums.Retrieval;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIKernel.Abstractions.Providers;
using AIKernel.Dtos.Providers;
using AIKernel.Dtos.Providers.Reranking;

namespace AIKernel.Providers.DocumentSearch.Tests;

public sealed class PublicationScopeTests : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("scoped-rag-").FullName;
    private readonly RagPublicationScope scope=new("show","nano","v1");
    private readonly List<PublicationEntry> entries=[];
    private string ManifestPath=>Path.Combine(root,"catalog.json");
    private static CancellationToken CT=>TestContext.Current.CancellationToken;
    private const string Question="桜の合図";
    public PublicationScopeTests()
    {
        Add("notes.txt","冒頭\n桜の合図は青い鈴です。","nano",1,2);
        Add("secret.txt","桜の合図 桜の合図 桜の合図","nano",2,1);
        Add("draft.txt","桜の合図 桜の合図","nano",0,1,"draft");
        Add("ria.txt","桜の合図はリアの手帳。","ria",1,1);
        Add("other.txt","桜の合図は別番組。","nano",1,1,program:"other");
        Save();
    }
    private void Add(string path,string text,string character,int volume,int line,string state="published",string program="show")
    {
        var bytes=Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(Path.Combine(root,path),bytes);
        entries.Add(new(program,character,"v1",state,volume,path,line,Convert.ToHexStringLower(SHA256.HashData(bytes))));
    }
    private void Save(params PublicationWithdrawal[] withdrawn)
    {
        var editions=new[]{new PublishedEdition("show","nano","v1",1,true),new PublishedEdition("show","ria","v1",1,true)};
        File.WriteAllText(ManifestPath,JsonSerializer.Serialize(new PublicationManifest(editions,entries.ToArray(),withdrawn),
            new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower}));
    }
    [Fact]
    public async Task EveryStageSeesOnlyTheAuthorizedLineAndReturnsItsHash()
    {
        var spy=new Stages();
        var p=new ScopedDocumentSearchProvider(new(){RootDirectory=root},ManifestPath,spy,spy,spy);
        var result=await p.SearchAsync(new(Question,scope,1,RagSearchStages.Vector|RagSearchStages.Graph|RagSearchStages.Rerank),CT);
        string key=ScopedDocumentSearchProvider.IndexKey(entries[0]);
        Assert.Equal(new[]{key},spy.VectorKeys);Assert.Equal(new[]{key},spy.GraphKeys);
        Assert.Equal(new[]{key},spy.Seeds);Assert.Equal(new[]{"桜の合図は青い鈴です。"},spy.Reranked);
        var hit=Assert.Single(result.Materials);Assert.Equal("notes.txt#L2",hit.Source);
        Assert.Equal(entries[0].DocumentSha256,hit.Metadata!["document_sha256"]);Assert.Equal(1,result.EligibleCount);
        Assert.Equal(1,result.CandidateCount); Assert.Equal(2.5,Assert.Single(result.Distribution!.RawScores));
        var ria=await p.SearchAsync(new(Question,scope with{CharacterId="ria"},1,RagSearchStages.Vector),CT);
        Assert.Equal("ria.txt#L1",Assert.Single(ria.Materials).Source);
    }
    [Fact]
    public async Task RollbackWithdrawsOldIndexesAndOldEditionCanNoLongerSeeTheSource()
    {
        var spy=new Stages();
        var p=new ScopedDocumentSearchProvider(new(){RootDirectory=root},ManifestPath,spy,spy,spy);
        Assert.Single((await p.SearchAsync(new(Question,scope,1,RagSearchStages.Vector),CT)).Materials);
        Save(new PublicationWithdrawal("show",entries[0].Path,entries[0].DocumentSha256));
        int before=spy.CallCount;
        var r=await p.SearchAsync(new(Question,scope,1,RagSearchStages.Vector|RagSearchStages.Graph|RagSearchStages.Rerank),CT);
        Assert.Empty(r.Materials);Assert.Equal(0,r.EligibleCount);Assert.Equal(before,spy.CallCount);
    }
    [Theory]
    [InlineData("revision","RAG_SCOPE_UNAVAILABLE")]
    [InlineData("missing-volume","RAG_SCOPE_UNAVAILABLE")]
    [InlineData("invalid-withdrawal","RAG_SCOPE_UNAVAILABLE")]
    [InlineData("backend","RAG_STAGE_UNSUPPORTED")]
    [InlineData("escape","RAG_STAGE_INVALID")]
    [InlineData("during","RAG_SCOPE_CHANGED")]
    [InlineData("changed-file","RAG_SOURCE_CHANGED")]
    public async Task FailsClosed(string kind,string error)
    {
        var spy=new Stages();
        var p=new ScopedDocumentSearchProvider(new(){RootDirectory=root},ManifestPath,kind=="backend"?null:spy);
        if(kind=="missing-volume")File.WriteAllText(ManifestPath,File.ReadAllText(ManifestPath).Replace("\"disclosure_volume\":1,","",StringComparison.Ordinal));
        if(kind=="invalid-withdrawal")Save(new PublicationWithdrawal("show","notes.txt","oops"));
        if(kind=="escape") spy.Inject="old-hidden-key";
        if(kind=="during")spy.WhileRanking=()=>Save(new PublicationWithdrawal("show",entries[0].Path,entries[0].DocumentSha256));
        if(kind=="changed-file")File.AppendAllText(Path.Combine(root,entries[0].Path),"extra");
        var request=new ScopedRagRequest(Question,kind=="revision"?scope with{PublicationVersion="bad"}:scope,1,RagSearchStages.Vector);
        Assert.Equal(error,(await Assert.ThrowsAsync<ProviderOperationException>(()=>p.SearchAsync(request,CT))).Error.Code);
    }
    private sealed class Stages : IScopedVectorIndex,IScopedGraphIndex,IRerankProvider
    {
        public IReadOnlyList<string>? VectorKeys,GraphKeys,Seeds,Reranked;
        public string? Inject;
        public Action? WhileRanking;
        public int CallCount;
        public Task<IReadOnlyList<string>> SearchAsync(RagPublicationScope scope,IReadOnlyList<string> eligible,string query,int limit,CancellationToken token)
        {
            VectorKeys=eligible.ToArray();CallCount++;WhileRanking?.Invoke();
            return Task.FromResult<IReadOnlyList<string>>(Inject==null?eligible:[Inject]);
        }
        public Task<IReadOnlyList<string>> ExpandAsync(RagPublicationScope scope,IReadOnlyList<string> eligible,IReadOnlyList<string> seeds,int limit,CancellationToken token)
        {GraphKeys=eligible;Seeds=seeds;return Task.FromResult<IReadOnlyList<string>>([]);}
        public Task<RerankResult> RerankAsync(RerankRequest request,CancellationToken token)
        {
            Reranked=request.Candidates.Select(c=>c.Text).ToArray();
            return Task.FromResult(new RerankResult{ProviderId="test",ModelId="test-ranker",Scores=new ScoredResult{
                Semantics=new(){Kind=ScoreKind.Raw,HigherIsBetter=true},Items=[new(){Index=0,Score=new(2.5)}]}});
        }
    }
    public void Dispose()=>Directory.Delete(root,recursive:true);
}
