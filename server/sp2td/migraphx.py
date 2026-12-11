"""The detail network (decoder_model, fp16, 512 px) on AMD's MIGraphX instead of DirectML. Optional (`--migraphx`), AMD RDNA 3+.

MIGraphX reaches Windows inside the AMDGPU execution provider of Windows ML (Windows 11 24H2 or newer), as a plugin for
ONNX Runtime 1.24+. `setup.ps1 -Migraphx install` puts Microsoft's ONNX Runtime 1.30 in .cache/winml (the .venv is not touched),
asks Windows for the provider and compiles the network once (~10 min of CPU). That ONNX Runtime also has DirectML, with
bit-identical results, so the other networks keep running there.

Measured on an RX 7600, per call: decoder 117 -> 79 ms, base network 33 -> 37-40 ms (slower: it stays on DirectML). The ground
moves by 2-5 cm (median; 25 cm at p99), but a narrow river may take another course (up to ~50 m of height there), so blocks made
with and without it can meet in a step where a river crosses their edge: best switched before a world is made. int8 is slower than fp16 on MIGraphX too.

The server never compiles: without a finished compilation for this very provider version and model it uses DirectML.
BUG in MIGraphX 2.2611: a Softmax between two Einsum (the base network's attention) gives wrong numbers (50 % error); the same
maths written as Transpose + MatMul is right. The decoder has no attention.
"""
from __future__ import annotations

import json
import sys
import time
from pathlib import Path

SERVER_ROOT = Path(__file__).resolve().parent.parent
SITE = SERVER_ROOT / ".cache" / "winml"
CACHE = SERVER_ROOT / ".cache" / "onnx" / "migraphx"
READY = CACHE / "ready.json"
EP = "AMDGPUExecutionProvider"
DIMS = {"batch": 1, "height": 512, "width": 512}
_library = None  # registered once per process


def use_site() -> bool:
    """Puts the newer ONNX Runtime ahead of the .venv's. Before anything imports onnxruntime."""
    if not (SITE / "onnxruntime").is_dir():
        return False
    if str(SITE) not in sys.path:
        sys.path.insert(0, str(SITE))
    return True


def _register(install: bool) -> str:
    global _library
    if _library is not None:
        return _library
    import onnxruntime as ort
    from windowsml import EpCatalog

    with EpCatalog() as catalog:
        ep = next((e for e in catalog.find_all_providers() if e.name == EP), None)
        if ep is None:
            raise RuntimeError("Windows offers no AMD provider here (needs Windows 11 24H2 or newer and an AMD GPU)")
        if not install and ep.ready_state.name.replace("_", "").lower() == "notpresent":
            raise RuntimeError("the AMD provider is not installed; run setup.ps1 -Migraphx install")
        ep.ensure_ready()
        path = str(ep.library_path)
        ort.register_execution_provider_library(EP, path)
    _library = path
    return path


def _stamp(model: Path, library: str) -> dict:
    s = model.stat()
    return {"library": library, "model": model.name, "size": s.st_size, "mtime": int(s.st_mtime), "dims": DIMS}


def _session(model: Path):
    import onnxruntime as ort

    devices = [d for d in ort.get_ep_devices() if d.ep_name == EP]
    if not devices:
        raise RuntimeError("the AMD provider found no GPU it supports")
    so = ort.SessionOptions()
    so.log_severity_level = 3
    so.intra_op_num_threads = 1
    so.add_session_config_entry("session.intra_op.allow_spinning", "0")
    for name, value in DIMS.items():
        so.add_free_dimension_override_by_name(name, value)
    so.add_provider_for_devices(devices[:1], {"profile": "migraphx", "cache_dir": CACHE.as_posix()})
    sess = ort.InferenceSession(str(model), so)
    if sess.get_providers()[0] != EP:
        raise RuntimeError(f"the AMD provider did not take the network (got {sess.get_providers()})")
    return sess


def session(model: Path):
    """The compiled network, or an error that says why not (the caller then uses DirectML)."""
    if str(SITE) not in sys.path or not (SITE / "onnxruntime").is_dir():
        raise RuntimeError("not installed; run setup.ps1 -Migraphx install")
    if not READY.exists():
        raise RuntimeError("the network is not compiled; run setup.ps1 -Migraphx install")
    library = _register(False)
    if json.loads(READY.read_text("utf-8")) != _stamp(model, library) or not any(CACHE.glob("*.mxr")):
        raise RuntimeError("compiled for another provider version or network; run setup.ps1 -Migraphx install again")
    return _session(model)


def prepare() -> None:
    """Installs AMD's provider through Windows, compiles the network and compares it with DirectML."""
    if not use_site():
        raise SystemExit("ONNX Runtime for Windows ML is not in .cache/winml; run setup.ps1 -Migraphx install")
    import numpy as np

    from . import backend_onnx

    model = backend_onnx.prepared_model("decoder_model", "fp16-export")
    library = _register(True)
    stamp = _stamp(model, library)
    CACHE.mkdir(parents=True, exist_ok=True)
    if READY.exists() and json.loads(READY.read_text("utf-8")) != stamp:  # made for another provider or network
        READY.unlink()
        for old in CACHE.glob("*.mxr"):
            old.unlink()
    if not any(CACHE.glob("*.mxr")):
        print("MIGraphX: compiling the detail network, once (about 10 minutes, most CPU cores busy)", flush=True)
    t = time.perf_counter()
    net = _session(model)
    rng = np.random.default_rng(0)
    feeds = {}
    for i in net.get_inputs():
        shape = [DIMS.get(d, d) for d in i.shape]
        feeds[i.name] = rng.normal(0, 1, shape).astype(np.float32) if len(shape) > 1 else np.full(shape, 1.5645465, np.float32)
    out = net.run(None, feeds)[0]
    ref = backend_onnx.make_session(model, "dml", DIMS).run(None, feeds)[0]
    error = float(np.sqrt(((out - ref) ** 2).mean() / (ref ** 2).mean()))
    if not error < 0.05:
        raise SystemExit(f"MIGraphX gives other numbers than DirectML (relative error {error:.3f}): not used")
    if not any(CACHE.glob("*.mxr")):
        raise SystemExit("MIGraphX saved no compiled network: not used")
    READY.write_text(json.dumps(stamp, indent=1), "utf-8")
    print(f"MIGraphX: ready in {time.perf_counter() - t:.0f} s, relative difference from DirectML {error:.4f}")
