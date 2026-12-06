using NuGet.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using AIKernel.Contracts.PackageManagement;

namespace AIKernel.Providers.PackageSources;

/// <summary>Reads versioned product catalogs and operator-pinned NuGet and wheel inventories over HTTPS.</summary>
/// <remarks>For feed inventories use the explicit repository ID prefixes nuget. and pypi. The catalog URL
/// and the permitted artifact origin are operator configuration. This adapter never executes package code.</remarks>
public sealed class CatalogPackageSource(PackageRepository repository,HttpClient client) : IPackageSource,IProductPackageCatalogReader
{
    /// <inheritdoc/>
    public PackageSourceId Source {get;}=Identity(repository.Id);

    /// <summary>Maps explicit feed aliases to their catalog, NuGet, or Python namespace.</summary>
    public static PackageSourceId Identity(string id)=>new(id.StartsWith("nuget.",StringComparison.Ordinal) ? PackageSourceKind.NuGet :
        id.StartsWith("pypi.",StringComparison.Ordinal) ? PackageSourceKind.PyPi : PackageSourceKind.ProductCatalog,id);

    /// <summary>Creates a credential-free transport with redirects disabled. The owner disposes it.</summary>
    public static HttpClient CreateTransport()
    {
        var handler=new SocketsHttpHandler{AllowAutoRedirect=false,UseCookies=false,ConnectTimeout=TimeSpan.FromSeconds(15)};
        var ca=Environment.GetEnvironmentVariable("AIKERNEL_PACKAGE_CA");
        if(!string.IsNullOrEmpty(ca))
        {
            var policy=new System.Security.Cryptography.X509Certificates.X509ChainPolicy
            {
                TrustMode=System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust,
                RevocationMode=System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
            };
            policy.CustomTrustStore.Add(System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(File.ReadAllText(ca)));
            handler.SslOptions.CertificateChainPolicy=policy;
        }
        HttpMessageHandler transport = string.IsNullOrEmpty(ca) ? handler : new RegistryTransport(handler);
        return new HttpClient(transport) { Timeout = TimeSpan.FromSeconds(30) };
    }

    // A private catalog CA applies only to private origins. Public registries retain system TLS validation.
    private sealed class RegistryTransport(HttpMessageHandler privateTransport) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker catalogs = new(privateTransport);
        private readonly HttpMessageInvoker registries = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var useSystemTrust = request.RequestUri?.IdnHost is "api.nuget.org" or "files.pythonhosted.org";
            return (useSystemTrust ? registries : catalogs).SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                catalogs.Dispose();
                registries.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private static string Text(JsonElement e,string field)=>e.GetProperty(field).GetString() ?? throw new JsonException(field);
    private static bool ValidId(string s)=>s.Length is >0 and <=128 && s.Split('.').All(p=>p.Length>0 && char.IsAsciiLetterOrDigit(p[0]) && p.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_'));
    private static void Validate(bool ok){if(!ok)throw new JsonException("Invalid catalog entry.");}
    private bool Allowed(Uri u)=>u.IsAbsoluteUri && u is { Scheme:"https",UserInfo:"",Fragment:"",Query:"" } &&
        (Uri.Compare(u,repository.CatalogUri,UriComponents.SchemeAndServer,UriFormat.SafeUnescaped,StringComparison.OrdinalIgnoreCase)==0 ||
        u.IsDefaultPort && (Source.Kind==PackageSourceKind.NuGet && u.IdnHost=="api.nuget.org" || Source.Kind==PackageSourceKind.PyPi && u.IdnHost=="files.pythonhosted.org"));

    private static PackageRequirement Requirement(JsonElement e)
    {
        string id=Text(e,"id");var origin=e.GetProperty("source");var key=Text(origin,"id");Validate(ValidId(id) && ValidId(key));
        var source=new PackageSourceId(Text(origin,"kind") switch {"productCatalog"=>PackageSourceKind.ProductCatalog,"nuget"=>PackageSourceKind.NuGet,"pypi"=>PackageSourceKind.PyPi,_=>throw new JsonException()},key);
        var version=e.GetProperty("version");
        PackageVersionRequest request=Text(version,"kind") switch {"exact"=>new PackageVersionRequest.Exact(Text(version,"value")),
            "range"=>new PackageVersionRequest.Range(Text(version,"value")),"last"=>new PackageVersionRequest.LatestStable(),_=>throw new JsonException()};
        return new(id,request,source);
    }

    /// <inheritdoc/>
    public async ValueTask<PackageResult<ProductPackageCatalog>> ReadAsync(PackageRepository registered,CancellationToken cancellationToken=default)
    {
        if(registered!=repository || !Allowed(registered.CatalogUri)) return new PackageResult<ProductPackageCatalog>.Refused(PackageFailure.PolicyDenied);
        try
        {
            byte[] trustedDigest;
            try { trustedDigest = await CatalogSignature.AuthenticateAsync(registered, client, cancellationToken); }
            catch (Exception error) when (error is CryptographicException or InvalidDataException or IOException or UnauthorizedAccessException or
                JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
            { return new PackageResult<ProductPackageCatalog>.Refused(PackageFailure.IntegrityFailure); }
            using var response=await client.GetAsync(registered.CatalogUri,HttpCompletionOption.ResponseHeadersRead,cancellationToken);
            response.EnsureSuccessStatusCode();
            if(response.RequestMessage?.RequestUri!=registered.CatalogUri) return new PackageResult<ProductPackageCatalog>.Refused(PackageFailure.PolicyDenied);
            using var content=await response.Content.ReadAsStreamAsync(cancellationToken);
            var raw = await CatalogSignature.ReadBoundedAsync(content, 4 * 1024 * 1024, cancellationToken);
            if (!SHA256.HashData(raw).AsSpan().SequenceEqual(trustedDigest))
                return new PackageResult<ProductPackageCatalog>.Refused(PackageFailure.IntegrityFailure);
            using var doc=JsonDocument.Parse(raw,new JsonDocumentOptions{AllowDuplicateProperties=false,MaxDepth=32});
            var root=doc.RootElement;
            if(root.GetProperty("schemaVersion").GetInt32()!=1)return new PackageResult<ProductPackageCatalog>.Refused(PackageFailure.Unsupported);
            var revision=Text(root,"catalogVersion");Validate(!string.IsNullOrWhiteSpace(revision));
            var packages=new List<ProductPackage>();var ids=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var item in root.GetProperty("packages").EnumerateArray())
            {
                string id=Text(item,"id");Validate(ValidId(id) && ids.Add(id));var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var versions=new List<ProductPackageVersion>();
                foreach(var release in item.GetProperty("versions").EnumerateArray())
                {
                    string version=Text(release,"version");Validate(version.Length is >0 and <128 && version.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '+' or '_' or '!') && seen.Add(version));
                    var deps=release.GetProperty("dependencies").EnumerateArray().Select(Requirement).ToArray();
                    var a=release.GetProperty("artifact");var uri=new Uri(Text(a,"url"),UriKind.Absolute);
                    var hex=Text(a,"sha256");var format=Text(a,"format");
                    Validate(Allowed(uri) && hex.Length==64 && hex.All(char.IsAsciiHexDigitLower));
                    Validate(Source.Kind switch { PackageSourceKind.NuGet=>format=="nupkg",PackageSourceKind.PyPi=>format=="wheel",_=>format=="zip"});
                    long? size=a.TryGetProperty("sizeBytes",out var sizeValue)?sizeValue.GetInt64():null;
                    Validate(size==null || size is >0 and <=134217728);
                    versions.Add(new(version,deps,new PackageArtifact{Uri=uri,Format=format,Sha256=hex,SizeBytes=size}));
                }
                Validate(versions.Count>0);packages.Add(new(id,versions));
            }
            return new PackageResult<ProductPackageCatalog>.Succeeded(new(){SchemaVersion=1,CatalogVersion=revision,
                CatalogSha256=Convert.ToHexStringLower(SHA256.HashData(raw)),Repository=registered,Packages=packages});
        }
        catch(HttpRequestException){return new PackageResult<ProductPackageCatalog>.Refused(PackageFailure.SourceUnavailable);}
        catch(OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {return new PackageResult<ProductPackageCatalog>.Refused(PackageFailure.SourceUnavailable);}
        catch(Exception e) when(e is InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {return new PackageResult<ProductPackageCatalog>.Refused(PackageFailure.InvalidInput);}
    }

    /// <inheritdoc/>
    public async ValueTask<PackageResult<IReadOnlyList<PackageCandidate>>> FindAsync(PackageRequirement requirement,PackageTarget target,CancellationToken cancellationToken=default)
    {
        var read=await ReadAsync(repository,cancellationToken);
        if(read is PackageResult<ProductPackageCatalog>.Refused no)return new PackageResult<IReadOnlyList<PackageCandidate>>.Refused(no.Reason);
        var catalog=((PackageResult<ProductPackageCatalog>.Succeeded)read).Value;
        var p=catalog.Packages.SingleOrDefault(x=>x.Id==requirement.Id);
        if(p==null)return new PackageResult<IReadOnlyList<PackageCandidate>>.Refused(PackageFailure.NotFound);
        IEnumerable<ProductPackageVersion> releases=p.Versions;
        if(Source.Kind==PackageSourceKind.PyPi)
            releases=releases.Where(v=>WheelMatches(v.Artifact.Uri,target));
        if (requirement.Version is PackageVersionRequest.Exact exact)
            releases = releases.Where(release => release.Version == exact.Version ||
                Source.Kind != PackageSourceKind.PyPi && NuGetVersion.TryParse(exact.Version, out var wanted) &&
                NuGetVersion.TryParse(release.Version, out var offered) && VersionComparer.VersionRelease.Equals(wanted, offered));
        else if (Source.Kind != PackageSourceKind.PyPi && requirement.Version is PackageVersionRequest.Range or PackageVersionRequest.LatestStable)
        {
            VersionRange? range = null;
            if (requirement.Version is PackageVersionRequest.Range requested && !VersionRange.TryParse(requested.Constraint, out range))
                return new PackageResult<IReadOnlyList<PackageCandidate>>.Refused(PackageFailure.InvalidInput);
            var stable = new List<ProductPackageVersion>();
            foreach (var release in releases)
            {
                if (!NuGetVersion.TryParse(release.Version, out var version))
                    return new PackageResult<IReadOnlyList<PackageCandidate>>.Refused(PackageFailure.Unsupported);
                if (!version.IsPrerelease && (range is null || range.Satisfies(version))) stable.Add(release);
            }
            releases = stable;
        }
        else return new PackageResult<IReadOnlyList<PackageCandidate>>.Refused(PackageFailure.Unsupported);
        var matches = releases.Select(release => new PackageCandidate(new PackageProvenance
        {
            Package = new(Source, p.Id, release.Version), SourceUri = repository.CatalogUri, Artifact = release.Artifact,
            DigestSource = Source.Kind == PackageSourceKind.ProductCatalog ? PackageDigestSource.ProductCatalog : PackageDigestSource.OperatorManifest,
            DigestReference = repository.CatalogUri.AbsoluteUri, CatalogVersion = catalog.CatalogVersion, CatalogSha256 = catalog.CatalogSha256
        }, release.Dependencies)).ToArray();
        return matches.Length == 0
            ? new PackageResult<IReadOnlyList<PackageCandidate>>.Refused(PackageFailure.NotFound)
            : new PackageResult<IReadOnlyList<PackageCandidate>>.Succeeded(matches);
    }
    private static bool WheelMatches(Uri uri,PackageTarget target)
    {
        var name=uri.Segments[^1];
        if(!name.EndsWith(".whl",StringComparison.OrdinalIgnoreCase))return false;
        var parts=name[..^4].Split('-');if(parts.Length<5)return false;
        return (from py in parts[^3].Split('.') from abi in parts[^2].Split('.') from platform in parts[^1].Split('.')
                select py+"-"+abi+"-"+platform).Any(target.PythonWheelTags.Contains);
    }
    /// <inheritdoc/>
    public async ValueTask<PackageResult<Stream>> OpenArtifactAsync(PackageProvenance provenance,CancellationToken cancellationToken=default)
    {
        if(provenance.Package.Source!=Source || provenance.SourceUri!=repository.CatalogUri || !Allowed(provenance.Artifact.Uri))
            return new PackageResult<Stream>.Refused(PackageFailure.PolicyDenied);
        try
        {
            // GetStreamAsync rejects non-success status, including redirects on the supplied production transport.
            return new PackageResult<Stream>.Succeeded(await client.GetStreamAsync(provenance.Artifact.Uri,cancellationToken));
        }
        catch(HttpRequestException){return new PackageResult<Stream>.Refused(PackageFailure.SourceUnavailable);}
        catch(OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {return new PackageResult<Stream>.Refused(PackageFailure.SourceUnavailable);}
    }
}
