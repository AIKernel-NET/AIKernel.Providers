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

## Reproduce the short-clip evaluation

Use a local read-only copy of the pinned snapshot and a fresh output directory. Set `DOTNET_ROOT` when .NET 11 uses a non-default location, and publish the private C# runtime bridge. The release host and the Python worker must see the same device ordinals.

```bash
provider=src/Video/AIKernel.Providers.Wan
tests=tests/Video/Wan.Integration
dotnet publish "$provider/Runtime/Wan.Runtime.csproj" -c Release -o "$WORK/bridge"
export AIKERNEL_WAN_BRIDGE="$WORK/bridge"
export PYTHONPATH="$PWD/$provider/engine${PYTHONPATH:+:$PYTHONPATH}"
"$PYTHON" "$tests/eval_clip.py" "$SNAPSHOT" "$WORK/evaluation" --reference
dotnet run -c Release --project "$tests/Wan.Accept.csproj" -- \
  "$SNAPSHOT" "$WORK/accepted" "$PYTHON" "$WORK/bridge" "$WORK/evaluation/start.png"
"$PYTHON" "$tests/compare_clips.py" "$WORK/accepted/results" "$WORK/evaluation"
```

`WORK`, `SNAPSHOT` and `PYTHON` are absolute paths chosen by the operator. Create `WORK` before running the commands. The independent oracle uses Diffusers 0.35.1, Transformers 4.57.6 and Accelerate 1.13.0, plus SentencePiece and ftfy for the text path. It runs upstream Wan components, using the same fixed shifted-Euler sigma schedule as the tested recipe. The production worker owns its text encoder, denoiser, autoencoder and sampler. For the optional raw-RGB comparison, run `eval_clip.py` once without `--reference` into the same fixture directory.

The comparator verifies SHA-256, device page-ins, H.264 metadata, requested dimensions and frame count. It compares replay hashes before and after video encoding. Across implementations it reports differences in 8-bit RGB after applying identical H.264 settings. It also reports raw error when a matching uncompressed product capture is available. Delivery-resolution visual quality requires a representative fixture and an agreed threshold.

## Rendering investigation on the RTX 3080 Ti

The three initial 192 × 128 samples failed visual review. The text-to-video lantern and runway were unrecognizable. The image-conditioned lantern retained elements of its starting image but deformed into a bright mass. Their hashes document replay of the same output.

The matched text fixtures use the same pinned snapshot, the lake-and-lantern prompt, CPU RNG seed 72121, guidance 5, an empty negative prompt and the same shifted Euler timesteps on each engine. The 192 × 128 fixture has 9 frames and 4 denoising steps at 8 fps. The 640 × 352 fixture has 17 frames and 20 steps at 24 fps. In the 1280 × 704 standard reference, upstream UniPC used 50 steps, the standard negative prompt and 121 frames at 24 fps. That reference used the unchanged upstream denoiser across the entire frame. Its FP32 VAE ran on overlapping spatial tiles after full-frame decoding exhausted the 12 GiB device. The standard reference shows a lit lantern on a blue lakeshore. The standard geometry exceeds the short-clip product activation limit.

| 8-bit raw RGB against the matched reference | Mean absolute error | Maximum |
| --- | ---: | ---: |
| 192 × 128, original | 5.0354 | 211 |
| 192 × 128, CFG / scheduler and input fixes | 5.5798 | 187 |
| 192 × 128, final UMT5 correction | 6.6047 | 205 |
| 640 × 352, final UMT5 correction | 1.5912 | 166 |

At 192 × 128 both engines produced a purple grid with no recognizable lantern. At 640 × 352 both rendered a lit lantern with a handle against a dark blue lakeshore. Motion was small in this 17-frame clip. Several sampling conditions changed together, so the comparison does not isolate the contribution of any one setting.

The final worker reproduces the upstream positive and unconditional BF16 context tensors exactly for these inputs. It uses the checkpoint's gelu_new operation ordering and masks padding across the full 512 positions. The sampler rounds CFG and the Euler update to the upstream dtype. Start images use Lanczos resizing, with the original FP32 first latent restored after denoising. Feeding exactly the same denoised latent into the two decoders gave a maximum 8-bit difference of 1 on both CPU and CUDA for the short fixture.

Use separate output directories to preserve earlier recipes. To check the sampler without a model or GPU, use the environment and PYTHONPATH from the reproduction instructions and run:

```bash
"$PYTHON" "$tests/test_recipe.py" -v
```

The final GPU runs used the 8 GiB process budget and the private .NET virtual-memory pager. Device page-ins were 24,410 (short fixture) and 102,170 (medium fixture).

The final .NET Provider also generated a clip with the registered start image, seed 72121 and the 4-step fixture. The mean RGB difference between the H.264-decoded product and reference was 10.3680, compared with 12.2146 for the original worker. The first frame retained the orange circle on its blue background. Subsequent frames diverged into a coarse multicolored shape on both engines. The Provider receipt matched the input and output SHA-256 hashes and recorded 24,557 device page-ins.
