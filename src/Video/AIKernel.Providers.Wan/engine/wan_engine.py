"""Local TI2V-5B inference. Caller supplies an activated, hash-pinned checkpoint."""
import hashlib
import json
import math
import os
from pathlib import Path
import subprocess
import tempfile
import time

import imageio_ffmpeg
import numpy as np
import torch
from PIL import Image

from wan_checkpoint import Checkpoint
from wan_dit import predict
from wan_text import encode
from wan_vae import VideoAutoencoder


PROFILE_HASH = "de8a8013c82d28d95af96e11df68dd86970e1ab185abb1d9f43115a98174df58"


def read_profile():
    body = Path(__file__).with_name("wan-ti2v-5b.json").read_bytes()
    if hashlib.sha256(body).hexdigest() != PROFILE_HASH:
        raise ValueError("Unexpected Wan model profile")
    return json.loads(body)


def check_request(req):
    if req.get("endFrame") is not None:
        raise ValueError("The registered TI2V-5B model accepts a start image only")
    for name,lo,hi in (("width",32,1280),("height",32,1280),("frames",5,121),("steps",1,64),
                       ("fps",1,60),("seed",0,(1<<63)-1)):
        if type(req.get(name)) is not int or not lo <= req[name] <= hi:
            raise ValueError(f"Invalid {name}")
    if req["width"]%32 or req["height"]%32 or (req["frames"]-1)%4:
        raise ValueError("Dimensions must be multiples of 32 and frame count must be 4k+1")
    if not isinstance(req.get("prompt"),str) or not req["prompt"].strip() or len(req["prompt"]) > 8192:
        raise ValueError("Invalid prompt")
    # Short-clip profile bounds activations independently of available weight pages.
    if req["width"]*req["height"]*req["frames"] > 832*480*17:
        raise ValueError("Clip exceeds the short-clip activation budget")


def load_image(path, width, height, device):
    with Image.open(path) as img:
        if img.format not in ("PNG","JPEG") or img.width*img.height > 16_777_216:
            raise ValueError("Unsupported start image")
        rgb = img.convert("RGB").resize((width,height),Image.Resampling.LANCZOS)
    return torch.from_numpy(np.array(rgb)).permute(2,0,1).unsqueeze(0).to(device,torch.float32)/127.5-1


@torch.inference_mode()
def generate(req, ck, start_image=None):
    check_request(req)
    width,height,frames = (req[k] for k in ("width","height","frames"))
    shape = (1,48,(frames+3)//4,height//16,width//16)
    rng = torch.Generator(device="cpu").manual_seed(req["seed"])
    x = torch.randn(shape,generator=rng,dtype=torch.float32).to(ck.device)
    context = torch.cat([encode(req["prompt"],ck),encode("",ck)])
    vae = VideoAutoencoder(ck)
    cfg = json.loads(ck.metadata["vae/config.json"])
    mean,std = (torch.tensor(cfg[key],device=ck.device).view(1,48,1,1,1) for key in ("latents_mean","latents_std"))
    first = None
    if req.get("startFrame"):
        img = start_image if start_image is not None else load_image(req["startFrame"],width,height,"cpu")
        img = img.to(ck.device)
        first = (vae.encode_image(img)-mean)/std
    # Fixed shifted flow-Euler recipe, including both end points. The same schedule
    # must be used when comparing against an independent implementation.
    sigmas = torch.linspace(1.,0.,req["steps"]+1,dtype=torch.float32)
    sigmas = 5*sigmas/(1+4*sigmas)
    for i,(current,following) in enumerate(zip(sigmas[:-1],sigmas[1:])):
        t = torch.full((1,shape[2]*height*width//1024),current.item()*1000, device=ck.device)
        model_input = x
        if first is not None:
            model_input = x.float().clone()
            model_input[:,:,:1] = first
            t[:,:height*width//1024] = 0
        pair = model_input.to(ck.dtype).expand(2,-1,-1,-1,-1)
        positive,negative = predict(pair,t.expand(2,-1),context,ck).chunk(2)
        flow = negative + 5. * (positive - negative)
        delta = (following - current).to(ck.device)
        x = (x.float() + delta * flow).to(flow.dtype)
    x = x.float()
    if first is not None:
        x[:,:,:1] = first
    decoded = vae.decode(x*std+mean)
    rgb = ((decoded[0].permute(1,2,3,0)+1)*127.5).round().byte().cpu().numpy()
    return rgb


def encode_mp4(pixels, fps, path):
    height,width = pixels.shape[1:3]
    command = [imageio_ffmpeg.get_ffmpeg_exe(),"-hide_banner","-loglevel","error","-nostdin","-n",
               "-f","rawvideo","-pix_fmt","rgb24","-s",f"{width}x{height}","-r",str(fps),"-i","pipe:0",
               "-an","-c:v","libx264","-threads","1","-pix_fmt","yuv420p","-movflags","+faststart",str(path)]
    subprocess.run(command,input=pixels.tobytes(),check=True)


def main():
    import sys
    req = json.load(sys.stdin)
    check_request(req)
    start_image = (load_image(req["startFrame"], req["width"], req["height"], "cpu")
                   if req.get("startFrame") else None)
    profile = read_profile()
    # A host must establish registration/placement before invoking the private worker.
    device = torch.device("cuda", req["deviceOrdinal"])
    torch.cuda.set_device(device)
    budget = req["deviceBudgetBytes"]
    free, total = torch.cuda.mem_get_info(device)
    # AIKernel pages and CUDA context allocations sit outside PyTorch's allocator.
    reserve = 32 * (4 << 20) + (256 << 20)
    if not reserve < budget <= free:
        raise ValueError("Selected CUDA device has insufficient available capacity")
    torch.cuda.set_per_process_memory_fraction((budget - reserve) / total, device)
    torch.cuda.reset_peak_memory_stats(device)
    start = time.monotonic()
    ck = Checkpoint(req["snapshot"], profile, device, torch.bfloat16)
    try:
        rgb = generate(req,ck,start_image)
        output = Path(req["output"])
        encode_mp4(rgb,req["fps"],output)
        with output.open("rb") as f:
            digest = hashlib.file_digest(f,"sha256").hexdigest()
        print(json.dumps(dict(modelId=profile["modelId"],revision=profile["revision"],license=profile["license"],
                              profileSha256=PROFILE_HASH,seed=req["seed"],recipe="wan22-flow-euler-shift5-cfg5-umt5-v3",
                              rawSha256=hashlib.sha256(rgb.tobytes()).hexdigest(),sha256=digest,
                              device=torch.cuda.get_device_name(device),deviceOrdinal=device.index,
                              peakCudaAllocatedBytes=torch.cuda.max_memory_allocated(device),
                              devicePageIns=ck.arena.PageIns,backingReads=ck.arena.BackingReads,checkpointTransferBytes=ck.transferred_bytes,largestWeightGroupBytes=ck.peak_group_bytes,
                              seconds=time.monotonic()-start)))
    finally:
        ck.close()


if __name__ == "__main__":
    main()
