"""Frame-time impact on SimplePlanes 2 while the tile server generates (ORT DirectML, fixed shapes).

    server\\.venv\\Scripts\\python.exe -I server\\bench\\bench_game_impact.py --presentmon <PresentMon.exe>

With the game open and flying (or idle on a map), it records the game's frames with PresentMon:
  1. baseline: --baseline seconds with nothing else running (the pipeline is loaded and idle);
  2. generating: --duration seconds while new 512x512 areas are generated back to back, moving east like a
     flight (one new adjacent area at a time, the server's steady-state load).
Results go to bench/game_impact.json; the CSVs stay in bench/out.
"""
from __future__ import annotations

import argparse
import csv
import json
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
SERVER = HERE.parent
OUT = HERE / "out"
if str(SERVER) not in sys.path:
    sys.path.insert(0, str(SERVER))


def find_game(name_hint: str) -> str:
    import psutil

    for p in psutil.process_iter(["name"]):
        n = p.info["name"] or ""
        if name_hint.lower() in n.lower():
            return n
    raise SystemExit(f"no running process matching {name_hint!r}: open SimplePlanes 2 first")


def start_presentmon(exe: str, process: str, csv_path: Path, seconds: float):
    csv_path.unlink(missing_ok=True)
    return subprocess.Popen([exe, "--process_name", process, "--output_file", str(csv_path),
                             "--timed", str(int(seconds)), "--terminate_after_timed", "--no_console_stats",
                             "--v1_metrics"], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True)


def frame_stats(csv_path: Path) -> dict:
    ms = []
    with open(csv_path, newline="") as f:
        for row in csv.DictReader(f):
            v = row.get("msBetweenPresents") or row.get("FrameTime")
            if v:
                try:
                    ms.append(float(v))
                except ValueError:
                    pass
    if not ms:
        return {"frames": 0}
    s = sorted(ms)

    def pct(p):
        return s[min(len(s) - 1, int(p / 100 * len(s)))]
    worst1 = s[int(len(s) * 0.99):] or s[-1:]
    return {"frames": len(ms), "avg_fps": round(1000 * len(ms) / sum(ms), 1), "mean_ms": round(sum(ms) / len(ms), 2),
            "p50_ms": round(pct(50), 2), "p95_ms": round(pct(95), 2), "p99_ms": round(pct(99), 2),
            "max_ms": round(s[-1], 2), "low1pct_fps": round(1000 / (sum(worst1) / len(worst1)), 1),
            "frames_over_33ms": sum(1 for v in ms if v > 33.3), "frames_over_100ms": sum(1 for v in ms if v > 100)}


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--presentmon", required=True)
    ap.add_argument("--game", default="SimplePlanes", help="part of the game's process name")
    ap.add_argument("--baseline", type=float, default=30)
    ap.add_argument("--duration", type=float, default=60)
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--profile", default="auto", help="VRAM profile (auto, high, medium, low)")
    args = ap.parse_args()
    OUT.mkdir(parents=True, exist_ok=True)
    game = find_game(args.game)
    print(f"[impact] game process: {game}", flush=True)

    from sp2td import backend_onnx
    world = backend_onnx.load_profile(args.seed, args.profile)
    i0, j0, size = -4352, -4352, 512
    world.get(i0, j0, i0 + size, j0 + size)  # warm: shaders + first coarse tiles, as at server start

    print(f"[impact] baseline {args.baseline:.0f}s (pipeline idle)", flush=True)
    base_csv = OUT / "impact_baseline.csv"
    pm = start_presentmon(args.presentmon, game, base_csv, args.baseline)
    pm.wait()
    if not base_csv.exists():
        raise SystemExit(f"PresentMon wrote nothing: {pm.stderr.read()}")

    print(f"[impact] generating for {args.duration:.0f}s", flush=True)
    gen_csv = OUT / "impact_generating.csv"
    pm = start_presentmon(args.presentmon, game, gen_csv, args.duration)
    areas, t_end, k, error = [], time.perf_counter() + args.duration, 1, None
    try:
        while time.perf_counter() < t_end:
            t = time.perf_counter()
            world.get(i0, j0 + k * size, i0 + size, j0 + (k + 1) * size)
            areas.append(time.perf_counter() - t)
            k += 1
    except Exception as e:  # e.g. the GPU was reset by a driver timeout (TDR): keep the frame data
        error = f"{type(e).__name__} after {len(areas)} areas: {str(e)[:300]!r}"
        print(f"[impact] generation stopped: {error}", flush=True)
    pm.wait()

    res = {"game_process": game, "backend": world.device_name,
           "baseline": frame_stats(base_csv), "generating": frame_stats(gen_csv),
           "areas_generated": len(areas), "generation_error": error,
           "area_seconds_mean": round(sum(areas) / len(areas), 3) if areas else None,
           "area_seconds_max": round(max(areas), 3) if areas else None,
           "km2_per_s": round(len(areas) * (size * 0.03) ** 2 / sum(areas), 1) if areas else None}
    (HERE / f"game_impact_{args.profile}.json").write_text(json.dumps(res, indent=1))
    print(json.dumps(res, indent=1))
    return 0


if __name__ == "__main__":
    sys.exit(main())
