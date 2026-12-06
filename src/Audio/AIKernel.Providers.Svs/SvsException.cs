namespace AIKernel.Providers.Svs;

/// <summary>Failure suitable for returning from the capability boundary.</summary>
public sealed class SvsException(string code, string message) : Exception(message)
{
    /// <summary>Machine-readable failure reason.</summary>
    public string Code { get; } = code;
}
