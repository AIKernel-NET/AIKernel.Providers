"""UMT5 encoder for the TI2V text-conditioning path."""
import math
import torch
import torch.nn.functional as F
from tokenizers import Tokenizer


def buckets(length, device):
    positions = torch.arange(length, device=device)
    distances = positions[None, :] - positions[:, None]
    absolute = distances.abs()
    logarithmic = (8 + 8 * (absolute.float().clamp(min=8) / 8).log() / math.log(16)).long().clamp(max=15)
    return torch.where(absolute < 8, absolute, logarithmic) + (distances > 0).long() * 16


def rms(x, scale):
    return (x.float() * torch.rsqrt(x.float().square().mean(-1, keepdim=True) + 1e-6)).to(scale.dtype) * scale


def encode(text, checkpoint):
    tokenizer = Tokenizer.from_str(checkpoint.metadata["tokenizer/tokenizer.json"].decode())
    tokenizer.no_padding()
    tokenizer.no_truncation()
    ids = tokenizer.encode(" ".join(text.split())).ids
    if len(ids) > 512:
        raise ValueError("Prompt exceeds the 512-token model limit")
    component = "text_encoder"
    # Gather the supplied rows before transfer, avoiding a 2 GiB vocabulary upload.
    x = checkpoint.embedding(ids)
    relative = buckets(len(ids), checkpoint.device)
    for index in range(24):
        w = checkpoint.group(component, f"encoder.block.{index}.")
        y = rms(x, w["layer.0.layer_norm.weight"])
        prefix = "layer.0.SelfAttention."
        def project(kind):
            return F.linear(y, w[prefix + kind + ".weight"]).unflatten(-1, (64, 64)).transpose(1, 2)
        q, k, v = (project(kind) for kind in ("q", "k", "v"))
        bias = w[prefix + "relative_attention_bias.weight"][relative].permute(2, 0, 1)
        probs = ((q @ k.transpose(-1, -2)) + bias).float().softmax(-1).to(x.dtype)
        attended = (probs @ v).transpose(1, 2).flatten(2)
        x = x + F.linear(attended, w[prefix + "o.weight"])
        y = rms(x, w["layer.1.layer_norm.weight"])
        p = "layer.1.DenseReluDense."
        y = F.gelu(F.linear(y, w[p+"wi_0.weight"]), approximate="tanh") * F.linear(y, w[p+"wi_1.weight"])
        x = x + F.linear(y, w[p+"wo.weight"])
        del w
    x = rms(x, checkpoint.get(component, "encoder.final_layer_norm.weight"))
    return F.pad(x, (0, 0, 0, 512-len(ids)))
