namespace AIKernel.Providers.Svs;

/// <summary>A continuous interval in seconds. A rest has no MIDI pitch or mora.</summary>
public sealed record SvsNote(double Start, double End, int? Midi, string? Mora, double Tempo);

/// <summary>An operator-reviewed, immutable singer registration. The manifest digest pins all model assets.</summary>
public sealed record SvsSinger(string Id, string Revision, string BankDirectory, string ManifestSha256,
    bool DevelopmentApproved, bool CommercialApproved, string LicenseRecord);

/// <summary>Resolved score and staging destination for a cancellable synthesis job.</summary>
public sealed record SvsRenderRequest(IReadOnlyList<SvsNote> Notes, SvsSinger Singer, int Seed, string OutputPath);

/// <summary>Execution provenance reported by the actual renderer.</summary>
public sealed record SvsRenderResult(string Engine, string SingerId, string Revision, int Seed);

/// <summary>Renders a PCM24 master to the private staging path and reports its identity.</summary>
public interface ISvsEngine
{
    /// <summary>Indicates whether the engine can start a job.</summary>
    bool IsAvailable { get; }
    /// <summary>Finishes writing the staged master before returning. Cancellation must stop the worker.</summary>
    Task<SvsRenderResult> RenderAsync(SvsRenderRequest request, CancellationToken token);
}

/// <summary>Failure suitable for returning from the capability boundary.</summary>
public sealed class SvsException(string code, string message) : Exception(message)
{
    /// <summary>Machine-readable failure reason.</summary>
    public string Code { get; } = code;
}
