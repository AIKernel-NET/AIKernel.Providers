using AIKernel.Dtos.Retrieval;
using AIKernel.Enums.Retrieval;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIKernel.Abstractions.Providers;
using AIKernel.Dtos.Providers.Embedding;
using AIKernel.Providers.DocumentSearch;
using AIKernel.Providers.Embedding;
using TheoriaCast.Broadcast;

if (args.Length < 2) throw new ArgumentException("Expected E5 model directory, output JSON and optional FP16 TEI endpoint.");
string[] questions = ["公開収録の集合場所はどこですか？", "天文台の観測開始は何時ですか？", "青い鈴の保管場所を教えてください。"];
string[] passages = ["公開収録の集合場所は南口の広場です。", "天文台の観測開始は午後七時です。", "青い鈴の保管場所は二階の棚です。", "公開収録の集合場所と天文台の観測開始と青い鈴の保管場所を更新しました。"];
var root = Directory.CreateTempSubdirectory("rag-comparison-");
try
{
    var corpus = Directory.CreateDirectory(Path.Combine(root.FullName, "corpus"));
    var imports = Directory.CreateDirectory(Path.Combine(root.FullName,"rag","imports"));
    var entries = new List<PublicationEntry>();
    var documents = new List<object>();
    var scope = new RagPublicationScope("example", "nano", "v1");
    for (int i = 0; i < passages.Length; i++)
    {
        var id = "doc" + i;
        var path = id + ".txt";
        var bytes = Encoding.UTF8.GetBytes("案内\n" + passages[i] + "\n");
        File.WriteAllBytes(Path.Combine(corpus.FullName, path), bytes);
        string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var volume = i == 3 ? 2 : 1;
        entries.Add(new(scope.ProgramId,scope.CharacterId,scope.PublicationVersion,"published",volume,path,2,sha));
        documents.Add(new {source_id=id,document_title=id,source_relative=path,source_sha256=sha,disclosure_volume=volume,
            segments=new[]{new {locator="line:2",text=passages[i],disclosure_volume=volume,tags=Array.Empty<string>()}}});
    }
    string manifest=Path.Combine(imports.FullName,"fixture.json");
    File.WriteAllText(manifest, JsonSerializer.Serialize(new{version=1,stage="development",documents}));
    var reference = new MangaRagStore(new BroadcastOptions {DataDirectory=root.FullName});
    reference.Import(manifest);
    reference.Configure(true, "development", 1);
    string catalog=Path.Combine(root.FullName,"catalog.json");
    File.WriteAllText(catalog,JsonSerializer.Serialize(new PublicationManifest([new("example","nano","v1",1,true)],entries.ToArray(),[]),
        new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower}));
    var lexical = new ScopedDocumentSearchProvider(new(){RootDirectory=corpus.FullName},catalog);
    await using var cpu = new LocalEmbeddingProvider(new LocalEmbeddingSettings{ModelDirectory=args[0],CpuThreads=2});
    await cpu.InitializeAsync();
    async Task<float[][]> Cpu(string[] texts, bool query)
    {
        var result = await cpu.GenerateEmbeddingsAsync(new(){Inputs=texts.Select(x=>new EmbeddingInput.Text(x)).ToArray(),
            Purpose=query ? EmbeddingPurpose.Query : EmbeddingPurpose.Document,Normalize=true});
        return result.Items.Select(x=>x.Dense!).ToArray();
    }
    using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) {Timeout=TimeSpan.FromSeconds(40)};
    Uri? referenceEndpoint = null;
    JsonElement? gpuIdentity = null;
    if (args.Length > 2)
    {
        referenceEndpoint = new Uri(args[2]);
        if (!referenceEndpoint.IsLoopback || referenceEndpoint.Scheme != "http") throw new ArgumentException("Use a dedicated loopback reference service");
        var info = await http.GetFromJsonAsync<JsonElement>(new Uri(referenceEndpoint,"info"));
        if (info.GetProperty("model_id").GetString() != "intfloat/multilingual-e5-small" ||
            info.GetProperty("model_sha").GetString() != "614241f622f53c4eeff9890bdc4f31cfecc418b3" ||
            info.GetProperty("artifact_sha256").GetString() != "4654c156f3e4171abc9c716cdb771bf9116455d15ac1aab364aeeede0e3205b0" ||
            info.GetProperty("provider").GetString() != "CUDAExecutionProvider" || info.GetProperty("dimensions").GetInt32() != 384)
            throw new InvalidDataException("Unexpected embedding reference");
        gpuIdentity = info;
    }
    async Task<float[][]> Gpu(string[] texts,bool query)
    {
        var result = new List<float[]>();
        foreach (string text in texts)
        {
            // The reference accepts one prefixed item per request and requires a bounded Content-Length.
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new {inputs=new[] {(query ? "query: " : "passage: ") + text},normalize=true,truncate=false});
            using var body = new ByteArrayContent(bytes);
            body.Headers.ContentType = new("application/json");
            using var response = await http.PostAsync(new Uri(referenceEndpoint!,"embed"),body);
            response.EnsureSuccessStatusCode();
            result.Add((await response.Content.ReadFromJsonAsync<float[][]>())!.Single());
        }
        return result.ToArray();
    }
    async Task<object> Embedding(Func<string[],bool,Task<float[][]>> embed)
    {
        var vectors=await embed(passages[..3],false);
        if(vectors.Length!=3 || vectors.Any(x=>x.Length!=384)) throw new InvalidDataException("Invalid passage embeddings");
        var records=new List<object>();
        foreach(var question in questions)
        {
            var (rank,times)=await Measure(async ()=>
            {
                var q=(await embed([question],true)).Single();
                if (q.Length != 384 || q.Any(x=>!float.IsFinite(x))) throw new InvalidDataException("Invalid query embedding");
                return vectors.Select((v,i)=>(Index:i,Score:v.Zip(q,(a,b)=>(double)a*b).Sum())).OrderByDescending(x=>x.Score).Select(x=>x.Index).ToArray();
            });
            records.Add(new{question,rank,times});
        }
        return records;
    }
    var lexicalRecords=new List<object>();
    for(int i=0;i<questions.Length;i++)
    {
        var (current,currentMs)=await Measure(()=>Task.FromResult(reference.Search(questions[i],1)["matches"]!.AsArray().Single()!));
        var (candidate,candidateMs)=await Measure(()=>lexical.SearchAsync(new(questions[i],scope,1)));
        var m=candidate.Materials.Single();
        bool match=m.RawData==current["text"]!.ToString() && m.RawData==passages[i] && m.Source==current["source_id"]+".txt#L2"
            && current["locator"]!.ToString()=="line:2" && (string)m.Metadata!["document_sha256"]==current["sha256"]!.ToString()
            && (string)m.Metadata["excerpt_sha256"]==Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(passages[i]))) && candidate.EligibleCount==3;
        if(!match) throw new InvalidDataException("Evidence mismatch for "+questions[i]);
        lexicalRecords.Add(new{question=questions[i],m.Source,digest=m.Metadata!["document_sha256"],excerptDigest=m.Metadata["excerpt_sha256"],currentMs,candidateMs});
    }
    var rerankModel = Environment.GetEnvironmentVariable("AIKERNEL_SCOPED_RERANK_MODEL");
    var rerank = rerankModel == null ? null : await ScoreAcceptance.MeasureAsync(corpus.FullName,catalog,scope,questions,rerankModel);
    var cpuFp32 = await Embedding(Cpu);
    var gpuFp16 = args.Length > 2 ? await Embedding(Gpu) : null;
    File.WriteAllText(args[1],JsonSerializer.Serialize(new{fixture="independently authored Japanese public examples",warmups=1,samples=5,
        lexicalRecords,cpuFp32,gpuFp16,gpuIdentity,rerank},new JsonSerializerOptions{WriteIndented=true}));
}
finally {root.Delete(true);}

static async Task<(T,double[])> Measure<T>(Func<Task<T>> evaluate)
{
    T result=await evaluate();
    var times=new double[5];
    for (int i=0; i<times.Length;i++)
    {
        var start=Stopwatch.GetTimestamp();
        result=await evaluate();
        times[i]=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
    return (result,times);
}
