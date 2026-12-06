using System.Security.Cryptography;
using System.Text;
using AIKernel.Dtos.Capabilities;

namespace AIKernel.Providers.Svs.Tests;

public sealed class SvsCapabilityTests : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("ak-svs-").FullName;
    private static string Score=>File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"svs-phrase.musicxml"));
    private static CancellationToken CT=>TestContext.Current.CancellationToken;

    private sealed class TestEngine : ISvsEngine
    {
        public bool IsAvailable=>true;
        internal bool Block, Wrong;
        internal TaskCompletionSource Started {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal SvsRenderRequest? Last;
        public async Task<SvsRenderResult> RenderAsync(SvsRenderRequest job,CancellationToken token)
        {
            Last=job;
            using(var file=File.Create(job.OutputPath))
            using(var writer=new BinaryWriter(file))
            {
                var size=checked((int)Math.Round(job.Notes[^1].End*44100)*3);
                writer.Write("RIFF"u8); writer.Write(36+size+(size%2)); writer.Write("WAVEfmt "u8);
                writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(44100);
                writer.Write(132300); writer.Write((short)3); writer.Write((short)24);
                writer.Write("data"u8); writer.Write(size); file.SetLength(44+size+(size%2));
            }
            Started.TrySetResult();
            if(Block) await Task.Delay(Timeout.Infinite,token);
            return new("test",job.Singer.Id,Wrong?"other":job.Singer.Revision,job.Seed);
        }
    }
    private SvsProvider Create(TestEngine engine,bool approved=true,int timeoutMs=5000)
    {
        var license=Path.Combine(root,"test-license.txt");
        File.WriteAllText(license, """{"state":"reviewed","singer_id":"test","revision":"A","manifest_sha256":"test","development":true,"commercial":false,"evidence":{"weights":"synthetic fixture","dictionary":"synthetic fixture","vocoder":"synthetic fixture"}}""");
        var singer=new SvsSinger("test","A",root,"test",approved,false,license);
        return new(new(root,[singer],TimeSpan.FromMilliseconds(timeoutMs),TimeSpan.FromMinutes(2)),engine);
    }
    private static CapabilityInvocationRequest Input(string? field=null,string? value=null,string? xml=null)
    {
        var a=new Dictionary<string,string>{["singer_id"]="test",["part_id"]="P1",["lyrics_kana"]="さくらさく",
            ["seed"]="103",["purpose"]="development",["score_musicxml"]=xml??Score};
        if(field!=null){if(value==null)a.Remove(field);else a[field]=value;}
        return new("take","svs","svs.synthesize",a,null,"audit",new Dictionary<string,string>());
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetrieveEntirePcmMasterAndMatchScore(bool longMaster)
    {
        var engine=new TestEngine(); var p=Create(engine); await p.InitializeAsync();
        try
        {
            var xml=longMaster?Score.Replace("tempo=\"80\"","tempo=\"2\""):Score;
            var result=await p.InvokeAsync(Input(xml:xml),CT);
            Assert.True(result.Succeeded,result.ErrorCode);
            var n=engine.Last!.Notes;
            Assert.Equal(new int?[]{null,60,64,67,65,62,null},n.Select(v=>v.Midi));
            Assert.Equal("ら",n[3].Mora);
            Assert.Equal(longMaster?90:2.25,n[3].Start); Assert.Equal(longMaster?150:3.75,n[3].End);
            var m=result.Metadata;
            Assert.Equal("103",m["seed"]);Assert.Equal("A",m["model_revision"]);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(xml))),m["score_sha256"]);
            using var data=p.OpenArtifact(m["artifact_id"]);
            Assert.Equal(longMaster, data.Length>16*1024*1024);
            Assert.Equal(longMaster?"10584000":"264600",m["sample_frames"]);
            Assert.Equal("sha256:"+Convert.ToHexStringLower(await SHA256.HashDataAsync(data,CT)),result.OutputHash);
            Assert.Equal(data.Length,data.Position);
        }
        finally {await p.ShutdownAsync();}
    }
    [Theory]
    [InlineData("part_id","P2","SVS_PART_UNKNOWN")]
    [InlineData("lyrics_kana","さく","SVS_MORA_COUNT")]
    [InlineData("singer_id","unregistered","SVS_UNKNOWN_SINGER")]
    [InlineData("model_revision","not-A","SVS_UNKNOWN_REVISION")]
    [InlineData("purpose",null,"SVS_LICENSE_DENIED")]
    public async Task RejectsUnrenderableRequests(string key,string? value,string code)
    {
        var engine=new TestEngine();var p=Create(engine);await p.InitializeAsync();
        try
        {
            var result=await p.InvokeAsync(Input(key,value),CT);
            Assert.Equal(code,result.ErrorCode);Assert.Null(result.OutputHash);Assert.Null(engine.Last);
            Assert.Equal("SVS_POLYPHONY",(await p.InvokeAsync(Input(xml:Score.Replace("<rest/>","<chord/><rest/>")),CT)).ErrorCode);
        }
        finally {await p.ShutdownAsync();}
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialMastersAreDiscardedOnDeadlineOrCallerCancellation(bool caller)
    {
        var engine=new TestEngine{Block=true};var p=Create(engine,timeoutMs:caller?10000:200);await p.InitializeAsync();
        try
        {
            using var source=CancellationTokenSource.CreateLinkedTokenSource(CT);
            var pending=p.InvokeAsync(Input(),source.Token).AsTask();
            await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(5),CT);
            if(caller){await source.CancelAsync();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>pending);}
            else Assert.Equal("SVS_TIMEOUT",(await pending).ErrorCode);
            Assert.Empty(Directory.GetFiles(root,"*.wav"));Assert.Empty(Directory.GetFiles(root,"*.part"));
        }
        finally {await p.ShutdownAsync();}
    }
    [Fact]
    public async Task RejectsUnreviewedRegistrationAndWrongRuntimeRevision()
    {
        var p=Create(new TestEngine(),approved:false);
        Assert.Equal("SVS_LICENSE_DENIED",(await Assert.ThrowsAsync<SvsException>(p.InitializeAsync)).Code);
        p=Create(new TestEngine{Wrong=true});await p.InitializeAsync();
        try
        {
            var result=await p.InvokeAsync(Input(),CT);Assert.Equal("SVS_PROVENANCE_MISMATCH",result.ErrorCode);
            Assert.Empty(Directory.GetFiles(root,"*.wav"));
        }
        finally {await p.ShutdownAsync();}
    }
    [Fact]
    public async Task DirectEngineRefusesBeforeOpeningModelAssets()
    {
        var singer = new SvsSinger("test", "A", root, "absent", false, false, "");
        var engine = new DiffSingerEngine(Path.Combine(root, "absent-python"), Path.Combine(root, "absent-worker"));
        var request = new SvsRenderRequest([], singer, 0, Path.Combine(root, "render.wav"));
        var error = await Assert.ThrowsAsync<SvsException>(() => engine.RenderAsync(request, CT));
        Assert.Equal("SVS_LICENSE_DENIED", error.Code);
        Assert.False(File.Exists(request.OutputPath));
    }

    [Theory]
    [InlineData("weights")]
    [InlineData("dictionary")]
    [InlineData("vocoder")]
    public async Task DirectEngineRequiresEvidenceForEachAssetKind(string missing)
    {
        var evidence = new Dictionary<string,string>
        {
            ["weights"] = "synthetic", ["dictionary"] = "synthetic", ["vocoder"] = "synthetic"
        };
        evidence.Remove(missing);
        var record = new { state = "reviewed", singer_id = "fixture", revision = "1",
            manifest_sha256 = "synthetic", development = true, commercial = false, evidence };
        var recordPath = Path.Combine(root, "review.json");
        await File.WriteAllTextAsync(recordPath, System.Text.Json.JsonSerializer.Serialize(record), CT);
        var singer = new SvsSinger("fixture", "1", root, "synthetic", true, false, recordPath);
        var engine = new DiffSingerEngine(Path.Combine(root, "absent-python"), Path.Combine(root, "absent-worker"));
        var request = new SvsRenderRequest([], singer, 0, Path.Combine(root, "render.wav"));
        var error = await Assert.ThrowsAsync<SvsException>(() => engine.RenderAsync(request, CT));
        Assert.Equal("SVS_LICENSE_DENIED", error.Code);
        Assert.False(File.Exists(request.OutputPath));
    }

    public void Dispose()=>Directory.Delete(root,recursive:true);
}
