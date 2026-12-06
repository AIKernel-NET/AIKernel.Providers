using AIKernel.Contracts.Video;
using AIKernel.Providers.Wan;
using System.Text.Json;

if (args.Length != 5) throw new ArgumentException("Usage: <snapshot> <private root> <python> <bridge directory> <start.png>");
var root = Path.GetFullPath(args[1]);
var settings = new WanVideoSettings { ConfigurationRoot=Path.Combine(root,"config"),OutputRoot=Path.Combine(root,"results"),
    PythonExecutable=Path.GetFullPath(args[2]),RuntimeDirectory=Path.GetFullPath(args[3]),NodeId="local-validation-node",CudaOrdinal=0 };
var provider = new WanVideoProvider(settings);
var request = new VideoGenerationRequest {Prompt="A warm paper lantern sways slowly over a dark blue lake.",Seed=72121,
    Width=192,Height=128,Frames=9,FramesPerSecond=8,SamplingSteps=4};
try { await provider.GenerateAsync(request with {EndFrame=new byte[]{1}}); throw new Exception("Unexpected end-frame success."); }
catch (NotSupportedException) { }
using(var cts=new CancellationTokenSource())
{
    cts.Cancel();
    try { await provider.GenerateAsync(request,cts.Token); throw new Exception("Unexpected cancelled success."); }
    catch(OperationCanceledException) { }
}
var registry = new WanModelRegistration(settings.ConfigurationRoot);
await registry.ActivateAsync(args[0]);
foreach(var mode in new[]{"text","image"})
{
    var current = mode=="text" ? request : request with {StartFrame=await File.ReadAllBytesAsync(args[4])};
    for(var i=0;i<2;i++)
    {
        var result=await provider.GenerateAsync(current);
        Console.WriteLine(JsonSerializer.Serialize(new {mode,run=i,result}));
    }
}
