using AIKernel.Kernel.Inference;

namespace AIKernel.Providers.LocalLlm;

internal static class LocalRegistrationSource
{
    internal static DenseModelRegistration Read(string model, string? profile)
    {
        var (id, resource) = Path.GetExtension(model).ToLowerInvariant() switch
        {
            ".onnx" => ("qwen3-0.6b", "AIKernel.LocalLlm.qwen3-06b-onnx"),
            ".safetensors" or ".json" => ("qwen3-0.6b", "AIKernel.LocalLlm.qwen3-06b-safetensors"),
            _ => ("bonsai-1.7b", "AIKernel.LocalLlm.BonsaiRegistration")
        };
        return ReadRegistration(profile, id, resource);
    }

    private static DenseModelRegistration ReadRegistration(string? path, string id, string resource)
    {
        const string sizeError = "The model registration exceeds 64 KiB.";
        if (path is not null) return DenseProfilePin.ReadFile(path, id, sizeError);
        return DenseProfilePin.Read(System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)!, id, sizeError);
    }
}
