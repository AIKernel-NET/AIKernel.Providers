# AIKernel.Providers Release Notes

[日本語](RELEASE_NOTES-ja.md)

## 0.3.1

Distributed, Flux, Flux.Cuda, and Image were finalized before the 0.3.0 integration wave. Flux, Flux.Cuda, and Image require the independently finalized AIKernel.Contracts.Images 0.3.1. These versions record the earlier release set.

## 0.3.0

- In **Standard**, `FileSystemProviderBase.OpenSessionAsync(IVfsCredentials)` now returns `Task<IVfsSessionHandle>`. Rebuild callers or derived providers compiled against the old signature. Check the handle for the read or write capability needed by the operation.
- **DocumentSearch** supports Markdown and text with keyword, vector, and graph retrieval with publication scopes, citations, excerpts, and reranking scores.
- **Embedding, Reranker, and Stt** use the shared request contracts for CPU text vectors, ranking, and WAV transcription.
- **LocalLlm** uses registered AIKernel.Kernel models. Use the [LocalLlm instructions](src/Llm/LocalLlmProvider/docs/README.md) for setup.

## 0.1.4

The optional distributed application provider hosts authenticated HTTP and MCP Streamable HTTP and manages multiple server profiles. The sample saves a note over MCP and reads its ID over HTTP. [Run the sample and tests](samples/DistributedApplication/README.en.md). See the [installation guide](https://aikernel.net/docs/operations/PACKAGE_INSTALLATION_GUIDE/) for separately published module versions.

## 0.1.3

- Align the official Provider packages with AIKernel.NET, Core, and Control 0.1.3. Keep endpoint, driver, and optional native-runtime concerns outside Core.
- Include the Compute provider in `aikernel-providers` bundle verification: check that the matching DLL is loaded and that the provider can be registered. Native CUDA execution remains an opt-in capability.

## 0.1.2

**June 16th, 2026 - Provider substrate package line.**

AIKernel.Providers 0.1.2 publishes the provider substrate and runtime-configurable provider family aligned with AIKernel.NET and AIKernel.Core 0.1.2.

- Publish provider substrate, standard, audio, compute, perception, council, chat, local LLM, Microsoft AI, CUDA descriptor, and dynamic pipeline packages.
- Keep Providers as capability adapters rather than SDK wrappers.
- Preserve deterministic router and manifest behavior.
- Publish synchronized Python wrapper materials through the 0.1.2 release flow.
