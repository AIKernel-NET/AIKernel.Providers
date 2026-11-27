using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using AIKernel.Abstractions.Capabilities;
using AIKernel.Abstractions.Models;
using AIKernel.Abstractions.Providers;
using AIKernel.Dtos.Capabilities;
using AIKernel.Dtos.Core;
using AIKernel.Dtos.Routing;
using AIKernel.Enums;

namespace AIKernel.Providers.Svs;

/// <summary>Private host configuration. The first registered revision per singer is the default.</summary>
public sealed record SvsSettings(string ArtifactDirectory, IReadOnlyList<SvsSinger> Singers, TimeSpan Timeout, TimeSpan ArtifactLifetime);

/// <summary>Resolves licensed singers, runs a score and serves completed verified PCM24 artifacts.</summary>
public sealed class SvsProvider : IProvider, ICapabilityModuleInvoker
{
    private readonly SvsSettings _settings;
    private readonly SvsSinger[] _singers;
    private readonly ISvsEngine _engine;
    private readonly SemaphoreSlim _job = new(1,1);
    private readonly SemaphoreSlim _lifecycle = new(1,1);
    private readonly string _store;
    private volatile CancellationTokenSource? _lifetime;
    private Timer? _sweeper;

    /// <summary>Construct a provider with a host-owned private directory and trusted engine.</summary>
    public SvsProvider(SvsSettings settings, ISvsEngine engine)
    {
        _settings=settings ?? throw new ArgumentNullException(nameof(settings));
        _engine=engine ?? throw new ArgumentNullException(nameof(engine));
        if (!Path.IsPathFullyQualified(settings.ArtifactDirectory) || settings.Timeout<=TimeSpan.Zero ||
            settings.Timeout>TimeSpan.FromDays(1) || settings.ArtifactLifetime<=TimeSpan.Zero ||
            settings.ArtifactLifetime>TimeSpan.FromDays(30)) throw new ArgumentException("Invalid SVS limits or artifact directory.");
        _store=Path.GetFullPath(settings.ArtifactDirectory);
        _singers=settings.Singers.ToArray();
        if (_singers.Any(s=>!Token(s.Id) || !Token(s.Revision)) ||
            _singers.GroupBy(s=>(s.Id,s.Revision)).Any(g=>g.Count()!=1))
            throw new ArgumentException("Each singer and revision must be unique.");
    }
    private static bool Token(string? id) => id is {Length:>0 and <=96} && id.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static bool HasTerms(SvsSinger singer)
    {
        if ((!singer.DevelopmentApproved && !singer.CommercialApproved) || string.IsNullOrWhiteSpace(singer.LicenseRecord)
            || !Path.IsPathFullyQualified(singer.LicenseRecord)) return false;
        try
        {
            using var file = File.OpenRead(singer.LicenseRecord);
            if (file.Length is 0 or > 32768) return false;
            using var document = JsonDocument.Parse(file);
            var record = document.RootElement;
            return record.GetProperty("state").GetString() == "reviewed"
                && record.GetProperty("singer_id").GetString() == singer.Id
                && record.GetProperty("revision").GetString() == singer.Revision
                && record.GetProperty("manifest_sha256").GetString() == singer.ManifestSha256
                && (!singer.DevelopmentApproved || record.GetProperty("development").GetBoolean())
                && (!singer.CommercialApproved || record.GetProperty("commercial").GetBoolean())
                && new[] { "weights", "dictionary", "vocoder" }.All(k =>
                    !string.IsNullOrWhiteSpace(record.GetProperty("evidence").GetProperty(k).GetString()));
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException
            or KeyNotFoundException or UnauthorizedAccessException) { return false; }
    }
    /// <inheritdoc/>
    public string ProviderId=>"svs";
    /// <inheritdoc/>
    public string Name=>"Singing Voice Synthesis";
    /// <inheritdoc/>
    public string Version=>global::AIKernel.Providers.ProviderBuildVersion.Value;
    /// <inheritdoc/>
    public IProviderCapabilities GetCapabilities()=>new SvsCapabilities();
    /// <summary>Capability descriptor for registering the provider with AIKernel.</summary>
    public CapabilityModuleDescriptor ToCapabilityDescriptor()=>new(ProviderId,Name,CapabilityModuleKind.ManagedAssembly,
        CapabilityInvocationMode.AssemblyReference,Version,typeof(SvsProvider).FullName,null,null,["svs.synthesize"],[],
        new Dictionary<string,string>{["format"]="audio/wav;pcm=24",["singers"]=_lifetime is null ? "" :
            string.Join(",",_singers.Where(HasTerms).Select(s=>s.Id+"@"+s.Revision))});
    /// <inheritdoc/>
    public async Task InitializeAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_lifetime is not null) return;
            foreach(var s in _singers)
            {
                if (!HasTerms(s)) throw new SvsException("SVS_LICENSE_DENIED","Registration requires a reviewed license record.");
                if (_engine is DiffSingerEngine) await DiffSingerEngine.CheckAssetsAsync(s,CancellationToken.None);
            }
            Directory.CreateDirectory(_store);
            Sweep();
            _sweeper=new Timer(_=>Sweep(),null,TimeSpan.FromMinutes(1),TimeSpan.FromMinutes(1));
            _lifetime=new CancellationTokenSource();
        }
        finally { _lifecycle.Release(); }
    }
    /// <inheritdoc/>
    public async Task ShutdownAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            var lifetime=Interlocked.Exchange(ref _lifetime,null);
            if (lifetime is null) return;
            await lifetime.CancelAsync();
            await _job.WaitAsync();
            _job.Release();
            _sweeper?.Dispose();
            _sweeper=null;
        }
        finally { _lifecycle.Release(); }
    }
    /// <inheritdoc/>
    public Task<bool> IsAvailableAsync()=>Task.FromResult(_lifetime is not null && _engine.IsAvailable && _singers.Any(HasTerms));
    /// <inheritdoc/>
    public async Task<ProviderHealthStatus> GetHealthAsync()=>new(await IsAvailableAsync(),"SVS engine and reviewed singer availability",DateTime.UtcNow,0);

    private void Sweep()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_store,"*.wav"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file),"N",out _)) continue;
                if (DateTime.UtcNow-File.GetLastWriteTimeUtc(file)>=_settings.ArtifactLifetime) File.Delete(file);
            }
        }
        catch (IOException) { /* A concurrent reader or another host may have just removed the file. */ }
        catch (UnauthorizedAccessException) { /* Another process may hold an artifact open. */ }
    }
    /// <summary>Opens a completed, unexpired master by opaque ID. The caller owns the stream.</summary>
    public Stream OpenArtifact(string id)
    {
        if (!Guid.TryParseExact(id,"N",out var guid)) throw new FileNotFoundException("Unknown artifact.");
        var path=Path.Combine(_store,guid.ToString("N")+".wav");
        if (DateTime.UtcNow-File.GetLastWriteTimeUtc(path)>=_settings.ArtifactLifetime)
            throw new FileNotFoundException("Expired or unknown artifact.");
        return new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,65536,FileOptions.SequentialScan);
    }

    /// <inheritdoc/>
    public async ValueTask<CapabilityInvocationResult> InvokeAsync(CapabilityInvocationRequest request,CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CapabilityInvocationResult Fail(string code,string message)=>new(request.InvocationId,request.CapabilityId,false,null,code,message,request.ReplayLogHash,
            new Dictionary<string,string>{{"provider",ProviderId}});
        if (request.CapabilityId!=ProviderId || request.Operation!="svs.synthesize") return Fail("SVS_OPERATION_NOT_SUPPORTED","Use svs.synthesize.");
        var lifetime=_lifetime;
        if(lifetime is null || !_engine.IsAvailable) return Fail("SVS_UNAVAILABLE","Initialize an available engine.");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,lifetime.Token);
        deadline.CancelAfter(_settings.Timeout);
        var token=deadline.Token;
        var a=request.Arguments;
        var id=Guid.NewGuid().ToString("N");
        var stage=Path.Combine(_store,id+".part");
        var acquired=false;
        try
        {
            var singerId=a.GetValueOrDefault("singer_id");
            var options=_singers.Where(s=>s.Id==singerId).ToArray();
            if(options.Length==0) return Fail("SVS_UNKNOWN_SINGER","Unregistered singer.");
            var singer=a.TryGetValue("model_revision",out var rev) ? options.FirstOrDefault(s=>s.Revision==rev) : options[0];
            if(singer is null) return Fail("SVS_UNKNOWN_REVISION","Unregistered revision.");
            var purpose=a.GetValueOrDefault("purpose","commercial");
            if(purpose is not ("commercial" or "development")) return Fail("SVS_INVALID_PURPOSE","Unknown purpose.");
            if(!HasTerms(singer) || !(purpose=="development" ? singer.DevelopmentApproved : singer.CommercialApproved))
                return Fail("SVS_LICENSE_DENIED","No approval for this singer and purpose.");
            int seed=RandomNumberGenerator.GetInt32(int.MaxValue);
            if(a.TryGetValue("seed",out var value) && (!int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out seed) || seed<0))
                return Fail("SVS_INVALID_SEED","Use a nonnegative 32-bit seed.");
            var xml=a.GetValueOrDefault("score_musicxml","");
            var notes=MusicScore.Parse(xml,a.GetValueOrDefault("lyrics_kana",""),a.GetValueOrDefault("part_id"));
            await _job.WaitAsync(token);
            acquired=true;
            if (!HasTerms(singer)) return Fail("SVS_LICENSE_DENIED", "Approval changed while queued.");
            var rendered=await _engine.RenderAsync(new(notes,singer,seed,stage),token);
            token.ThrowIfCancellationRequested();
            if(!Token(rendered.Engine) || rendered.SingerId!=singer.Id || rendered.Revision!=singer.Revision || rendered.Seed!=seed)
                return Fail("SVS_PROVENANCE_MISMATCH","Worker identity or seed mismatch.");
            WaveArtifact format; string sha;
            await using(var file=File.OpenRead(stage))
            {
                format=WaveArtifact.Inspect(file);
                if(Math.Abs((double)format.Frames/format.Rate-notes[^1].End)>0.025)
                    return Fail("SVS_INVALID_AUDIO","Master duration differs from score.");
                sha=Convert.ToHexStringLower(await SHA256.HashDataAsync(file,token));
            }
            var now=DateTime.UtcNow;
            var metadata=new Dictionary<string,string>{
                ["provider"]=ProviderId,["artifact_id"]=id,["expires_utc"]=(now+_settings.ArtifactLifetime).ToString("O"),
                ["wave_sha256"]=sha,["format"]="wav",["bit_depth"]="24",["sample_rate_hz"]=format.Rate.ToString(CultureInfo.InvariantCulture),
                ["channels"]=format.Channels.ToString(CultureInfo.InvariantCulture),["sample_frames"]=format.Frames.ToString(CultureInfo.InvariantCulture),
                ["engine"]=rendered.Engine,["singer_id"]=rendered.SingerId,["model_revision"]=rendered.Revision,
                ["seed"]=rendered.Seed.ToString(CultureInfo.InvariantCulture),["score_sha256"]=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(xml)))};
            if (!HasTerms(singer)) return Fail("SVS_LICENSE_DENIED", "Approval changed during rendering.");
            File.SetLastWriteTimeUtc(stage,now);
            token.ThrowIfCancellationRequested();
            File.Move(stage,Path.Combine(_store,id+".wav"));
            return new(request.InvocationId,ProviderId,true,"sha256:"+sha,null,null,request.ReplayLogHash,metadata);
        }
        catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested)
        { return lifetime.IsCancellationRequested ? Fail("SVS_UNAVAILABLE","Provider stopped.") : Fail("SVS_TIMEOUT","Synthesis deadline elapsed."); }
        catch(SvsException e){return Fail(e.Code,e.Message);}
        catch(Exception e) when(e is XmlException or FormatException or OverflowException or ArgumentException)
        {return Fail("SVS_INVALID_SCORE","Malformed score or numeric value.");}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or JsonException or System.ComponentModel.Win32Exception)
        {return Fail("SVS_WORKER_FAILURE","Could not verify assets or complete the staged master.");}
        finally
        {
            try { if(acquired) File.Delete(stage); } finally { if(acquired) _job.Release(); }
        }
    }
}
