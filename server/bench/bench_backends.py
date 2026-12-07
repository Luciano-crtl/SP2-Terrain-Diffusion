"""Benchmark the terrain backends on this PC and check that they agree.

    server\\.venv\\Scripts\\python.exe -I server\\bench\\bench_backends.py                 # default set, ~5 min
    server\\.venv\\Scripts\\python.exe -I server\\bench\\bench_backends.py --backends ort-dml,torch-dml
    server\\.venv\\Scripts\\python.exe -I server\\bench\\bench_backends.py --list

Each backend runs in its own Python process (torch-directml and onnxruntime-directml each bring a DirectML.dll, and
a fresh process makes "cold" mean cold). The worker loads the pipeline, then calls pipeline.get() on 512x512 px areas
(30 m/px = 15.4 km) in this order:

    cold        first area after load (includes DirectML shader compilation and the first coarse tiles)
    adjacent_e  the area east of it: coarse tiles and part of the latents are already cached
    adjacent_s  the area south of the first one
    far         an area 1500 km away: new coarse tiles, but the GPU is warm

and records, per area, the time of every coarse tile (20 diffusion steps), latent batch (one step for up to 4
64x64 latent tiles) and decoder tile (512x512 px), and of every network call. Elevations are saved to bench/out
and compared with the reference backend (torch-dml fp32 with the DirectML fixes).

Results are merged into bench/bench_results.json, so backends can be (re)run one at a time.
"""
from __future__ import annotations

import argparse
import json
import os
import platform
import subprocess
import sys
import time
import traceback
from collections import defaultdict
from pathlib import Path

HERE = Path(__file__).resolve().parent
SERVER = HERE.parent
OUT = HERE / "out"
RESULTS = HERE / "bench_results.json"
if str(SERVER) not in sys.path:  # run with python -I, which does not add the script folder
    sys.path.insert(0, str(SERVER))

BACKENDS = {
    "torch-dml": dict(kind="torch", device="dml", gpu=True,
                      about="PyTorch 2.4.1 + torch-directml, fp32, with patch_for_dml (reference)"),
    "torch-dml-nopatch": dict(kind="torch", device="dml", dml_patch="resample-only", gpu=True, regions=["cold"],
                              about="torch-directml without the numerical DirectML fixes (only the resample fix, "
                                    "without which it does not run)"),
    "torch-dml-fp16": dict(kind="torch", device="dml", dtype="fp16", gpu=True,
                           about="torch-directml with the networks in fp16 (WorldPipeline dtype='fp16')"),
    "ort-dml": dict(kind="onnx", provider="dml", gpu=True,
                    about="ONNX Runtime 1.24 DirectML provider, official ONNX export, dynamic batch"),
    "ort-dml-fixed": dict(kind="onnx", provider="dml", fixed_shapes=True, gpu=True,
                          about="ONNX Runtime DirectML with fixed shapes (batch 1/4/1, decoder 512x512)"),
    "ort-cpu": dict(kind="onnx", provider="cpu", gpu=False,
                    about="ONNX Runtime CPU provider, official ONNX export"),
    "profile-high": dict(kind="profile", profile="high", gpu=True,
                         about="VRAM profile high: ORT DirectML, fixed shapes, folded fp32 weights, batch 4"),
    "profile-medium": dict(kind="profile", profile="medium", gpu=True,
                           about="VRAM profile medium: ORT DirectML, fixed shapes, folded fp32, batch 1"),
    "profile-low": dict(kind="profile", profile="low", gpu=True,
                        about="VRAM profile low: ORT DirectML, folded fp32, batch 2, 256 px decoder tiles"),
    "torch-cpu": dict(kind="torch", device="cpu", gpu=False,
                      about="PyTorch CPU (not in the default set: ~2.5 min per new area)"),
}
DEFAULT = ["torch-dml", "torch-dml-nopatch", "torch-dml-fp16", "ort-dml", "ort-dml-fixed", "ort-cpu"]
REFERENCE = "torch-dml"
REGION_ORDER = ["cold", "adjacent_e", "adjacent_s", "far"]
BASELINE = {"source": "RavenfieldMassBattle docs/MAPS.md and the P2 brief (torch-directml, measured before P2)",
            "load_s": 24.6, "cold_s": 12.4, "adjacent_s": 1.16}


def regions(i0: int, j0: int, size: int) -> dict:
    far = 50_000
    return {
        "cold": (i0, j0, i0 + size, j0 + size),
        "adjacent_e": (i0, j0 + size, i0 + size, j0 + 2 * size),
        "adjacent_s": (i0 + size, j0, i0 + 2 * size, j0 + size),
        "far": (i0 + far, j0 + far, i0 + far + size, j0 + far + size),
    }


# --- worker ---------------------------------------------------------------------------------------------------------

class Recorder:
    """Times the pipeline's per-tile stage functions and its three network calls."""

    STAGES = {"coarse_tile": "_coarse_inference", "latent_batch": "_latent_inference",
              "decoder_tile": "_decoder_inference"}
    NETS = {"coarse_net": "coarse_model", "base_net": "base_model", "decoder_net": "decoder_model"}

    def __init__(self, pipeline, sync: bool):
        self.calls = defaultdict(list)  # key -> [(seconds, batch)]
        self._t0 = {}
        for key, attr in self.STAGES.items():
            # The pipeline's tile closures look these up on self at call time, so an instance attribute wins.
            setattr(pipeline, attr, self._wrap_stage(key, getattr(pipeline, attr)))
        for key, attr in self.NETS.items():
            net = getattr(pipeline, attr)
            net.register_forward_pre_hook(self._pre(key))
            net.register_forward_hook(self._post(key, sync))

    def _wrap_stage(self, key, fn):
        def timed(*args, **kwargs):
            batch = len(args[0]) if key == "latent_batch" else 1
            t = time.perf_counter()
            out = fn(*args, **kwargs)  # stage outputs are CPU tensors: already synchronised
            self.calls[key].append((time.perf_counter() - t, batch))
            return out
        return timed

    def _pre(self, key):
        def hook(module, args):
            self._t0[key] = (time.perf_counter(), int(args[0].shape[0]))
        return hook

    def _post(self, key, sync):
        def hook(module, args, output):
            if sync:  # DirectML queues work; reading one value waits for everything queued before it
                output.reshape(-1)[:1].float().cpu()
            t0, batch = self._t0.pop(key)
            self.calls[key].append((time.perf_counter() - t0, batch))
        return hook

    def reset(self):
        self.calls.clear()

    def summary(self, seconds: float) -> dict:
        out = {}
        for key in list(self.STAGES) + list(self.NETS):
            c = self.calls.get(key, [])
            if not c:
                out[key] = {"n": 0}
                continue
            ts = [s for s, _ in c]
            rest = ts[1:] or ts
            out[key] = {"n": len(ts), "total_s": sum(ts), "first_s": ts[0], "mean_rest_s": sum(rest) / len(rest),
                        "min_s": min(ts), "batches": sorted({b for _, b in c})}
        out["other_s"] = seconds - sum(out[k].get("total_s", 0.0) for k in self.STAGES)
        return out


def elev_stats(e) -> dict:
    import numpy as np

    return {"min": float(e.min()), "max": float(e.max()), "mean": float(e.mean()),
            "p1": float(np.percentile(e, 1)), "p99": float(np.percentile(e, 99)),
            "ocean_frac": float((e < 0).mean()), "finite": bool(np.isfinite(e).all())}


def gpu_dedicated_mb(pid: int):
    """Dedicated VRAM of a process from the Windows 'GPU Process Memory' counters (None if unavailable)."""
    cmd = (f"(Get-Counter -Counter '\\GPU Process Memory(pid_{pid}_*)\\Dedicated Usage' -ErrorAction Stop)"
           ".CounterSamples | Measure-Object -Property CookedValue -Sum | ForEach-Object Sum")
    try:
        r = subprocess.run(["powershell", "-NoProfile", "-Command", cmd], capture_output=True, text=True, timeout=60)
        return round(float(r.stdout.strip()) / 2**20, 1)
    except Exception:
        return None


def worker(name: str, args) -> dict:
    import numpy as np
    import psutil

    spec = BACKENDS[name]
    out_dir = OUT / name
    out_dir.mkdir(parents=True, exist_ok=True)
    res = {"backend": name, "about": spec["about"], "ok": False, "regions": {}}
    sampler = None
    if spec["gpu"]:
        from sp2td.gpu import VramSampler
        sampler = VramSampler(os.getpid())
    try:
        if spec["kind"] == "torch":
            from sp2td import backend_torch
            world = backend_torch.load_world(args.seed, device=spec["device"], dtype=spec.get("dtype"),
                                             dml_patch=spec.get("dml_patch", "full"),
                                             latents_batch_size=args.batch)
        elif spec["kind"] == "profile":
            from sp2td import backend_onnx
            world = backend_onnx.load_profile(args.seed, spec["profile"])
        else:
            from sp2td import backend_onnx
            world = backend_onnx.load_world(args.seed, provider=spec["provider"],
                                            fixed_shapes=spec.get("fixed_shapes", False),
                                            latents_batch_size=args.batch)
        res["load"] = {"seconds": world.load_seconds, "breakdown": world.load_breakdown}
        rec = Recorder(world.pipeline, sync=spec.get("device") == "dml")
        boxes = regions(args.origin[0], args.origin[1], args.size)
        for rname in spec.get("regions", REGION_ORDER):
            if rname not in args.regions:
                continue
            box = boxes[rname]
            rec.reset()
            t = time.perf_counter()
            elev, _climate = world.get(*box, with_climate=True)
            dt = time.perf_counter() - t
            np.save(out_dir / f"{rname}.npy", elev.astype(np.float32))
            res["regions"][rname] = {"box": list(box), "seconds": dt, **rec.summary(dt), "elev": elev_stats(elev)}
            st = res["regions"][rname]
            print(f"[bench] {name} {rname}: {dt:.2f}s  coarse {st['coarse_tile']['n']}  "
                  f"latent {st['latent_batch']['n']}  decoder {st['decoder_tile']['n']}  "
                  f"elev {st['elev']['min']:.0f}..{st['elev']['max']:.0f} m", flush=True)
        mem = psutil.Process().memory_info()
        res["memory"] = {"peak_working_set_mb": round(getattr(mem, "peak_wset", mem.rss) / 2**20, 1),
                         "gpu_dedicated_mb_at_end": gpu_dedicated_mb(os.getpid()) if spec["gpu"] else None,
                         "gpu_dedicated_mb_peak": sampler.peak_mb if sampler else None}
        res["ok"] = True
    except Exception:
        res["error"] = traceback.format_exc()
        print(res["error"], file=sys.stderr, flush=True)
    finally:
        if sampler:
            sampler.stop()
    return res


# --- orchestrator ---------------------------------------------------------------------------------------------------

def machine_info() -> dict:
    from importlib.metadata import PackageNotFoundError, version

    info = {"os": platform.platform(), "python": platform.python_version()}
    ps = ("$c=(Get-CimInstance Win32_Processor|Select-Object -First 1); $g=(Get-CimInstance Win32_VideoController|"
          "Select-Object -First 1); $m=(Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory; "
          "\"$($c.Name)|$($c.NumberOfCores)|$($c.NumberOfLogicalProcessors)|$($g.Name)|$($g.DriverVersion)|$m\"")
    try:
        r = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True, timeout=60)
        cpu, cores, threads, gpu, driver, ram = r.stdout.strip().split("|")
        info.update(cpu=cpu, cpu_cores=int(cores), cpu_threads=int(threads), gpu=gpu, gpu_driver=driver,
                    ram_gb=round(int(ram) / 2**30, 1))
    except Exception:
        pass
    for pkg in ("torch", "torch-directml", "onnxruntime-directml", "diffusers", "numpy", "infinite-tensor"):
        try:
            info[pkg] = version(pkg)
        except PackageNotFoundError:
            info[pkg] = None
    return info


def warm_file_cache(kind: str) -> dict:
    """Read a backend's model files once, so every load is measured with them in the OS file cache.

    Without this the first load after a reboot (or after other big reads) pays for the disk: ORT-CPU took 10 s
    once and 41 s another time in the same session.
    """
    from sp2td import models

    if kind == "torch":
        files = sorted(models.torch_model_dir().rglob("*.safetensors"))
    elif kind == "profile":
        from sp2td.backend_onnx import CACHE
        files = sorted(CACHE.glob("*.onnx"))
    else:
        files = sorted(models.onnx_model_dir().glob("*.onnx"))
    t = time.perf_counter()
    n = 0
    for f in files:
        with open(f, "rb") as fh:
            while block := fh.read(64 << 20):
                n += len(block)
    return {"bytes": n, "seconds": round(time.perf_counter() - t, 2)}


def compare(results: dict) -> dict:
    """Elevation differences per backend and area, against the reference and ORT-CPU vs ORT-DML."""
    import numpy as np

    pairs = [(b, REFERENCE) for b in results if b != REFERENCE]
    if "ort-cpu" in results and "ort-dml" in results:
        pairs.append(("ort-dml", "ort-cpu"))
    out = {}
    for b, ref in pairs:
        rows = {}
        for rname in REGION_ORDER:
            pb, pr = OUT / b / f"{rname}.npy", OUT / ref / f"{rname}.npy"
            if not (pb.exists() and pr.exists()):
                continue
            if b in results and rname not in results[b].get("regions", {}):
                continue
            eb, er = np.load(pb), np.load(pr)
            d = np.abs(eb.astype(np.float64) - er.astype(np.float64))
            rows[rname] = {"max_abs_m": float(d.max()), "mean_abs_m": float(d.mean()),
                           "p99_abs_m": float(np.percentile(d, 99)), "ref_relief_m": float(er.max() - er.min())}
        if rows:
            out[f"{b} vs {ref}"] = rows
    return out


def print_table(data: dict) -> None:
    rows = []
    for name, r in data["backends"].items():
        if not r.get("ok"):
            rows.append(f"{name:18s} FAILED: {r.get('error', '').strip().splitlines()[-1:]}")
            continue
        reg = r["regions"]

        def s(k):
            return f"{reg[k]['seconds']:7.2f}" if k in reg else "      -"
        ct = reg.get("cold", {}).get("coarse_tile", {})
        lt = reg.get("far", reg.get("cold", {})).get("latent_batch", {})
        dt = reg.get("far", reg.get("cold", {})).get("decoder_tile", {})

        def m(x):
            return f"{x['mean_rest_s'] * 1000:7.0f}" if x.get("n") else "      -"
        rows.append(f"{name:18s} {r['load']['seconds']:7.2f} {s('cold')} {s('adjacent_e')} {s('adjacent_s')} "
                    f"{s('far')} {m(ct)} {m(lt)} {m(dt)}")
    print("\nbackend               load    cold  adj_e   adj_s    far  coarse_ms latent_ms decoder_ms")
    print("\n".join(rows))
    for pair, regs in data.get("correctness", {}).items():
        txt = ", ".join(f"{k} max {v['max_abs_m']:.2f} m (mean {v['mean_abs_m']:.3f})" for k, v in regs.items())
        print(f"  {pair}: {txt}")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--backends", default=",".join(DEFAULT), help="comma list (see --list)")
    ap.add_argument("--list", action="store_true")
    ap.add_argument("--seed", type=int, default=42)
    # (0, 0) is deep ocean on seed 42; this corner starts a 1024x1024 px block of land at 160..3700 m.
    ap.add_argument("--origin", type=lambda s: tuple(int(v) for v in s.split(",")), default=(-4352, -4352),
                    help="i,j of the first area in native pixels")
    ap.add_argument("--size", type=int, default=512)
    ap.add_argument("--batch", type=int, default=4, help="latents_batch_size")
    ap.add_argument("--regions", default=",".join(REGION_ORDER))
    ap.add_argument("--cooldown", type=float, default=20.0, help="seconds of rest between GPU backends")
    ap.add_argument("--worker", help=argparse.SUPPRESS)
    ap.add_argument("--worker-json", help=argparse.SUPPRESS)
    args = ap.parse_args()
    args.regions = args.regions.split(",")

    if args.list:
        for k, v in BACKENDS.items():
            print(f"{k:18s} {'(default) ' if k in DEFAULT else ''}{v['about']}")
        return 0
    if args.worker:
        res = worker(args.worker, args)
        Path(args.worker_json).write_text(json.dumps(res, indent=1))
        return 0 if res["ok"] else 1

    names = [b.strip() for b in args.backends.split(",") if b.strip()]
    for n in names:
        if n not in BACKENDS:
            ap.error(f"unknown backend {n!r}; --list shows them")
    data = json.loads(RESULTS.read_text()) if RESULTS.exists() else {}
    params = {"seed": args.seed, "origin": list(args.origin), "size": args.size, "latents_batch_size": args.batch,
              "regions": {k: list(v) for k, v in regions(args.origin[0], args.origin[1], args.size).items()}}
    if data.get("params") not in (None, params):
        print("[bench] parameters changed: starting a fresh results file")
        data = {}
    data.update(params=params, machine=machine_info(), baseline=BASELINE, reference=REFERENCE)
    data.setdefault("backends", {})
    OUT.mkdir(parents=True, exist_ok=True)

    last_gpu = False
    env = dict(os.environ, HF_HUB_OFFLINE="1", HF_HUB_DISABLE_SYMLINKS_WARNING="1", PYTHONUNBUFFERED="1")
    for n in names:
        if BACKENDS[n]["gpu"] and last_gpu and args.cooldown > 0:
            print(f"[bench] resting the GPU for {args.cooldown:.0f}s", flush=True)
            time.sleep(args.cooldown)
        print(f"[bench] {time.strftime('%H:%M:%S')} {n}: {BACKENDS[n]['about']}", flush=True)
        warm = warm_file_cache(BACKENDS[n]["kind"])
        print(f"[bench] model files read into the OS cache: {warm['bytes'] / 1e9:.2f} GB in {warm['seconds']}s",
              flush=True)
        wj = OUT / f"{n}.worker.json"
        wj.unlink(missing_ok=True)
        cmd = [sys.executable, "-I", str(Path(__file__).resolve()), "--worker", n, "--worker-json", str(wj),
               "--seed", str(args.seed), f"--origin={args.origin[0]},{args.origin[1]}", "--size", str(args.size),
               "--batch", str(args.batch), "--regions", ",".join(args.regions)]
        t = time.perf_counter()
        rc = subprocess.run(cmd, env=env).returncode
        res = json.loads(wj.read_text()) if wj.exists() else {"backend": n, "ok": False,
                                                              "error": f"worker exited with {rc}, no result"}
        res["process_seconds"] = time.perf_counter() - t
        res["file_cache_warmup"] = warm
        data["backends"][n] = res
        data["correctness"] = compare(data["backends"])
        data["updated"] = time.strftime("%Y-%m-%d %H:%M:%S")
        RESULTS.write_text(json.dumps(data, indent=1))
        last_gpu = BACKENDS[n]["gpu"]
    print_table(data)
    print(f"\n[bench] results: {RESULTS}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
