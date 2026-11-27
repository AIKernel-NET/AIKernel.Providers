# Local LLM Provider

`chat.local` generates a reply using the AIKernel.Kernel CPU inference engine. The host supplies a registered checkpoint. The example uses Bonsai 1.7B Q1_0 GGUF. The provider opens the weights on the first valid request and reuses the model within that invoker. Use one invoker per registered model and dispose it at host shutdown.

```csharp
using AIKernel.Dtos.Capabilities;
using AIKernel.Providers.LocalLlm;

using var invoker = new LocalLlmInvoker(new LocalLlmSettings
{
    BonsaiModelPath = "/models/Bonsai-1.7B-Q1_0.gguf",
    CpuThreads = 4,
    ContextTokens = 1024,
    MaxPromptCharacters = 4096,
    MaxNewTokens = 128
});

var request = new CapabilityInvocationRequest(
    "example-1", "local-llm", "chat.local",
    new Dictionary<string, string> { ["prompt"] = "Write a one-sentence greeting." },
    InputHash: null, ReplayLogHash: null, Metadata: new Dictionary<string, string>());

var result = await invoker.InvokeAsync(request);
Console.WriteLine(result.Succeeded ? result.Metadata["text"] : result.ErrorCode);
```

For a manifest loader using the parameterless constructor, set `AIKERNEL_LOCAL_LLM_MODEL_PATH` in the host process before constructing the invoker. The model file is supplied by the host. `SystemPrompt` is host configuration. A request can supply `prompt` and optionally `max_new_tokens` within the host-configured cap. The cap is used when the argument is omitted.

The successful result includes `text`, token counts, `finish_reason`, `cpu_backend`, and a SHA-256 digest of the UTF-8 reply in `OutputHash`. Treat the text and digest as response data when deciding what to log. Missing models, unreadable or unsupported model files, invalid arguments, and empty replies return explicit failures. Cancellation raises `OperationCanceledException`.

For local embeddings, register an embedding model with `AIKernel.Providers.Embedding` and call its `IEmbeddingRequestProvider` contract. Requests for `embedding.local` to this invoker return `provider.model_not_registered`.

## Choosing a registration and checking readiness

The manifest registers `local-llm`. A parameterless `LocalLlmProvider` uses `providers.local-llm`. To publish the manifest ID from a directly constructed provider, set `LocalLlmSettings.ProviderId = "local-llm"`. Only the parameterless **invoker** reads `AIKERNEL_LOCAL_LLM_MODEL_PATH` at construction. An invoker obtained from `provider.CreateInvoker()` uses the provider's settings.

With no model path, `InitializeAsync()` can succeed and `IsAvailableAsync()` can return true. This reports the provider lifecycle. A valid `chat.local` request still returns `provider.model_not_registered`. A configured path is checked at initialization and registration errors can propagate directly to the host. Call `ShutdownAsync()` to deactivate the provider.

For automatic registration, point `BonsaiModelPath` at one model directory, for example `/models/Qwen/Qwen3-0.6B`. If a library contains two supported models or revisions, select an individual directory. To pin the weights and tokenizer, supply the matching registration file from the package's `profiles/` directory (the host chooses where to install it).

```csharp
var provider = new LocalLlmProvider(new RegisteredLocalLlmSettings
{
    ProviderId = "local-llm",
    BonsaiModelPath = "/models/Qwen/Qwen3-0.6B",
    RegistrationFile = "/etc/aikernel/profiles/qwen3-06b-safetensors.json"
});
await provider.InitializeAsync();
using var invoker = provider.CreateInvoker();
```

| Situation | What the caller observes |
| --- | --- |
| Missing model or path during invocation, or an `embedding.local` request | `provider.model_not_registered` |
| Ambiguous directory, mismatched pin, unsupported or unreadable model | Kernel registration may throw `InvalidDataException`, `NotSupportedException` or an I/O exception. During invocation these failures map to `LOCAL_LLM_MODEL_UNAVAILABLE`. |
| Unregistered GGUF digest | The direct Kernel exception carries `AIKernel.RejectionCode` and `AIKernel.WeightsSha256` in `Data`. When a library rejects every candidate it retains the first detailed reason. The invoker returns the general model-unavailable code. |
| Unknown operation, including `CHAT.LOCAL` | `LOCAL_LLM_OPERATION_NOT_SUPPORTED` |
| Invalid prompt, token limit or context length | `LOCAL_LLM_INVALID_ARGUMENT` |
| Empty generated reply | `LOCAL_LLM_EMPTY_OUTPUT` |
| Caller cancellation | `OperationCanceledException` propagates. |

The response field `cpu_backend` copies `CpuGeneration.CpuBackend`, the CPU kernel label for that generation. Use the Kernel session's `ExecutionBackend` to identify accelerator placement.

## Using Qwen3-0.6B

Set the same host path setting to `onnx/model.onnx` or `model.safetensors`. Keep the original tokenizer, configuration and external weights alongside the model. The built-in profiles pin ONNX to `onnx-community/Qwen3-0.6B-ONNX@79346d370dfae34801d26993fda9ae2372900fd0` (FP32 graph) and SafeTensors to `Qwen/Qwen3-0.6B@c1899de289a04d12100db370d81485cdf75e47ca`. Allow approximately 2.4 GB of temporary disk space per open session. For a sharded repack, supply the index path, its SHA-256 lock and an external profile through `RegisteredLocalLlmSettings.RegistrationFile`. See the Kernel guide `docs/local-model-registration-0.3.md` for the lock format. The request and response for `chat.local` are identical for all three formats.

## SmolLM2 CPU snapshot in the 0.3.0 development build

Download the original model.safetensors, config.json, generation_config.json, tokenizer.json, tokenizer_config.json, merges.txt, vocab.json and special_tokens_map.json from the [verified SmolLM2-135M-Instruct revision](https://huggingface.co/HuggingFaceTB/SmolLM2-135M-Instruct/tree/12fd25f77366fa6b3b4b768ec3050bf629380bac) into the same directory. Set `AIKERNEL_LOCAL_LLM_MODEL_PATH` to the model.safetensors file and invoke `chat.local`. The Kernel reads the model dimensions and selects the Llama graph and ChatML tokenizer during registration. This revision runs on CPU with FP32 activations. English and Japanese 16-token sequences were compared against Transformers. The Japanese arithmetic example reproduced the reference's repeated, incorrect answer.
