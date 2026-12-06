# Wan 2.2 model selection

| Model | Weight source | Conditioning | Decision |
| --- | --- | --- | --- |
| TI2V-5B | Wan-AI, Diffusers-format revision `b8fff7315c768468a5333511427288870b2e9635` | Text and optional start image, 48 input channels | Phase 1 on the explicitly selected CUDA GPU |
| Fun-5B-InP | Alibaba PAI, revision `d3e911d57ec9e44f1f06dc565387afbe8d28f25f` | Separate 100-input-channel image-conditioning transformer, 48 output channels | Phase 2 candidate for first and last frames |
| I2V-A14B | Wan-AI | Separate high-noise and low-noise experts | Later quality study |

TI2V registration pins 20 runtime files totaling 34,201,418,400 bytes. The source model card designates Apache-2.0. Its independent reference uses the upstream components with this evaluation's explicit scheduler, seed, prompt, resolution and frame count. This is a low-resolution, four-step compatibility fixture. Production visual quality requires a separate evaluation at delivery resolution.

The Fun-5B-InP repository lists Apache-2.0 for the model and links the license in its English README. Its transformer weighs 10,000,937,656 bytes, the VAE weighs 2,818,839,170 bytes, and the text encoder weighs 11,361,920,418 bytes. Include the license and applicable attribution notices, and identify modifications if the model is redistributed. The Provider ships no weights. The snapshot uses `.pth` as well as SafeTensors and requires a distinct pinned import and conditioning path. Reuse of the TI2V-5B registration would attest to different files.

Keeping both 5B snapshots simultaneously takes about 54.4 GiB before any caches, versus the 50 GiB evaluation allocation. Acquire a separate approved location or retire a verified snapshot after its results have been retained. For Wan-AI I2V-A14B revision `206a9ee1b7bfaaf8f7e4d81335650533490646a3`, each of the two six-shard experts occupies 57,155,715,776 bytes. The two experts, UMT5 and VAE total 126,180,961,850 bytes (117.52 GiB) before other files. A14B needs a separate storage and quality plan. The next shared-contract milestone owns the video Provider kind and CUDA-only placement capability.

[TI2V-5B snapshot](https://huggingface.co/Wan-AI/Wan2.2-TI2V-5B-Diffusers/tree/b8fff7315c768468a5333511427288870b2e9635) · [Fun-5B-InP snapshot](https://huggingface.co/alibaba-pai/Wan2.2-Fun-5B-InP/tree/d3e911d57ec9e44f1f06dc565387afbe8d28f25f) · [Fun-5B-InP configuration](https://huggingface.co/alibaba-pai/Wan2.2-Fun-5B-InP/blob/d3e911d57ec9e44f1f06dc565387afbe8d28f25f/config.json) · [A14B model card](https://huggingface.co/Wan-AI/Wan2.2-I2V-A14B) · [Apache License 2.0 §4](https://www.apache.org/licenses/LICENSE-2.0)
