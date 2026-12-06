"""TI2V-5B denoiser operating on one checkpoint group at a time."""
import math

import torch
import torch.nn.functional as F


def linear(x, tensors, name):
    return F.linear(x, tensors[name + ".weight"], tensors[name + ".bias"])


def positions(grid, head_width, device):
    spatial = 2 * (head_width // 6)
    widths = (head_width - spatial * 2, spatial, spatial)
    coordinates = torch.meshgrid(*(torch.arange(n, device=device) for n in grid), indexing="ij")
    phases = []
    for axis, width in zip(coordinates, widths):
        powers = torch.arange(0, width, 2, dtype=torch.float64, device=device) / width
        phases.append(axis.reshape(-1, 1) * torch.pow(10000., -powers))
    angles = torch.cat(phases, dim=-1)[None, :, None, :]
    return angles.cos().float(), angles.sin().float()


def rotate(x, angles):
    even, odd = x.unflatten(-1, (-1, 2)).unbind(-1)
    cos, sin = angles
    return torch.stack((even * cos - odd * sin, odd * cos + even * sin), dim=-1).flatten(-2).to(x.dtype)


def attention(query, context, w, name, heads, angles=None):
    def project(x, kind):
        y = linear(x, w, name + ".to_" + kind)
        if kind != "v":
            y = F.rms_norm(y, (y.shape[-1],), w[name + ".norm_" + kind + ".weight"], 1e-6)
        return y.unflatten(-1, (heads, -1))
    q = project(query, "q")
    k = project(context, "k")
    v = project(context, "v")
    if angles is not None:
        q, k = rotate(q, angles), rotate(k, angles)
    y = F.scaled_dot_product_attention(q.transpose(1, 2), k.transpose(1, 2), v.transpose(1, 2))
    return linear(y.transpose(1, 2).flatten(-2), w, name + ".to_out.0")


def norm(x):
    return F.layer_norm(x.float(), (x.shape[-1],), eps=1e-6)


def block(x, context, modulation, w, heads, angles):
    shift, scale, gate, ff_shift, ff_scale, ff_gate = (modulation + w["scale_shift_table"].float()).unbind(-2)
    y = (norm(x) * (1 + scale) + shift).to(x.dtype)
    x = (x.float() + gate * attention(y, y, w, "attn1", heads, angles).float()).to(x.dtype)
    y = F.layer_norm(x.float(), (x.shape[-1],), w["norm2.weight"].float(), w["norm2.bias"].float(), 1e-6)
    x = x + attention(y.to(x.dtype), context, w, "attn2", heads)
    y = (norm(x) * (1 + ff_scale) + ff_shift).to(x.dtype)
    y = F.gelu(linear(y, w, "ffn.net.0.proj"), approximate="tanh")
    return (x.float() + ff_gate * linear(y, w, "ffn.net.2").float()).to(x.dtype)


def predict(latent, timesteps, prompt, checkpoint):
    """latent [N,48,T,H,W], timesteps [N,1 or tokens], prompt [N,512,4096]."""
    w = checkpoint.group("transformer", "")
    x = F.conv3d(latent, w["patch_embedding.weight"], w["patch_embedding.bias"], stride=(1, 2, 2))
    batch, width, frames, rows, cols = x.shape
    x = x.flatten(2).transpose(1, 2)
    phase = torch.arange(128, device=x.device, dtype=torch.float32) * (-math.log(10000.) / 128)
    phase = timesteps.float().unsqueeze(-1) * phase.exp()
    t = torch.cat((phase.cos(), phase.sin()), dim=-1)
    p = "condition_embedder."
    # Model configuration retains the timestep MLP in FP32.
    for i, name in enumerate(("time_embedder.linear_1","time_embedder.linear_2")):
        t = linear(t.to(w[p+name+".weight"].dtype), w, p+name)
        if i == 0:
            t = F.silu(t)
    t = t.to(x.dtype)
    modulation = linear(F.silu(t), w, p+"time_proj").float().unflatten(-1, (6, width))
    ctx = F.gelu(linear(prompt, w, p+"text_embedder.linear_1"), approximate="tanh")
    ctx = linear(ctx, w, p+"text_embedder.linear_2")
    angles = positions((frames, rows, cols), 128, x.device)
    del w
    for layer in range(30):
        weights = checkpoint.group("transformer", f"blocks.{layer}.")
        x = block(x, ctx, modulation, weights, 24, angles)
        del weights
    w = checkpoint.group("transformer", "")
    shift, scale = (t.float().unsqueeze(-2) + w["scale_shift_table"].float()).unbind(-2)
    x = linear((norm(x) * (1 + scale) + shift).to(x.dtype), w, "proj_out")
    return x.reshape(batch, frames, rows, cols, 2, 2, 48).permute(0,6,1,2,4,3,5).reshape_as(latent)
