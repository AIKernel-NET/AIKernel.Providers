"""Wan 2.2 VAE for short clips. The causal prefix is retained along the time axis."""
import torch
import torch.nn.functional as F


class VideoAutoencoder:
    def __init__(self, checkpoint):
        self.checkpoint = checkpoint

    def conv(self, x, name, stride=(1,1,1), causal=True):
        weight = self.checkpoint.get("vae", name+".weight", torch.float32)
        bias = self.checkpoint.get("vae", name+".bias", torch.float32)
        kt, kh, kw = weight.shape[2:]
        if causal:
            x = F.pad(x, (kw//2,kw//2,kh//2,kh//2,kt-1,0))
        return F.conv3d(x, weight, bias, stride=stride)

    def spatial(self, x, name, up):
        n,c,t,h,w = x.shape
        x = x.transpose(1,2).reshape(n*t,c,h,w)
        weight = self.checkpoint.get("vae", name+".weight", torch.float32)
        bias = self.checkpoint.get("vae", name+".bias", torch.float32)
        if up:
            x = F.conv2d(F.interpolate(x, scale_factor=2, mode="nearest-exact"),weight,bias,padding=1)
        else:
            x = F.conv2d(F.pad(x,(0,1,0,1)),weight,bias,stride=2)
        return x.unflatten(0,(n,t)).transpose(1,2)

    def norm(self, x, name):
        gamma = self.checkpoint.get("vae", name+".gamma", torch.float32)
        return F.normalize(x,dim=1) * x.shape[1]**0.5 * gamma

    def resnet(self, x, name):
        shortcut = x
        if ("vae",name+".conv_shortcut.weight") in self.checkpoint.tensor_index:
            shortcut = self.conv(x,name+".conv_shortcut")
        y = self.conv(F.silu(self.norm(x,name+".norm1")),name+".conv1")
        return shortcut + self.conv(F.silu(self.norm(y,name+".norm2")),name+".conv2")

    def mid(self, x, prefix):
        x = self.resnet(x,prefix+".resnets.0")
        a = prefix+".attentions.0"
        n,c,t,h,w = x.shape
        y = self.norm(x.transpose(1,2).reshape(n*t,c,h,w),a+".norm")
        def conv2(value, name):
            return F.conv2d(value,self.checkpoint.get("vae",name+".weight", torch.float32),
                            self.checkpoint.get("vae",name+".bias", torch.float32))
        q,k,v = (part.flatten(2).transpose(1,2).unsqueeze(1) for part in conv2(y,a+".to_qkv").chunk(3,1))
        y = F.scaled_dot_product_attention(q,k,v).squeeze(1).transpose(1,2).reshape(n*t,c,h,w)
        return self.resnet(x+conv2(y,a+".proj").unflatten(0,(n,t)).transpose(1,2),prefix+".resnets.1")

    def encode_image(self, image):
        n,c,h,w = image.shape
        x = image.reshape(n,c,h//2,2,w//2,2).permute(0,1,5,3,2,4).reshape(n,c*4,1,h//2,w//2)
        x = self.conv(x,"encoder.conv_in")
        for i in range(4):
            p = f"encoder.down_blocks.{i}"
            skip = x
            for j in range(2):
                x = self.resnet(x,f"{p}.resnets.{j}")
            s = 2 if i < 3 else 1
            t = 2 if i in (1,2) else 1
            if s == 2:
                x = self.spatial(x,p+".downsampler.resample.1",False)
            n,c,_,h,w = skip.shape
            skip = F.pad(skip,(0,0,0,0,t-1,0)).reshape(n,c,t,h//s,s,w//s,s)
            skip = skip.permute(0,1,2,4,6,3,5).reshape(n,x.shape[1],-1,1,h//s,w//s).mean(2)
            x = x + skip
        x = self.mid(x,"encoder.mid_block")
        x = self.conv(F.silu(self.norm(x,"encoder.norm_out")),"encoder.conv_out")
        return self.conv(x,"quant_conv").chunk(2,1)[0]

    def decode(self, latent):
        x = self.conv(self.conv(latent.float(),"post_quant_conv"),"decoder.conv_in")
        x = self.mid(x,"decoder.mid_block")
        for i in range(4):
            p = f"decoder.up_blocks.{i}"
            skip = x
            for j in range(3):
                x = self.resnet(x,f"{p}.resnets.{j}")
            if i == 3:
                continue
            n,c,t,h,w = x.shape
            factor = 2 if i < 2 else 1
            if factor == 2 and t > 1:
                # The first temporal sample bypasses this convolution in the released VAE.
                tail = self.conv(x[:,:,1:],p+".upsampler.time_conv")
                tail = tail.view(n,2,c,t-1,h,w).permute(0,2,3,1,4,5).reshape(n,c,2*(t-1),h,w)
                x = torch.cat((x[:,:,:1],tail),dim=2)
            x = self.spatial(x,p+".upsampler.resample.1",True)
            r = c*factor*4//skip.shape[1]
            skip = skip.repeat_interleave(r,dim=1).reshape(n,c,factor,2,2,t,h,w)
            skip = skip.permute(0,1,5,2,6,3,7,4).reshape(n,c,t*factor,h*2,w*2)
            x = x + skip[:,:,factor-1:]
        x = self.conv(F.silu(self.norm(x,"decoder.norm_out")),"decoder.conv_out")
        n,_,t,h,w = x.shape
        return x.reshape(n,3,2,2,t,h,w).permute(0,1,4,5,3,6,2).reshape(n,3,t,h*2,w*2).clamp(-1,1)
