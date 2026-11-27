using System.Security.Cryptography;
using System.Text.Json;
using AIKernel.Dtos.Capabilities;
using AIKernel.Providers.Tts;
using AIKernel.Providers.Svs;

if(args[0]=="tts")
{
    var uri=new Uri(args[1]);
    var provider=new TtsProvider(new(){Endpoint=uri,Voice="af_heart",Timeout=TimeSpan.FromMinutes(2)});
    await provider.InitializeAsync();
    using var http=new HttpClient();
    using var health=JsonDocument.Parse(await http.GetByteArrayAsync(new Uri(uri,"health")));
    bool extended=args[2]=="extended";
    var a=new Dictionary<string,string>{["text"]="Welcome home.",["voice"]="af_heart"};
    async Task<CapabilityInvocationResult> Invoke()=>await provider.InvokeAsync(new("accept","tts","tts.synthesize",a,null,null,new Dictionary<string,string>()));
    void Check(CapabilityInvocationResult r,string? error)
    {
        if(r.ErrorCode!=error || r.Succeeded!=(error==null)) throw new InvalidDataException(r.ErrorCode??"Unexpected response.");
        if(error!=null){if(r.OutputHash!=null || r.Metadata.ContainsKey("audio_base64")) throw new InvalidDataException("Audio on failure.");return;}
        var wave=Convert.FromBase64String(r.Metadata["audio_base64"]);
        if(r.OutputHash!="sha256:"+Convert.ToHexStringLower(SHA256.HashData(wave))) throw new InvalidDataException("Hash mismatch.");
        Console.WriteLine(JsonSerializer.Serialize(r.Metadata.Where(x=>x.Key!="audio_base64").ToDictionary(),new JsonSerializerOptions()));
        Console.WriteLine(r.OutputHash);
    }
    var plain=await Invoke();Check(plain,null);
    if(!extended && plain.Metadata["model_revision"]!="unknown") throw new InvalidDataException("Missing legacy provenance.");
    a["model_id"]="kokoro-82m";a["model_revision"]=extended?health.RootElement.GetProperty("model_revision").GetString()!:"absent";
    a["preset_id"]="af_heart";a["preset_revision"]=extended?health.RootElement.GetProperty("preset_revision").GetString()!:"absent";
    a["fallback_policy"]="forbid";
    Check(await Invoke(),extended?null:"TTS_SELECTION_UNSUPPORTED");
    if(extended){a["model_revision"]="missing";Check(await Invoke(),"TTS_REVISION_NOT_FOUND");}
    await provider.ShutdownAsync();
}
else if(args[0]=="svs")
{
    // args: reviewed settings, python, worker, score, output. This harness only requests development.
    var settings=JsonSerializer.Deserialize<SvsSettings>(await File.ReadAllTextAsync(args[1]),new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    var provider=new SvsProvider(settings,new DiffSingerEngine(args[2],args[3]));
    await provider.InitializeAsync();
    try
    {
        var a=new Dictionary<string,string>{["score_musicxml"]=await File.ReadAllTextAsync(args[4]),["part_id"]="P1",["lyrics_kana"]="さくらさく",
            ["singer_id"]="ritsu-diffsinger-expression-v1",["model_revision"]="1.0.1-expression-v1",["seed"]="103",["purpose"]="development"};
        var result=await provider.InvokeAsync(new("accept","svs","svs.synthesize",a,null,null,new Dictionary<string,string>()));
        if(!result.Succeeded) throw new InvalidDataException(result.ErrorCode);
        var m=result.Metadata;
        using var stream=provider.OpenArtifact(m["artifact_id"]);
        await using var output=new FileStream(args[5],FileMode.CreateNew,FileAccess.ReadWrite);
        await stream.CopyToAsync(output);output.Position=0;
        if(Convert.ToHexStringLower(await SHA256.HashDataAsync(output))!=m["wave_sha256"] ||
            m["channels"]!="1" || m["bit_depth"]!="24" || m["sample_rate_hz"]!="44100" ||
            Math.Abs(long.Parse(m["sample_frames"])/44100.0-6)>0.025) throw new InvalidDataException("Master verification failed.");
        Console.WriteLine(JsonSerializer.Serialize(m));
    }
    finally {await provider.ShutdownAsync();}
}
else throw new ArgumentException("Specify tts or svs.");
