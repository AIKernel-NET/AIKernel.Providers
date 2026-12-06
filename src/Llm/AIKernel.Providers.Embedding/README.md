
CPU is the default for E5. To require CUDA, set LocalEmbeddingSettings.CudaDeviceOrdinal to an authorized ordinal and provide a compatible CUDA-enabled ONNX Runtime. An unavailable or unsupported explicit placement fails model loading.
