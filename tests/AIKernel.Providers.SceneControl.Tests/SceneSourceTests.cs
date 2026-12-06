using AIKernel.Contracts.SceneControl;

namespace AIKernel.Providers.SceneControl.Tests;

public sealed class SceneSourceTests
{
    private static T Ok<T>(SceneResult<T> r) => Assert.IsType<SceneResult<T>.Succeeded>(r).Value;
    private static SceneFailure Error<T>(SceneResult<T> r) => Assert.IsType<SceneResult<T>.Refused>(r).Reason;

    [Fact]
    public async Task CatalogObservesActualBytesAndSeparatesMissingFromEmpty()
    {
        using var cleanup = new TestDirectory();
        var folder = cleanup.Directory;
        var path = folder.FullName;
        var source = new DirectorySceneAssetCatalog(new Dictionary<string,string> { ["assets"]=path, ["gone"]=Path.Combine(path,"absent") },["vrm"]);
        var token = TestContext.Current.CancellationToken;
        Assert.Empty(Ok(await source.FindAsync(new("assets",null,1),token)).Assets);
        Assert.Equal(SceneFailure.SourceUnavailable,Error(await source.FindAsync(new("gone",null,1),token)));
        Assert.Equal(SceneFailure.Unsupported,Error(await source.FindAsync(new("assets","exe",1),token)));
        Assert.Equal(SceneFailure.InvalidInput,Error(await source.FindAsync(new("assets","vrm",1,"-1"),token)));
        var time = new DateTime(2025,1,1,0,0,0,DateTimeKind.Utc);
        foreach (var name in new[]{"b.vrm","a.vrm"})
        {
            var f=Path.Combine(path,name);await File.WriteAllBytesAsync(f,[1,2,3],token);File.SetLastWriteTimeUtc(f,time);
        }
        var page=Ok(await source.FindAsync(new("assets","vrm",1),token));
        var first=Assert.Single(page.Assets);Assert.Equal("a.vrm",first.Reference.AssetId);
        Assert.Equal("b.vrm",Assert.Single(Ok(await source.FindAsync(new("assets","VRM",1,page.NextCursor),token)).Assets).Reference.AssetId);
        Assert.Equal(first.Reference, Ok(await source.ObserveAsync(first.Reference,token)).Reference);
        await File.WriteAllBytesAsync(Path.Combine(path,"a.vrm"),[3,2,1],token);
        File.SetLastWriteTimeUtc(Path.Combine(path,"a.vrm"),time);
        Assert.NotEqual(first.Reference.Version,Ok(await source.ObserveAsync(first.Reference,token)).Reference.Version);
        Assert.Equal(SceneFailure.InvalidInput,Error(await source.ObserveAsync(first.Reference with {AssetId="../b.vrm"},token)));
        Assert.Equal(SceneFailure.NotFound,Error(await source.ObserveAsync(first.Reference with {AssetId="missing.vrm"},token)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await source.FindAsync(new("assets",null,1),new(true)));
    }

    private sealed class TestDirectory : IDisposable
    {
        internal DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory();
        public void Dispose() => Directory.Delete(true);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task OnlyTheAuthenticatedLiveConnectionCanAdvanceAnObservation()
    {
        var clock=new Clock(); string? session="one"; bool writer=false,reader=true;
        var p=new SceneRendererStatusProvider("render","scene",()=>session,()=>writer,()=>reader,TimeSpan.FromSeconds(3),clock);
        var ct=TestContext.Current.CancellationToken;
        Assert.Equal(SceneObservationFreshness.Missing,Ok(await p.GetAsync("render","scene",ct)).Freshness);
        var channels=new List<string>{"face"};
        var input=new SceneRendererReport("render","scene","7",clock.Now.AddMinutes(-1),new Dictionary<string,SceneAssetReference>(),channels,"one",4,[]);
        Assert.Equal(SceneFailure.PolicyDenied,Error(await p.ObserveAsync(input,ct)));
        writer=true;
        var accepted=Ok(await p.ObserveAsync(input,ct));channels.Clear();
        Assert.Equal(clock.Now,accepted.ReceivedAt);Assert.Single(accepted.Report!.SupportedChannels);
        Assert.Equal(SceneFailure.StaleRevision,Error(await p.ObserveAsync(input with {Sequence=3}, ct)));
        clock.Now+=TimeSpan.FromSeconds(4);
        Assert.Equal(SceneObservationFreshness.Stale,Ok(await p.GetAsync("render","scene",ct)).Freshness);
        session="two";
        Assert.Equal(SceneObservationFreshness.Missing,Ok(await p.GetAsync("render","scene",ct)).Freshness);
        Assert.Equal(SceneFailure.PolicyDenied,Error(await p.ObserveAsync(input,ct)));
        Assert.Equal(SceneObservationFreshness.Current,Ok(await p.ObserveAsync(input with {ConnectionId="two",Sequence=0},ct)).Freshness);
        reader=false;
        Assert.Equal(SceneFailure.PolicyDenied,Error(await p.GetAsync("render","scene",ct)));
    }
}
