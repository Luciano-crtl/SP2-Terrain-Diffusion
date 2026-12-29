"""The last part of the installation, run by the installer (installer/app) with the generator's own Python:

    python -I install.py            downloads the model (2.4 GB), makes the versions the generator runs, tries them, deletes the rest
    python -I install.py --check    only tries what is there

--without terrainsr,autoencoder   leaves these add-ons out, and removes them if they are there
--fp32 also keeps the fp32 networks ([Server] Precision = fp32 in the mod's settings), 1.1 GB more.
Nothing is written outside this folder. Running it again only does what is missing.
"""
import argparse
import json
import os
import shutil
import sys
import time
import warnings
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
os.environ.setdefault("HF_HUB_OFFLINE", "1")  # everything comes from models.fetch, checked by sha256
warnings.filterwarnings("ignore")  # the export of the autoencoder is full of harmless ones


def say(text=""):
    print(text, flush=True)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--check", action="store_true")
    ap.add_argument("--fp32", action="store_true")
    ap.add_argument("--without", default="")
    ap.add_argument("--found", help="json file: 'set/name' -> files of this computer that may be the published ones, used instead of downloading")
    args = ap.parse_args()
    found = json.loads(Path(args.found).read_text("utf-8")) if args.found else {}
    addons = [a for a in ("autoencoder", "terrainsr") if a not in args.without.split(",")]

    from sp2td import backend_onnx, gpu, models, profiles

    card = gpu.primary_adapter()
    profile = profiles.pick()
    say(f"Graphics card: {card.name}, {card.dedicated_mb / 1024:.1f} GB" if card else "No graphics card found.")
    say(f"Profile: {profile.name} ({profile.about})")
    on_cpu = profile.settings.get("provider") == "cpu"
    if on_cpu:
        say("WARNING: this card has too little memory. The processor will make the ground, which is far too slow to fly over new land.")

    wanted = [("coarse_model", "folded")]
    for name in ("base_model", "decoder_model"):
        if not on_cpu:
            wanted.append((name, "fp16"))
        if on_cpu or args.fp32:
            wanted.append((name, "folded"))
    files = {(n, v): backend_onnx.CACHE / f"{n}.{'fp16-sums' if v == 'fp16' else v}.onnx" for n, v in wanted}

    if not args.check:
        if not (models.EXPORT / "world_pipeline_config.json").exists() or not all(p.exists() for p in files.values()):
            models.fetch_export(say, found)
        for name in models.EXTRAS:
            if name in addons:
                say(f"Add-on {name} ...")
                models.extra_dir(name, download=True, found=found)
                continue
            for p in [HERE / ".cache" / "models" / name, *(HERE / ".cache" / "onnx").glob(name + "-*")]:
                if p.is_dir() and models.EXPORT.exists():  # only in a player's installation
                    shutil.rmtree(p)
                    say(f"Removed {p.name}")
        for name, variant in wanted:
            if not files[name, variant].exists():
                say(f"Preparing {name} for this computer ...")
                backend_onnx.prepared_model(name, variant)

    say("Trying the networks ...")
    provider = profile.settings.get("provider", "dml")
    tile = int(profile.settings.get("decoder_tile_size", 512))
    batch = int(profile.settings.get("latents_batch_size", 4))
    dims = {"coarse_model": {"batch": 1}, "base_model": {"batch": batch},
            "decoder_model": {"batch": 1, "height": tile, "width": tile}}
    import numpy as np

    for name, variant in wanted[:3]:
        path = files[name, variant] if files[name, variant].exists() else backend_onnx.prepared_model(name, variant)
        session = backend_onnx.make_session(path, provider, dims[name])
        rng = np.random.default_rng(1)
        feeds = {}
        for i in session.get_inputs():
            shape = [d if isinstance(d, int) else dims[name].get(d, 1) for d in i.shape]
            feeds[i.name] = rng.standard_normal(shape).astype(backend_onnx._NP_TYPES.get(i.type, np.float32))
        session.run(None, feeds)
        t = time.perf_counter()
        out = session.run(None, feeds)[0]
        if not np.isfinite(out).all():
            say(f"  {name}: FAILED, the graphics card gave numbers that are not valid. Update its driver and try again.")
            return 1
        say(f"  {name}: ok, {1000 * (time.perf_counter() - t):.0f} ms")
        del session

    # Everything the generator imports only once it works, so a missing library shows up here and not in a flight.
    import sp2td.server  # noqa: F401
    from sp2td import autoencoder, terrainsr
    from terrain_diffusion.inference.world_pipeline import WorldPipeline

    WorldPipeline.load_config(str(models.config_dir() / "world_pipeline_config.json"))
    if "autoencoder" in addons:
        autoencoder.prepared(tile, "folded" if on_cpu else "fp16")
        say("  autoencoder: ok")
    if "terrainsr" in addons:
        terrainsr.Net(provider)
        say("  TerrainSR: ok")
    if not args.check:
        # The downloaded networks and the steps in between are 4 GB that nothing reads again.
        keep = set(files.values())
        for p in list(backend_onnx.CACHE.glob("*.onnx")) + list(models.EXPORT.glob("*.onnx")):
            if p not in keep and (models.EXPORT / "world_pipeline_config.json").exists():
                p.unlink()
    say("The generator is ready.")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as e:  # the installer shows this line
        import traceback

        traceback.print_exc()
        say(f"FAILED: {e}")
        sys.exit(1)
