import os,sys
from pathlib import Path
import pythonnet

def load_pages_api():
    runtime=Path(os.environ["AIKERNEL_WAN_BRIDGE"]).resolve(strict=True)
    if pythonnet.get_runtime_info() is None:
        pythonnet.load("coreclr",runtime_config=str(runtime/"AIKernel.Providers.Wan.Runtime.runtimeconfig.json"))
    import clr
    from System.Runtime.Loader import AssemblyLoadContext
    sys.path.insert(0,str(runtime))
    for name in ("AIKernel.Common","AIKernel.Core","AIKernel.Kernel","AIKernel.Providers.Wan.Runtime"):
        AssemblyLoadContext.Default.LoadFromAssemblyPath(str(runtime/(name+".dll")))
    clr.AddReference("AIKernel.Providers.Wan.Runtime")
    from AIKernel.Providers.Wan.Runtime import WanWeightPages
    return WanWeightPages
