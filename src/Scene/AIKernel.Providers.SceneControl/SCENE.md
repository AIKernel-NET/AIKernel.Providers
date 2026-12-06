# AIKernel.Providers.SceneControl

Local scene assets and renderer observations for .NET 11. The host selects trusted source roots, allowed formats and authenticated renderer connections. File identities are source-relative. A file revision is the SHA-256 of the bytes observed. Renderer freshness uses the host receipt clock.

## .NET 11 quick start

The example reads the initial observation and prints `Missing`. A host supplies the authenticated connection and its read and report policies.

```sh
dotnet new console --framework net11.0 --name RendererSample
cd RendererSample
dotnet add package AIKernel.Providers.SceneControl --version 0.4.0
```

Replace `Program.cs` with the following example and run `dotnet run`.

```csharp
using AIKernel.Contracts.SceneControl;
using AIKernel.Providers.SceneControl;

var renderer = new SceneRendererStatusProvider("preview", "stage", () => null,
    () => false, () => true, TimeSpan.FromSeconds(5));
var result = await renderer.GetAsync("preview", "stage");
if (result is not SceneResult<SceneRendererObservation>.Succeeded success)
    throw new InvalidOperationException("Could not read the renderer status.");
Console.WriteLine(success.Value.Freshness);
```
