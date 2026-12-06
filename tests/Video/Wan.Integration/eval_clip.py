import argparse
import gc
import hashlib
import json
from pathlib import Path
import time
import numpy as np
import torch
from PIL import Image
from wan_checkpoint import Checkpoint
from wan_engine import generate, read_profile, encode_mp4, load_image
from wan_text import encode
from wan_vae import VideoAutoencoder

def main():
    ap=argparse.ArgumentParser()
    ap.add_argument("root",type=Path)
    ap.add_argument("output",type=Path)
    ap.add_argument("--reference",action="store_true")
    args=ap.parse_args()
    out=args.output
    out.mkdir(exist_ok=True)
    prompt="A warm paper lantern sways slowly over a dark blue lake."
    req=dict(prompt=prompt,width=192,height=128,frames=9,steps=4,fps=8,seed=72121)
    start=out/"start.png"
    if not start.exists():
        yy,xx=np.mgrid[:128,:192]; img=np.zeros((128,192,3),dtype=np.uint8)
        img[:]=(18,44,78); img[70:]=(16,54,97); img[(xx-94)**2+(yy-49)**2<20**2]=(233,157,48)
        Image.fromarray(img).save(start)
    if args.reference:
        from diffusers import WanPipeline, WanImageToVideoPipeline, FlowMatchEulerDiscreteScheduler
        from diffusers import AutoencoderKLWan
        from accelerate import cpu_offload
        from transformers import T5TokenizerFast, UMT5EncoderModel
        from types import SimpleNamespace

        class MatchingEuler(FlowMatchEulerDiscreteScheduler):
            def set_timesteps(self, num_inference_steps, device=None):
                unshifted = np.linspace(1., 0., num_inference_steps + 1)[:-1].tolist()
                super().set_timesteps(num_inference_steps, device=device, sigmas=unshifted)
        # Encode using the upstream pipeline helper. Release UMT5 before loading the
        # denoiser so the independent oracle also fits the host's physical memory.
        encoder = UMT5EncoderModel.from_pretrained(str(args.root / "text_encoder"),
            torch_dtype=torch.bfloat16, local_files_only=True)
        cpu_offload(encoder, execution_device=torch.device("cuda"))
        parts = SimpleNamespace(text_encoder=encoder, tokenizer=T5TokenizerFast.from_pretrained(
            str(args.root / "tokenizer"), local_files_only=True))
        with torch.inference_mode():
            contexts = [WanPipeline._get_t5_prompt_embeds(parts, t, max_sequence_length=512,
                device=torch.device("cuda"), dtype=torch.bfloat16) for t in (prompt, "")]
        del parts, encoder
        gc.collect()
        torch.cuda.empty_cache()
        for mode in ("text","image"):
            cls=WanPipeline if mode=="text" else WanImageToVideoPipeline
            common=dict(torch_dtype=torch.bfloat16,local_files_only=True,text_encoder=None,
                        vae=AutoencoderKLWan.from_pretrained(str(args.root),subfolder="vae",
                                                             torch_dtype=torch.float32,local_files_only=True))
            if mode=="image":
                common.update(image_encoder=None,image_processor=None,expand_timesteps=True)
            pipe=cls.from_pretrained(str(args.root),**common)
            pipe.scheduler=MatchingEuler(num_train_timesteps=1000,shift=5.)
            pipe.enable_sequential_cpu_offload(device="cuda")
            opts=dict(prompt_embeds=contexts[0],negative_prompt_embeds=contexts[1],height=128,width=192,num_frames=9,num_inference_steps=4,
                      guidance_scale=5.,generator=torch.Generator("cpu").manual_seed(req["seed"]),
                      output_type="np")
            if mode=="image": opts.update(image=Image.open(start).convert("RGB"))
            frames=(pipe(**opts).frames[0]*255.).round().clip(0,255).astype(np.uint8)
            np.save(out/(mode+"-reference.npy"),frames)
            print(mode, "reference", frames.shape, flush=True)
            del pipe, common
            gc.collect()
            torch.cuda.empty_cache()
        return
    torch.cuda.reset_peak_memory_stats()
    ck=Checkpoint(args.root,read_profile(),"cuda:0",torch.bfloat16)
    try:
        summary={}
        for mode in ("text","image"):
            opts=dict(req)
            if mode=="image": opts["startFrame"]=str(start)
            for i in range(2):
                before=time.monotonic()
                result=generate(opts,ck)
                key=f"{mode}-{i}"
                np.save(out/(key+".npy"),result)
                if i==0 and not (out/(key+".mp4")).exists():
                    encode_mp4(result,req["fps"],out/(key+".mp4"))
                summary[key]=dict(seconds=time.monotonic()-before,rawSha256=hashlib.sha256(result.tobytes()).hexdigest(),
                                  peakCudaBytes=torch.cuda.max_memory_allocated(),shape=result.shape,pageIns=ck.arena.PageIns,backingReads=ck.arena.BackingReads)
                print(key,summary[key],flush=True)
                (out/"engine-evidence.json").write_text(json.dumps(summary,indent=2))
    finally:
        ck.close()

if __name__=="__main__":
    main()
