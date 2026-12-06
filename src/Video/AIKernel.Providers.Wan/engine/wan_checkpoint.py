"""Pinned safetensors storage. Keep verified file handles for the full run."""
import hashlib
import json
import math
import mmap
import os
import tempfile
import sys
from pathlib import Path
import struct

import torch


class Checkpoint:
    def __init__(self, root, profile, device, dtype):
        self.files = {}
        self.tensor_index = {}
        self.descriptors = {}
        self.arena = None
        self.swap = None
        self.metadata = {}
        self.device = device
        self.dtype = dtype
        self.transferred_bytes = 0
        self.peak_group_bytes = 0
        self.root = Path(root).resolve(strict=True)
        try:
            for entry in profile["files"]:
                name = entry["path"]
                path = (self.root / name).resolve(strict=True)
                if not path.is_relative_to(self.root):
                    raise ValueError("Snapshot file escapes registered root")
                with path.open("rb") as f:
                    if os.fstat(f.fileno()).st_size != entry["bytes"] or hashlib.file_digest(f, "sha256").hexdigest() != entry["sha256"]:
                        raise ValueError(f"Checkpoint verification failed for {name}")
                    if name.endswith(".safetensors"):
                        self.descriptors[name] = os.dup(f.fileno())
                        self._index(name, mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_COPY))
                    else:
                        f.seek(0)
                        self.metadata[name] = f.read()
            from bridge_load import load_pages_api
            WanWeightPages=load_pages_api()
            from System import Array, String
            self.swap = tempfile.TemporaryDirectory(prefix="wan-pages-",dir=os.environ.get("AIKERNEL_WAN_SWAP"))
            torch.empty(1,device=device)
            self.shard_indexes = {name:i for i,name in enumerate(self.descriptors)}
            files = Array[String]([f"/proc/self/fd/{fd}" for fd in self.descriptors.values()])
            self.arena = WanWeightPages(files,self.swap.name,torch.cuda.current_device(),16,32)
        except BaseException:
            self.close()
            raise

    def _index(self, name, mapping):
        self.files[name] = mapping
        size = struct.unpack_from("<Q", mapping)[0]
        if size > 64 << 20 or 8 + size > len(mapping):
            raise ValueError("Invalid tensor header")
        component = name.split("/")[0]
        data = json.loads(mapping[8:8+size])
        for key, item in data.items():
            if key == "__metadata__":
                continue
            start, end = item["data_offsets"]
            dtype = {"F32":torch.float32, "BF16":torch.bfloat16, "F16":torch.float16}[item["dtype"]]
            shape = tuple(item["shape"])
            if not (0 <= start <= end <= len(mapping)-8-size) or end-start != dtype.itemsize * math.prod(shape):
                raise ValueError(f"Invalid tensor range for {key}")
            ident = (component, key)
            if ident in self.tensor_index:
                raise ValueError(f"Duplicate tensor {key}")
            self.tensor_index[ident] = (name, 8+size+start, shape, dtype)

    def get(self, component, name, dtype=None):
        file, offset, shape, raw_type = self.tensor_index[(component,name)]
        return self._read(file, offset, shape, raw_type, dtype or self.dtype)

    def _read(self, file, offset, shape, raw_type, target_type):
        raw = torch.empty(shape, dtype=raw_type, device=self.device)
        size = raw.numel() * raw.element_size()
        self.arena.Copy(self.shard_indexes[file], offset, size, raw.data_ptr())
        self.transferred_bytes += size
        return raw.to(target_type)

    def embedding(self, ids):
        file, offset, (count, width), dtype = self.tensor_index[("text_encoder","shared.weight")]
        if not ids or min(ids) < 0 or max(ids) >= count:
            raise ValueError("Invalid embedding row")
        return torch.stack([self._read(file, offset + row*width*dtype.itemsize, (width,), dtype, self.dtype)
                            for row in ids]).unsqueeze(0)

    def group(self, component, prefix):
        weights = {}
        for comp, name in self.tensor_index:
            if comp != component or not name.startswith(prefix) or (not prefix and name.startswith("blocks.")):
                continue
            use_fp32 = "time_embedder." in name or "scale_shift_table" in name or ".norm2." in name
            weights[name[len(prefix):]] = self.get(comp, name, torch.float32 if use_fp32 else self.dtype)
        self.peak_group_bytes = max(self.peak_group_bytes, sum(t.numel()*t.element_size() for t in weights.values()))
        return weights

    def close(self):
        if self.arena is not None:
            self.arena.Dispose()
            self.arena = None
        if self.swap is not None:
            self.swap.cleanup()
        for fd in self.descriptors.values():
            os.close(fd)
        self.descriptors.clear()
        for f in self.files.values():
            f.close()
        self.files.clear()
