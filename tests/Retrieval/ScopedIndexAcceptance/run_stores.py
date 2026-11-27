"""Run on local disposable CPU-only stores. Usage: python run_stores.py DOTNET ASSEMBLY [qdrant|neo4j|janus...]"""
import json
import subprocess
import sys
import time
import uuid
from urllib.request import urlopen, Request

images = {"qdrant": ("qdrant/qdrant:v1.19.0", 6333), "neo4j": ("neo4j:5.26", 7474),
          "janus": ("janusgraph/janusgraph:1.2.0", 8182)}
for kind in sys.argv[3:] or images:
    image, port = images[kind]
    name = "ak-scoped-" + uuid.uuid4().hex[:12]
    options = ["--pull=never","--rm","-d","--cpus=2","--memory=1800m","--name",name,"-p",f"127.0.0.1::{port}"]
    if kind == "neo4j":
        options.extend(["-e","NEO4J_AUTH=none","-e","NEO4J_server_memory_heap_max__size=512m"])
    if kind == "janus":
        options.extend(["-e", "JAVA_OPTIONS=-Xms256m -Xmx384m", "-e", "gremlinserver.threadPoolWorker=2",
                        "-e", "gremlinserver.gremlinPool=2",
                        "-e", "gremlinserver.channelizer=org.apache.tinkerpop.gremlin.server.channel.WsAndHttpChannelizer", "-e", "janusgraph.storage.berkeleyje.cache-percentage=20",
                        "-e", "janusgraph.cache.db-cache=false", "-e", "JANUS_SERVER_TIMEOUT=90"])
    subprocess.run(["docker","run",*options,image], check=True, stdout=subprocess.DEVNULL)
    try:
        bindings = subprocess.check_output(["docker","port",name,str(port)+"/tcp"],text=True).strip()
        endpoint = "http://" + bindings + "/"
        for _ in range(120):
            try:
                req = Request(endpoint, data=b'{"gremlin":"1+1"}',headers={"Content-Type":"application/json"}) if kind=="janus" else endpoint
                with urlopen(req,timeout=2) as reply:
                    if reply.status==200: break
            except OSError: pass
            time.sleep(1)
        else:
            subprocess.run(["docker", "logs", "--tail", "20", name])
            raise RuntimeError(kind + " readiness timed out")
        subprocess.run([sys.argv[1],sys.argv[2],kind,endpoint],check=True,timeout=100)
    finally:
        subprocess.run(["docker","stop","-t","3",name],check=False,stdout=subprocess.DEVNULL)
