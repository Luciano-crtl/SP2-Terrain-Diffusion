"""Writes requirements.lock.txt: the packages the generator needs, at the versions of server\\.venv, with the sha256 of their
Windows / Python 3.11 wheels on pypi.org. Run with server\\.venv\\Scripts\\python.exe -I installer\\make_lock.py"""
import concurrent.futures as cf
import importlib.metadata as md
import json
import re
import urllib.request
from pathlib import Path

from packaging.requirements import Requirement
from packaging.tags import sys_tags
from packaging.utils import parse_wheel_filename

ROOTS = ("torch torchvision ema-pytorch diffusers infinite-tensor numpy numba scipy scikit-image matplotlib h5py rasterio pyfastnoiselite "
         "pillow psutil onnxruntime-directml onnx safetensors tqdm click huggingface-hub").split()
TAGS = {t: i for i, t in enumerate(sys_tags())}
versions = {}


def visit(name):
    name = re.sub(r"[-_.]+", "-", name).lower()
    if name in versions:
        return
    try:
        dist = md.distribution(name)
    except md.PackageNotFoundError:
        raise SystemExit(f"{name} is needed but not in this environment")
    versions[name] = dist.version
    for r in map(Requirement, dist.requires or []):
        if r.marker is None or r.marker.evaluate({"extra": ""}):
            visit(r.name)


def line(name):
    with urllib.request.urlopen(f"https://pypi.org/pypi/{name}/{versions[name]}/json", timeout=60) as r:
        files = json.load(r)["urls"]
    fits = []
    for f in files:
        if f["packagetype"] == "bdist_wheel":
            rank = min((TAGS[t] for t in parse_wheel_filename(f["filename"])[3] if t in TAGS), default=None)
            if rank is not None:
                fits.append((rank, f["filename"], f["size"], f["digests"]["sha256"]))
    if not fits:
        raise SystemExit(f"{name} {versions[name]} has no wheel for this Python")
    _, _, size, sha = min(fits)
    return size, f"{name}=={versions[name]} --hash=sha256:{sha}"


for root in ROOTS:
    visit(root)
lines = list(cf.ThreadPoolExecutor(8).map(line, sorted(versions)))
Path(__file__).with_name("requirements.lock.txt").write_text("\n".join(t for _, t in lines) + "\n", newline="\n")
print(f"{len(lines)} packages, {sum(s for s, _ in lines) / 1e6:.0f} MB")
