"""UMT5 encoder for the TI2V text-conditioning path."""
import html
import math

import ftfy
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
    clean = html.unescape(html.unescape(ftfy.fix_text(text)))
    ids = tokenizer.encode(" ".join(clean.split())).ids
    if len(ids) > 512:
        raise ValueError("Prompt exceeds the 512-token model limit")
    component = "text_encoder"
    # Gather the supplied rows before transfer, avoiding a 2 GiB vocabulary upload.
    x = checkpoint.embedding(ids)
    # Use the padded sequence length for the BF16 matrix operations, as in UMT5.
    length = 512
    if len(ids) < length:
        padding = checkpoint.embedding([0]).expand(1, length-len(ids), -1)
        x = torch.cat([x, padding], dim=1)
    masked = torch.arange(length, device=checkpoint.device) >= len(ids)
    relative = buckets(length, checkpoint.device)
    for index in range(24):
        w = checkpoint.group(component, f"encoder.block.{index}.")
        y = rms(x, w["layer.0.layer_norm.weight"])
        prefix = "layer.0.SelfAttention."
        def project(kind):
            return F.linear(y, w[prefix + kind + ".weight"]).unflatten(-1, (64, 64)).transpose(1, 2)
        q, k, v = (project(kind) for kind in ("q", "k", "v"))
        bias = w[prefix + "relative_attention_bias.weight"][relative].permute(2, 0, 1)
        scores = (q @ k.transpose(-1, -2)) + bias
        scores = scores.masked_fill(masked[None, None, None, :], torch.finfo(x.dtype).min)
        probs = scores.float().softmax(-1).to(x.dtype)
        attended = (probs @ v).transpose(1, 2).flatten(2)
        x = x + F.linear(attended, w[prefix + "o.weight"])
        y = rms(x, w["layer.1.layer_norm.weight"])
        p = "layer.1.DenseReluDense."
        a = F.linear(y, w[p+"wi_0.weight"])
        # The registered UMT5 uses gelu_new with BF16 rounding at each operation.
        gated = 0.5*a*(1.0+torch.tanh(math.sqrt(2.0/math.pi)*(a+0.044715*torch.pow(a, 3.0))))
        y = gated * F.linear(y, w[p+"wi_1.weight"])
        x = x + F.linear(y, w[p+"wo.weight"])
        del w
    x = rms(x, checkpoint.get(component, "encoder.final_layer_norm.weight"))
    return x.masked_fill(masked[None, :, None], 0)
