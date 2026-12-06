using System.Net;
namespace AIKernel.Providers.Distributed;

/// <summary>Configures the service identity, listener, advertised endpoints, and private files of a distributed host.</summary>
public sealed class DistributedHostOptions
{
    /// <summary>Service identifier returned in heartbeats and exported connection files.</summary>
    public required string Service { get; init; }
    /// <summary>Display name included in connection exports for clients.</summary>
    public required string Name { get; init; }
    /// <summary>Directory for the server identity, local credentials, and stored connection profiles.</summary>
    public required string PrivateDirectory { get; init; }
    /// <summary>Destination path for the client connection descriptor written by the host.</summary>
    public required string ConnectionFile { get; init; }
    /// <summary>Optional directory from which the host serves static files.</summary>
    public string? StaticDirectory { get; init; }
    /// <summary>Listener URI; the default binds to loopback on a dynamically assigned port.</summary>
    public Uri BindAddress { get; init; } = new("http://127.0.0.1:0");
    /// <summary>Optional externally reachable base URI used when exporting connection details.</summary>
    public Uri? AdvertisedAddress { get; init; }
    /// <summary>Allows unencrypted HTTP for non-loopback connections when explicitly enabled.</summary>
    public bool AllowPlainHttp { get; init; }
    /// <summary>Proxy addresses trusted to supply forwarded client and protocol headers.</summary>
    public IReadOnlyList<IPAddress> TrustedProxies { get; init; } = [];
}
