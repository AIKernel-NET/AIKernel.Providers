import os,sys
from pathlib import Path
import torch
from bridge_load import load_pages_api
WanWeightPages=load_pages_api()
from System import Array,String
import tempfile
with tempfile.TemporaryDirectory() as work:
    p=Path(work)/"sample.bin"; p.write_bytes(bytes(range(256))*32768)
    result=torch.empty(73,device="cuda:0",dtype=torch.uint8)
    arena=WanWeightPages(Array[String]([str(p)]),work,0,1,1)
    try:
        arena.Copy(0,(4<<20)-7,result.numel(),result.data_ptr())
        assert bytes(result.cpu().numpy())==p.read_bytes()[(4<<20)-7:(4<<20)+66]
        assert arena.PageIns>=2 and arena.BackingReads>=2
        print("PASS two-page GPU copy",arena.PageIns,arena.BackingReads)
    finally:
        arena.Dispose()
