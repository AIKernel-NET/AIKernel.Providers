using AIKernel.Kernel.Inference;

namespace AIKernel.Providers.LocalLlm;

/// <summary>Binds the configured model path and optional profile to a Kernel registration lease.</summary>
internal static class LocalModelReader
{
    internal static IDenseRegistrationLease Bind(LocalLlmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string? profile = null;
        GgufMemoryOptions? memory = null;
        if (settings is RegisteredLocalLlmSettings registered)
        {
            profile = registered.RegistrationFile;
            memory = registered.WeightMemory;
        }
        return IDenseRegistrationLease.Create(settings.BonsaiModelPath, profile, settings.CpuThreads, settings.ContextTokens, memory);
    }

    internal static DenseModelSession Open(string path, LocalLlmSettings settings, CancellationToken cancellation)
        => Bind(settings with { BonsaiModelPath = path }).Open(cancellation);
}
