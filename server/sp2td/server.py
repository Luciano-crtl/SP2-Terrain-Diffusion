"""The tile server the game talks to (localhost HTTP, JSON + raw blocks).

One process, one GPU worker thread: the ONNX networks are loaded once at start (VRAM profile picked from the GPU) and
reused for every world. Only the worker touches the pipeline; a block's CPU finish (rock relief, rivers, files) runs on
`--finish-jobs` other threads, so the GPU goes on with the next block meanwhile. HTTP threads queue work and wait for it. Blocks already
on disk are served by the HTTP threads directly, also while the networks are still loading.

    GET  /health                                 state, profile, open world, queue
    POST /world/open    {id, seed, folder}       open a world (its blocks folder is checked against the seed)
    POST /world/close
    POST /pregen        {world, radius}          generate the blocks within `radius` of the spawn block, nearest first
    GET  /pregen?world=ID                        progress
    GET  /block?world=ID&bi=&bj=[&wait=0]        one block, raw float32 (see blocks.py); generated first if needed
    GET  /water?world=ID&bi=&bj=                 the block's Crest water levels, raw float32 (204: sea level everywhere)
    GET  /fine?world=ID&u=&v=                    7.5 m and 15 m ground of one unit (terrainsr.py), raw float32; made first if needed
    GET  /civ?world=ID&u=&v=                     settlements, roads and airport requests of a region (404 while not planned)
    GET  /airfields?world=ID&since=N             the airfields, and the blocks and fine units levelled for them since version N
    GET  /spawn?world=ID                         the start point picked on land (404 until known)
    POST /shutdown

Started by the game (SP2TerrainDiffusion ServerProcess) with --parent-pid: the server exits when the game does.
"""
from __future__ import annotations

import argparse
import heapq
import functools
import itertools
import json
import logging
import os
import queue
import sys
import threading
import time
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

import numpy as np
from scipy import ndimage

from . import autoencoder, backend_onnx, backend_torch, blocks, civ, cpu, drainage, gpu, hydrology, maptiles, migraphx, models, profiles, terrainsr, valleys
from .civ import airfields, draw as civ_draw, roads
from .pipeline import Layout, make_pipeline_class
from .settings import WorldSettings

VERSION = "0.33.0"
API = 22
log = logging.getLogger("sp2td")

AIR_STEP_S = 2.0  # between two looks at what the airfields still need
PRIO_WORLD, PRIO_INTERACTIVE, PRIO_PREGEN, PRIO_MAP = 0, 1, 2, 3
MAP_QUEUE_CAP = 48  # queued map jobs kept (newest first); older ones are dropped when the view moved on
# A map job nobody asked for again in this long is dropped (the map client asks again every few seconds while a tile is
# on screen and not final): closing the map or leaving the world must not keep the GPU busy for minutes.
MAP_JOB_TTL = 30.0
FINISH_AHEAD = 6  # CPU halves that may wait for a finisher thread
DEVICE_LOST_MARKERS = ("887a0005", "887a0006", "887a0007", "device removed", "device_removed", "dxgi_error",
                       "device was removed", "device hung", "e_outofmemory", backend_onnx.RUN_FAILED)


def implausible(elev: np.ndarray, vertical: float) -> str | None:
    """Why a generated elevation (m) cannot be real, or None. A failing GPU (driver timeouts, unstable clocks) can return
    garbage for a while before the driver resets: heights of thousands of km. Such output is never saved."""
    if not np.isfinite(elev).all():
        return "non-finite heights"
    lim = 16000.0 * max(1.0, float(vertical))
    lo, hi = float(elev.min()), float(elev.max())
    if lo < -lim or hi > lim:
        return f"heights {lo:.0f}..{hi:.0f} m"
    return None


class WorldClosed(RuntimeError):
    """The world a job belongs to was closed or replaced: expected, not an error."""


class Job:
    def __init__(self, kind: str, world_id: str, bi: int = 0, bj: int = 0):
        self.kind = kind
        self.world_id = world_id
        self.bi, self.bj = bi, bj
        self.done = threading.Event()
        self.taken = False
        self.error: str | None = None
        self.source = ""  # "disk" or "generated"
        self.seconds = 0.0
        self.rank = (PRIO_PREGEN, 0.0)  # priority and order it was taken with
        self.again = False  # did a part of the work: queue it again
        self.wanted_until = float("inf")  # dropped unstarted after this (time.time()) unless asked for again


class World:
    def __init__(self, world_id: str, seed: int, folder: str, key: dict, settings: WorldSettings, gullies: bool = True,
                 civil: civ.Options = civ.Options()):
        self.id = world_id
        self.seed = int(seed)
        self.settings = settings
        self.digest = settings.digest()
        self.layout = Layout(self.seed, settings)
        self.spacing = settings.spacing
        self.gullies = gullies  # on the fine ground only: not part of the key
        self.store = blocks.BlockStore(folder, key, gullies)
        self.removed = self.store.open()
        self.pipeline = None
        self.state = "opening"
        self.error: str | None = None
        self.pregen: dict | None = None
        self.no_land: set = set()  # blocks searched for a spawn without land
        self.spawn = self.store.spawn()
        self.planning: tuple[int, int] | None = None  # ground tiles done, of: the river plan a block is waiting for
        self.fine_radius = 0.0  # fine units wanted this far (m) around the start point, not queued yet
        self.map = maptiles.MapState(Path(folder), self.digest)
        self.hydro = hydrology.HydroStore(Path(folder), self.digest) if settings.hydrology > 0 else None
        self.gates = hydrology.GateStore(self.hydro.folder) if self.hydro is not None else None
        self.plans = drainage.PlanStore(self.hydro.folder) if self.hydro is not None else None
        self.civ = civ.Store(Path(folder), self.digest, civil)  # settlements, roads, airport requests: not part of the key
        self.air = airfields.Store(self.civ.folder, self.store, self.spacing, self.civ.folder.name, self.plans is not None and max(civil.airports, civil.roads, civil.villages, civil.farms, civil.industry) > 0.0)


class Server:
    def __init__(self, args):
        self.args = args
        self.cond = threading.Condition()
        self.queue: list = []
        self.seq = itertools.count()
        self.pending: dict = {}  # (world, bi, bj) -> Job
        self.state = "loading"
        self.error: str | None = None
        self.world: World | None = None
        self.nets: dict | None = None
        self.load_seconds: float | None = None
        self.started = time.time()
        self.stats = {"generated": 0, "generateSeconds": 0.0, "servedFromDisk": 0}
        self.gpu_memory: tuple[float, float] | None = None  # MB on the card, MB in system memory
        self.slow_memory = False  # Windows moved the networks off the card
        self.busy: dict = {}  # Job -> (its half, "gpu" or "cpu"; when that half started), for /health; under cond

        # The CPU halves of jobs (blocks on their way to the disk, river plans), what the flight waits for first. The slots
        # bound how many wait: enough for the GPU thread to go on, few enough for a new request not to wait long.
        self.finish_queue: queue.PriorityQueue = queue.PriorityQueue()
        jobs = max(1, int(getattr(args, "finish_jobs", 2)))
        self.finish_slots = threading.BoundedSemaphore(jobs + FINISH_AHEAD)
        for k in range(jobs):
            threading.Thread(target=self._finisher, daemon=True, name=f"finish{k}").start()
        threading.Thread(target=self._watch_memory, daemon=True, name="memory").start()
        self.civ_queue: queue.LifoQueue = queue.LifoQueue()  # (world, u, v), the newest first
        threading.Thread(target=self._civ_worker, daemon=True, name="civ").start()
        threading.Thread(target=self._air_worker, daemon=True, name="air").start()
        self.region_lock = threading.RLock()  # one river plan at a time
        self.done_lock = threading.RLock()  # the bookkeeping of finished jobs (pre-generation, spawn); taken before cond
        self.precision = getattr(args, "precision", "fp32")
        self.migraphx = bool(getattr(args, "migraphx", False))
        self.decoder = "diffusion"
        self.fine_net: terrainsr.Net | None = None  # loaded by the first fine unit
        self.fine_lock = threading.Lock()  # one unit at a time leans onto its neighbours and is written

        self.profile = profiles.pick() if args.profile == "auto" else profiles.PROFILES[args.profile]
        self.settings = dict(self.profile.settings)
        folder = models.config_dir()
        if folder is None:
            raise SystemExit("the model is not downloaded; run the installer again (or server/setup.ps1 -Onnx download)")
        from terrain_diffusion.inference.world_pipeline import WorldPipeline

        self.config = dict(WorldPipeline.load_config(str(folder / "world_pipeline_config.json")))
        for k in ("decoder_tile_size", "decoder_tile_stride"):
            if k in self.settings:
                self.config[k] = self.settings.pop(k)
        self.decoder_tile = int(self.config.get("decoder_tile_size", 512))
        self.decoder_stride = int(self.config.get("decoder_tile_stride", 384))
        self.spacing = float(self.config.get("native_resolution", 30.0))

    # --- worker ----------------------------------------------------------------------------------------------------

    def run_worker(self):
        import torch

        torch.set_grad_enabled(False)  # thread-local: this is the thread that runs the pipeline
        try:
            self._load_networks()
            self.state = "ready"
        except Exception as e:
            self.state = "error"
            self.error = f"loading the networks failed: {e}"
            log.error("[PY] %s\n%s", self.error, traceback.format_exc())
        while True:
            job = self._next_job()
            t = time.perf_counter()
            self._mark(job, "gpu")
            finish = None
            try:
                finish = self._run(job)
            except WorldClosed as e:
                job.error = str(e)
                log.info("[GEN] %s %s (%d,%d) dropped: %s", job.kind, job.world_id, job.bi, job.bj, e)
            except Exception as e:
                job.error = str(e) or type(e).__name__
                log.error("[GEN] %s %s (%d,%d) failed: %s\n%s", job.kind, job.world_id, job.bi, job.bj, job.error,
                          traceback.format_exc())
            self._mark(job, None)
            if finish is None:
                job.seconds = time.perf_counter() - t
                self._finish(job)
            else:
                waited = time.perf_counter()
                self.finish_slots.acquire()
                self.stats["finishWaitSeconds"] = round(self.stats.get("finishWaitSeconds", 0.0)
                                                        + time.perf_counter() - waited, 3)
                self.finish_queue.put((job.rank, next(self.seq), job, finish, t))

    def _finisher(self):
        while True:
            _, _, job, finish, t = self.finish_queue.get()
            self._run_finish(job, finish, t)

    def _run_finish(self, job: Job, finish, t: float):
        """The CPU half of a job, on a finisher thread."""
        self._mark(job, "cpu")
        try:
            finish()
        except WorldClosed as e:
            job.error = str(e)
            log.info("[GEN] %s %s (%d,%d) dropped: %s", job.kind, job.world_id, job.bi, job.bj, e)
        except Exception as e:
            job.error = str(e) or type(e).__name__
            log.error("[GEN] %s %s (%d,%d) failed: %s\n%s", job.kind, job.world_id, job.bi, job.bj, job.error,
                      traceback.format_exc())
        finally:
            self._mark(job, None)
            self.finish_slots.release()
            job.seconds = time.perf_counter() - t
            try:
                self._finish(job)
            except Exception:
                log.error("[GEN] %s\n%s", "finishing a job failed", traceback.format_exc())
                job.done.set()

    def _mark(self, job: Job, half: str | None):
        with self.cond:
            if half is None:
                self.busy.pop(job, None)
            else:
                self.busy[job] = (half, time.perf_counter())

    def activity(self) -> dict:
        """What is being made right now and how much waits, by who asked for it (the flight's panel shows this)."""
        now = time.perf_counter()
        with self.cond:
            running = [{"kind": j.kind, "a": j.bi, "b": j.bj, "on": half, "seconds": round(now - since, 1)}
                       for j, (half, since) in self.busy.items()]
            waits: dict = {}  # a job can be queued twice (asked again with a higher priority)
            for prio, _, _, job in self.queue:
                if not job.taken and not job.done.is_set():
                    waits[id(job)] = min(prio, waits.get(id(job), prio))
        count = [0, 0, 0]
        for prio in waits.values():
            count[0 if prio <= PRIO_INTERACTIVE else 1 if prio == PRIO_PREGEN else 2] += 1
        w = self.world
        return {"running": running, "flight": count[0], "start": count[1], "map": count[2],
                "finishing": self.finish_queue.qsize(), "planning": None if w is None else w.planning}

    def _next_job(self) -> Job:
        dropped = 0
        with self.cond:
            while True:
                while not self.queue:
                    if dropped:
                        log.info("[GEN] %d queued job(s) dropped: nobody waits for them anymore", dropped)
                        dropped = 0
                    self.cond.wait()
                prio, order, _, job = heapq.heappop(self.queue)
                if job.taken or job.done.is_set():
                    continue
                if job.wanted_until < time.time():
                    job.error = "dropped (nobody waits for it anymore)"
                    job.done.set()
                    key = (job.world_id, job.kind, job.bi, job.bj)
                    if self.pending.get(key) is job:
                        del self.pending[key]
                    dropped += 1
                    continue
                if dropped:
                    log.info("[GEN] %d queued job(s) dropped: nobody waits for them anymore", dropped)
                job.taken = True
                job.rank = (prio, order)
                return job

    def _push(self, job: Job, prio: int, order: float = 0.0) -> None:
        with self.cond:
            heapq.heappush(self.queue, (prio, order, next(self.seq), job))
            self.cond.notify()

    def _load_networks(self):
        t0 = time.perf_counter()
        s = self.settings
        OrtNet = backend_onnx._ort_net_class()
        batch = int(s.get("latents_batch_size", 4))
        fixed = {
            "coarse_model": {"batch": 1},
            "base_model": {"batch": batch},
            "decoder_model": {"batch": 1, "height": self.decoder_tile, "width": self.decoder_tile},
        }
        nets = {}
        on = "DirectML" if s.get("provider", "dml") == "dml" else "the CPU"
        for name in backend_onnx.NETS:
            variant = s.get("variant", "folded")
            # The coarse network takes 2 ms and decides the continents: it stays fp32. The CPU has no fast fp16.
            if self.precision == "fp16" and name != "coarse_model" and s.get("provider", "dml") == "dml":
                variant = "fp16"
            if name == "decoder_model" and self.decoder == "autoencoder":
                path = autoencoder.prepared(self.decoder_tile, variant)
                nets[name] = autoencoder.make_decoder(OrtNet("autoencoder", backend_onnx.make_session(path, s.get("provider", "dml"))))
                continue
            path = backend_onnx.prepared_model(name, variant)
            dims = fixed[name] if s.get("fixed_shapes") else None
            if name == "decoder_model" and self.migraphx and variant == "fp16" and dims == migraphx.DIMS:
                try:
                    nets[name] = OrtNet(name, migraphx.session(backend_onnx.prepared_model(name, "fp16-export")), 1)
                    on = "MIGraphX"
                    continue
                except Exception as e:
                    self.migraphx = False
                    log.warning("[PY] the detail network stays on DirectML, MIGraphX is not usable: %s", e)
            sess = backend_onnx.make_session(path, s.get("provider", "dml"), dims)
            nets[name] = OrtNet(name, sess, dims["batch"] if dims else None)
        self.nets = nets
        if self.fine_net is not None:  # the GPU device may be a new one
            self.fine_net = terrainsr.Net(s.get("provider", "dml"))
        self.load_seconds = time.perf_counter() - t0
        log.info("[PY] pipeline ready in %.1fs on %s, %s, %s decoder on %s (profile %s: %s)", self.load_seconds, s.get("provider", "dml"),
                 self.precision, self.decoder, on, self.profile.name, self.profile.about)

    def _make_pipeline(self, w: "World"):
        t = time.perf_counter()
        seed = w.seed
        config = dict(self.config)
        snr = list(config.get("cond_snr") or [0.5] * 5)
        snr[0] = float(w.layout.s.elevation_cond_noise)  # the elevation channel's noise is the world's
        config["cond_snr"] = snr
        pipe = make_pipeline_class()(**config, seed=seed, latents_batch_size=int(self.settings.get("latents_batch_size", 4)),
                             log_mode="info", caching_strategy="direct",
                             cache_limit=int(self.args.memory_cache_mb) * 1024 * 1024)
        pipe.layout = w.layout
        for name, net in self.nets.items():
            setattr(pipe, name, net)
        backend_torch.bind(pipe)
        log.info("[PY] world pipeline for seed %d bound in %.1fs", seed, time.perf_counter() - t)
        return pipe

    def _run(self, job: Job):
        """The GPU half of a job. Returns its CPU half (a function for _run_finish), or None when the job is done."""
        w = self.world
        if w is None or w.id != job.world_id:
            raise WorldClosed("the world was closed")
        if job.kind == "open":
            if self.nets is None:
                raise RuntimeError(self.error or "the networks are not loaded")
            self._networks_for(w)
            w.pipeline = self._make_pipeline(w)
            w.state = "ready"
            return
        if job.kind == "lowres":
            return self._run_lowres(w, job)
        if job.kind == "mapcoarse":
            return self._run_mapcoarse(w, job)
        if job.kind == "hydro":
            return self._run_hydro(w, job)
        if job.kind == "region":
            return self._run_region(w, job)
        if job.kind == "fine":
            return self._run_fine(w, job)
        if job.kind == "survey":
            if not w.plans.has_survey(job.bi, job.bj):
                self._ensure_pipeline(w)
                self._survey(w, job.bi, job.bj, self._tile_ground(w, job.bi, job.bj))
            return
        if job.kind != "block":
            raise RuntimeError(f"unknown job {job.kind}")
        if w.store.has(job.bi, job.bj):
            job.source = "disk"
            return
        self._ensure_pipeline(w)
        t = time.perf_counter()
        bp, raw = self._generate(w, job.bi, job.bj)
        if w.hydro is not None:
            self._prefetch_regions(w, job.bi, job.bj)
        return functools.partial(self._finish_block, w, job, bp, raw, t, time.perf_counter() - t)

    def _finish_block(self, w: World, job: Job, bp: dict | None, raw: np.ndarray, t: float, gpu: float):
        """Rock relief, rivers and lakes on a block's heights, then its files. Runs beside the GPU worker: everything here
        is a function of the block and the world (the layout's caches have locks)."""
        if self.world is not w:
            raise WorldClosed("the world was closed while generating")
        t0 = time.perf_counter()
        i0, j0 = blocks.origin(job.bi, job.bj)
        pad = w.layout.block_pad
        if bp is None:
            elev, levels, every, lines, info = w.layout.finish_block(raw, i0, j0, pad), None, None, None, {}
        else:
            elev, levels, every, lines, info = w.layout.finish_block_water(raw, i0, j0, pad, bp, w.gates)
        if not np.isfinite(elev).all():
            raise RuntimeError("finishing the block gave non-finite heights; nothing saved")
        with self.cond:
            if self.world is not w:
                raise WorldClosed("the world was closed while generating")
            if w.hydro is not None:
                w.store.write_water(job.bi, job.bj, levels)
                w.store.write_all_water(job.bi, job.bj, every)
                w.store.write_rivers(job.bi, job.bj, lines)
            shaped = w.air.shape_block(elev, job.bi, job.bj, levels if every is None else every)
            wet = w.air.flood_block(shaped, job.bi, job.bj, levels, every, lines, elev) if w.hydro is not None else None
            if wet is not None:
                w.store.write_flooded(job.bi, job.bj, *wet)
            if shaped is elev:
                w.store.write(job.bi, job.bj, elev)
            else:
                w.store.write_shaped(job.bi, job.bj, elev, shaped)
            w.air.want(drainage.region_of(job.bi), drainage.region_of(job.bj))
        dt = time.perf_counter() - t
        with self.done_lock:
            self.stats["generated"] += 1
            self.stats["generateSeconds"] += gpu
            self.stats["finishSeconds"] = round(self.stats.get("finishSeconds", 0.0) + time.perf_counter() - t0, 3)
        d = blocks.describe(elev)
        water = ""
        if w.hydro is not None:
            water = (f"; water: {info.get('rivers', 0)} river(s), {info.get('riverPx', 0)} river px, "
                     f"{info.get('lakePx', 0)} lake px, {info.get('gates', 0)} gate(s), cut up to {info.get('cutM', 0)} m"
                     f"{'' if levels is not None else '; sea level only'}")
        log.info("[GEN] block (%d,%d) of %s in %.2fs (%.2f on the GPU thread): %.0f..%.0f m, %.0f%% land%s", job.bi, job.bj, w.id, dt, gpu, d["min"],
                 d["max"], d["land"] * 100, water)
        job.source = "generated"

    def _networks_for(self, w: World):
        """The networks this world asks for, when others are loaded."""
        want = (w.settings.precision, w.settings.decoder)
        if want == (self.precision, self.decoder):
            return
        had = (self.precision, self.decoder)
        self.precision, self.decoder = want
        try:
            self._load_networks()
        except Exception:
            self.precision, self.decoder = had  # the loaded ones are still these
            raise

    def _ensure_pipeline(self, w: World):
        if w.pipeline is None:
            if self.nets is None:
                raise RuntimeError(self.error or "the networks are not loaded")
            self._networks_for(w)  # the job that opened the world may have failed
            w.pipeline = self._make_pipeline(w)
            w.state = "ready"

    # --- fine ground (terrainsr.py): 7.5 m units near the aircraft, from finished blocks --------------------------------

    def _run_fine(self, w: World, job: Job):
        if w.store.has_fine(job.bi, job.bj):
            job.source = "disk"
            return
        t = time.perf_counter()
        ground = terrainsr.window(w.store.read, job.bi, job.bj)
        if ground is None:
            raise RuntimeError(f"fine unit ({job.bi},{job.bj}): its blocks are not generated")
        sea = np.zeros((blocks.SAMPLES, blocks.SAMPLES), np.float32)

        def levels_of(bi, bj):
            levels = w.store.read_levels(bi, bj) if w.hydro is not None else None
            return sea if levels is None else levels

        def rivers_of(bi, bj):
            data = w.store.read_rivers_bytes(bi, bj) if w.hydro is not None else None
            return (valleys.unpack_lines(data), w.store.read(bi, bj)) if data else None

        levels = terrainsr.window(levels_of, job.bi, job.bj)
        rivers = {k: rivers_of(*k) for k in terrainsr.blocks_needed(job.bi, job.bj)}
        unit = terrainsr.Unit(ground, levels, {k: r for k, r in rivers.items() if r}, job.bi, job.bj, w.spacing, w.seed & 0x7FFFFFFF,
                              w.settings.vertical_exaggeration)
        fine = None
        if terrainsr.needs_net(unit):
            if self.fine_net is None:
                self.fine_net = terrainsr.Net(self.settings.get("provider", "dml"))
                log.info("[FINE] TerrainSR loaded in %.1fs", self.fine_net.seconds)
            # self.fine_net again on each try: a lost device loads a new one
            fine = self._checked(w, f"fine unit ({job.bi},{job.bj})",
                                 lambda: self.fine_net(unit.ground, job.bi, job.bj, w.seed & 0x7FFFFFFF, w.spacing))
        return functools.partial(self._finish_fine, w, job, unit, fine, t, time.perf_counter() - t)

    def _finish_fine(self, w: World, job: Job, unit, fine, t: float, gpu: float):
        h, h15, levels = terrainsr.finish(unit, fine, w.gullies)
        if not (np.isfinite(h).all() and np.isfinite(h15).all() and (levels is None or np.isfinite(levels).all())):
            raise RuntimeError("finishing the fine unit gave non-finite heights; nothing saved")
        with self.fine_lock:  # the airfields' thread holds it while it publishes them
            i0, j0 = terrainsr.origin(job.bi, job.bj)
            bare = h15
            levels = w.air.behind_dams(levels, i0, j0, 0.5)
            h, h15 = (w.air.shape_fine(a, job.bi, job.bj, i0, j0, step, levels) for a, step in ((h, 0.25), (h15, 0.5)))
            levels = roads.dry_out(bare, h15, levels, np.minimum(ndimage.minimum_filter(h, 5)[::2, ::2], h15))
            near = {(a, b): w.store.read_fine(a, b) for a in range(job.bi - 1, job.bi + 2) for b in range(job.bj - 1, job.bj + 2)}
            worst = max(terrainsr.lean(x, lambda a, b: near[a, b] and near[a, b][k], job.bi, job.bj) for k, x in enumerate((h, h15)))
            with self.cond:
                if self.world is not w:
                    raise WorldClosed("the world was closed while generating")
                w.store.write_fine(job.bi, job.bj, h, h15, levels, unit.river_bytes())
        with self.done_lock:
            self.stats["fine"] = self.stats.get("fine", 0) + 1
            self.stats["fineSeconds"] = round(self.stats.get("fineSeconds", 0.0) + gpu, 3)
        log.info("[FINE] unit (%d,%d) of %s in %.2fs (%.2f on the GPU thread)%s; %.0f..%.0f m, edges moved up to %.3f m", job.bi,
                 job.bj, w.id, time.perf_counter() - t, gpu, "" if fine is not None else ", all water", float(h.min()), float(h.max()), worst)
        job.source = "generated"

    def queue_fine(self, w: World):
        """The fine units around the start point, once it and their blocks are there (asked for by /pregen)."""
        radius = w.fine_radius
        if not radius or w.spawn is None or not (w.pregen and w.pregen["state"] == "done"):
            return
        w.fine_radius = 0.0
        # Whole 30 m tiles (2 x 2 units): the game takes a tile's fine ground all at once.
        units = [k for k in terrainsr.near_tiles(w.spawn["x"], w.spawn["z"], radius, w.spacing)
                 if not w.store.has_fine(*k) and all(w.store.has(*b) for b in terrainsr.blocks_needed(*k))]
        for n, (u, v) in enumerate(units):
            self.block_job(w, u, v, PRIO_PREGEN, order=-1000.0 + n, kind="fine")
        if units:
            log.info("[FINE] %s: %d unit(s) within %.1f km of the start queued", w.id, len(units), radius / 1000)

    def _run_hydro(self, w: World, job: Job):
        if w.hydro is None or w.hydro.has(job.bi, job.bj):
            job.source = "disk"
            return
        self._ensure_pipeline(w)
        self._hydro_tile(w, job.bi, job.bj)
        job.source = "generated"

    def _hydro_tile(self, w: World, u: int, v: int):
        """Computes hydrology tile (u, v) from the coarse map of its window (and keeps the map units the window holds)."""
        import torch

        a0, a1, b0, b1 = hydrology.window_of(u, v)
        t = time.perf_counter()

        def make():
            with torch.no_grad():
                c = w.pipeline.coarse[:, a0:a1, b0:b1]
            c = c.detach().float().cpu()
            m = (c[:-1] / c[-1:]).numpy().astype(np.float64)
            return np.stack([np.sign(m[0]) * m[0] * m[0], np.sign(m[1]) * m[1] * m[1], m[2], m[3], m[4], m[5]])

        win = self._checked(w, f"hydrology window ({u},{v})", make, lambda a: a[0])
        t1 = time.perf_counter()
        tile = hydrology.compute_tile(w.layout, u, v, win)
        with self.cond:
            if self.world is not w:
                raise WorldClosed("the world was closed while generating")
        w.hydro.put(u, v, tile)
        n = maptiles.UNIT
        units = 0
        for uu in range(-(-a0 // n), a1 // n):
            for vv in range(-(-b0 // n), b1 // n):
                if w.map.unit(uu, vv) is None:
                    r, c = uu * n - a0, vv * n - b0
                    sub = win[:, r:r + n, c:c + n]
                    w.map.put_unit(uu, vv, np.stack([sub[0], sub[2], sub[4], sub[1], sub[3], sub[5]]))
                    units += 1
        kinds = tile["kind"]
        lakes = [lk for lk in tile["lakes"] if lk["owner"]]
        log.info("[HYDRO] tile (%d,%d) of %s: coarse map %.1fs, drainage %.1fs; %d river cell(s) (%d intermittent), "
                 "%d lake(s) (%d closed, %d dry), largest %.0f m3/s%s", u, v, w.id, t1 - t, time.perf_counter() - t1,
                 int(((kinds & hydrology.RIVER) > 0).sum()), int(((kinds & hydrology.INTERMITTENT) > 0).sum()),
                 len(lakes), sum(lk["kind"] == "closed" for lk in lakes), sum(lk["kind"] == "playa" for lk in lakes),
                 float(np.nanmax(np.where((kinds & hydrology.SEA) > 0, 0.0, tile["q"]))),
                 f"; {units} map unit(s) kept" if units else "")
        self.stats["hydroTiles"] = self.stats.get("hydroTiles", 0) + 1

    # --- regions (drainage.py): where the rivers and lakes of 8 x 8 blocks run ---------------------------------------

    def _region_step(self, w: World, u: int, v: int):
        """Everything the plan of region (u, v) needs, then the plan: for a block that waits for it."""
        if w.plans.has_region(u, v):
            return
        self._ensure_pipeline(w)
        for a, b in w.hydro.missing(*drainage.cells_needed(u, v)):
            self._hydro_tile(w, a, b)
        missing = w.plans.missing_ground(u, v)
        total = drainage.TILES
        try:
            for k, (a, b) in enumerate(missing):
                w.planning = (total - len(missing) + k, total)
                self._ground_tile(w, a, b)
            w.planning = (total, total)
            self._make_region(w, u, v)
        finally:
            w.planning = None

    def _make_region(self, w: World, u: int, v: int):
        """The river plan of a region whose ground is there (CPU only). The GPU thread waits here when a block needs a plan
        that a finisher is making."""
        with self.region_lock:
            if self.world is not w:
                raise WorldClosed("the world was closed while generating")
            if not w.plans.has_region(u, v):
                self._plan_region(w, u, v)

    def _plan_region(self, w: World, u: int, v: int):
        t = time.perf_counter()
        plan = drainage.make_region(w.plans, w.hydro, w.layout, u, v)
        i = plan["info"]
        log.info("[REGION] (%d,%d) of %s in %.1fs: %d km of rivers (largest %.0f m3/s), %d lake(s) (%.0f km2), %d border "
                 "crossing(s); %d river(s) lost at the border, %d terminal lake(s), %d climbing", u, v, w.id,
                 time.perf_counter() - t, i["riverKm"], i["largest"], i["lakes"], i["lakeKm2"], i["gates"],
                 i["lostExits"], i["sinks"], i["climbs"])
        self.stats["regions"] = self.stats.get("regions", 0) + 1

    def _ground_tile(self, w: World, a: int, b: int):
        """The 240 m ground of a tile: the valley floors of the 30 m ground the blocks will have, decoded here. (The latents'
        own 240 m channel costs nothing but lies 30 m off either way, so rivers planned on it ran beside the valleys.)"""
        i0, j0 = drainage.ground_start(a) * drainage.CELL, drainage.ground_start(b) * drainage.CELL
        t = time.perf_counter()
        elev = self._tile_ground(w, a, b)
        self._survey(w, a, b, elev)
        w.plans.put_ground(a, b, w.layout.plan_ground(elev, i0, j0))
        self.stats["groundTiles"] = self.stats.get("groundTiles", 0) + 1
        log.info("[REGION] ground tile (%d,%d) of %s in %.1fs: %.0f..%.0f m", a, b, w.id, time.perf_counter() - t,
                 float(elev.min()), float(elev.max()))

    def _tile_ground(self, w: World, a: int, b: int) -> np.ndarray:
        """The model's 30 m heights of a ground tile."""
        import torch

        n = drainage.GROUND * drainage.CELL
        i0, j0 = drainage.ground_start(a) * drainage.CELL, drainage.ground_start(b) * drainage.CELL

        def make():
            with torch.no_grad():
                return w.pipeline.get(i0, j0, i0 + n, j0 + n, with_climate=False)["elev"].detach().float().cpu().numpy()

        elev = self._checked(w, f"ground tile ({a},{b})", make)
        with self.cond:
            if self.world is not w:
                raise WorldClosed("the world was closed while generating")
        return elev

    @staticmethod
    def _survey(w: World, a: int, b: int, elev: np.ndarray):
        """Keeps a tile's ground for the airfields. (Worlds made before them have none: it is decoded again, in the background.)"""
        i0, j0 = drainage.ground_start(a) * drainage.CELL, drainage.ground_start(b) * drainage.CELL
        w.plans.put_survey(a, b, w.layout.plain_ground(elev, i0, j0))

    def _run_region(self, w: World, job: Job):
        """A region's plan a couple of tiles at a time: the rest goes back to the queue, behind what the flight wants."""
        if w.plans is None or w.plans.has_region(job.bi, job.bj):
            job.source = "disk"
            return
        job.source = "generated"
        left = 2
        self._ensure_pipeline(w)
        job.again = False
        for step, missing in ((self._hydro_tile, w.hydro.missing(*drainage.cells_needed(job.bi, job.bj))),
                              (self._ground_tile, w.plans.missing_ground(job.bi, job.bj))):
            for a, b in missing:
                if left == 0:
                    job.again = True
                    return None
                step(w, a, b)
                left -= 1
        return functools.partial(self._make_region, w, job.bi, job.bj)

    def civ_job(self, w: World, u: int, v: int) -> int:
        """Queues a region's settlements and roads. They have a thread of their own: no GPU, and the flight's blocks do not wait."""
        with self.cond:
            if (u, v) not in w.civ.waiting:
                w.civ.waiting.add((u, v))
                self.civ_queue.put((w, u, v))
        return 1

    def _civ_worker(self):
        cpu.lowest_thread_priority()
        while True:
            w, u, v = self.civ_queue.get()
            try:
                if self.world is w:
                    self._make_civ(w, u, v)
            except Exception as e:
                w.civ.failed[u, v] = str(e)
                log.error("[CIV] region (%d,%d) of %s failed: %s\n%s", u, v, w.id, e, traceback.format_exc())
            finally:
                with self.cond:
                    w.civ.waiting.discard((u, v))
                w.map.bump()

    def _make_civ(self, w: World, u: int, v: int):
        p = w.civ.make(w, u, v)
        s = p["settlements"]
        log.info("[CIV] region (%d,%d) of %s in %.1fs: %d cities, %d towns, %d villages, %d roads, %d airports asked for%s", u, v,
                 w.id, p["info"]["seconds"], *(sum(q["tier"] == t for q in s) for t in ("city", "town", "village")), len(p["roads"]),
                 sum(q["airport"] is not None for q in s),
                 "".join(f"; {n} {what}" for what, n in (("cities without land", p["info"]["lostCities"]),
                                                         ("city roads cut off", p["info"]["brokenRoads"])) if n))

    # --- airfields (civ/airfields.py): sites and levelled ground ------------------------------------------------------------

    def _air_worker(self):
        """Chooses the airfields of the regions the flight has blocks in, as soon as what they need is there. Blocks never wait for them:
        those that are there already are levelled afterwards."""
        cpu.lowest_thread_priority()
        while True:
            time.sleep(AIR_STEP_S)
            w = self.world
            for u, v in w.air.waiting() if w is not None and w.state == "ready" else ():
                if self.world is not w:
                    break
                try:
                    if self._air_step(w, u, v):
                        w.air.done(u, v)
                except OSError as e:  # a file somebody holds open: again at the next step, for a while
                    w.air.trouble[u, v] = w.air.trouble.get((u, v), 0) + 1
                    if w.air.trouble[u, v] == 1:
                        log.warning("[AIR] region (%d,%d) of %s: %s; trying again", u, v, w.id, e)
                    if w.air.trouble[u, v] >= 30:
                        w.air.failed[u, v] = str(e)
                        w.air.done(u, v)
                        log.error("[AIR] region (%d,%d) of %s given up: %s", u, v, w.id, e)
                except Exception as e:
                    w.air.failed[u, v] = str(e)
                    w.air.done(u, v)
                    log.error("[AIR] region (%d,%d) of %s failed: %s\n%s", u, v, w.id, e, traceback.format_exc())

    def _air_step(self, w: World, u: int, v: int) -> bool:
        """One step towards region (u, v)'s airfields: asks for what is missing. True when nothing is left to do."""
        if (u, v) not in w.air.plans:
            if not w.plans.has_region(u, v):
                return False
            civil = w.civ.region(u, v)
            if civil is None:
                if (u, v) in w.civ.failed:
                    raise RuntimeError("its settlements could not be planned")
                civ_draw.request(self, w, u, v)
                return False
            airports = any(p["airport"] for p in civil["settlements"])
            missing = sorted({*(airfields.missing(w.plans, u, v) if airports else ()), *roads.surveyed(w.plans, civil, u, v)})
            if missing:
                if any(w.air.lost.get(k, 0) >= 5 for k in missing):
                    raise RuntimeError("its ground could not be surveyed")
                for a, b in missing:
                    self.block_job(w, a, b, PRIO_MAP, order=1e12, kind="survey", ttl=60.0)  # behind the map and the flight
                return False
            t = time.perf_counter()
            if airports and airfields.survey(w.plans, u, v, 1.0) is None or roads.survey(w.plans, u, v, 1.0, roads.tiles(civil, u, v))[0] is None:
                return False  # a damaged file: surveyed again
            plan = w.air.sites.get((u, v)) or self._choose_airfields(w, u, v, civil)
            t1 = time.perf_counter()
            laid = roads.plan(w.layout, w.plans, civil, plan["fields"], u, v)
            t2 = time.perf_counter()
            with self.fine_lock, self.cond:  # nothing is written meanwhile: whatever comes later follows the plan
                if self.world is not w:
                    return True
                w.air.publish(plan, laid)
            f = plan["fields"]
            log.info("[AIR] region (%d,%d) of %s in %.1fs: %d airfield(s) (%s), %d without a place; cut or filled up to %.0f m, %d with one way in",
                     u, v, w.id, t1 - t, len(f), ", ".join(f"{sum(k['kind'] == n for k in f)} {n}" for n in airfields.TRIES),
                     len(plan["none"]), max((k["cut"] for k in f), default=0.0), sum(k["free"] != 3 for k in f))
            i = laid["info"]
            log.info("[ROADS] region (%d,%d) of %s in %.1fs: %.0f km of roads (%d), %d crossing(s) of its borders; cut or filled up to %.0f m, %d steep, "
                     "%d not on the ground's way", u, v, w.id, t2 - t1, i["km"], len(laid["roads"]), len(laid["stubs"]), i["cut"], i["steep"], i["straight"])
            if laid["villages"]:
                log.info("[VILLAGES] region (%d,%d) of %s: %d laid out with %d houses, %d without room", u, v, w.id, i["villages"], i["houses"], len(i["noRoom"]))
            if i.get("sites"):
                log.info("[SITES] region (%d,%d) of %s: %s; %.0f km of power lines; without room: %s", u, v, w.id, ", ".join(f"{n} {k}" for k, n in i["sites"].items()), i.get("lineKm", 0.0), i.get("siteless") or "none")
            if i.get("rails", {}).get("km"):
                log.info("[RAILS] region (%d,%d) of %s: %s", u, v, w.id, i["rails"])
            if laid["farms"]:
                log.info("[FARMS] region (%d,%d) of %s: %d with %.0f km2 of land in %d fields, %.0f km of dirt roads and %.0f km of tracks between them; %d without room", u, v, w.id, i["farms"], i["farmland"],
                         i["fields"], i.get("branchKm", 0.0), i.get("trackKm", 0.0), i["farmsLost"])
        done = []
        for k in w.air.places(u, v):  # one at a time: the flight's blocks go on in between
            with self.fine_lock, self.cond:
                if self.world is not w:
                    return True
                if w.air.apply_block(*k):
                    done.append(k)
        if done:
            log.info("[AIR] region (%d,%d) of %s: %d block(s) made before were levelled: %s", u, v, w.id, len(done), done)
        w.map.bump()
        return True

    @staticmethod
    def _choose_airfields(w: World, u: int, v: int, civil: dict) -> dict:
        if not any(p["airport"] for p in civil["settlements"]):
            return {"u": u, "v": v, "fields": [], "none": []}

        def wind(z_km):
            x, z, _ = max(((x, z, float(k)) for x, z, k in w.layout.climate.winds(np.array(z_km))), key=lambda t: t[2])
            return float(np.arctan2(x, z))
        return airfields.choose(airfields.survey(w.plans, u, v, w.settings.vertical_exaggeration), w.plans.region(u, v), civil, w.layout, u, v, wind)

    def _prefetch_regions(self, w: World, bi: int, bj: int, near: int = 2):
        """Plans the regions within `near` blocks ahead of time (a new region costs several seconds of GPU)."""
        for u in {drainage.region_of(bi - near), drainage.region_of(bi + near)}:
            for v in {drainage.region_of(bj - near), drainage.region_of(bj + near)}:
                if not w.plans.has_region(u, v):
                    self.block_job(w, u, v, PRIO_PREGEN, order=-1.0, kind="region")

    def _block_plan(self, w: World, bi: int, bj: int, make: bool = True) -> dict | None:
        """The region's plan around a block (valleys.block_plan); None without rivers or, when not to make it, without
        a plan."""
        if w.plans is None:
            return None
        u, v = drainage.region_of(bi), drainage.region_of(bj)
        if make:
            self._region_step(w, u, v)
        plan = w.plans.region(u, v)
        edges = {k: w.plans.edge(*e) for k, e in drainage.region_edges(u, v).items()}
        m = valleys.M
        r, c = drainage.block_start(bi), drainage.block_start(bj)
        ground = w.plans.ground_window(r - m, r + drainage.SIDE + m, c - m, c + drainage.SIDE + m)
        if plan is None or ground is None or any(e is None for e in edges.values()):
            if make:
                raise RuntimeError(f"region ({u},{v}): its files are missing")
            return None
        return valleys.block_plan(plan, edges, ground, bi, bj, w.layout.s.river_size, w.spacing)

    def _run_lowres(self, w: World, job: Job):
        if w.store.has(job.bi, job.bj) or w.store.has_lowres(job.bi, job.bj):
            job.source = "disk"
            return
        self._ensure_pipeline(w)
        t = time.perf_counter()
        low = self._checked(w, f"lowres ({job.bi},{job.bj})", lambda: self._lowres(w, job.bi, job.bj))
        with self.cond:
            if self.world is not w:
                raise WorldClosed("the world was closed while generating")
            w.store.write_lowres(job.bi, job.bj, low)
        self.stats["lowres"] = self.stats.get("lowres", 0) + 1
        log.info("[GEN] lowres (%d,%d) of %s from latents in %.2fs: %.0f..%.0f m", job.bi, job.bj, w.id,
                 time.perf_counter() - t, float(low.min()), float(low.max()))
        job.source = "latent"

    def _run_mapcoarse(self, w: World, job: Job):
        """48 x 48 coarse cells for the map: elevation (m), temperature, rain, p5 (m), seasonality, rain variability."""
        if w.map.unit(job.bi, job.bj) is not None:
            job.source = "disk"
            return
        self._ensure_pipeline(w)
        import torch

        u, v, n = job.bi, job.bj, maptiles.UNIT
        t = time.perf_counter()
        def make():
            with torch.no_grad():
                c = w.pipeline.coarse[:, u * n:(u + 1) * n, v * n:(v + 1) * n]
            c = c.detach().float().cpu()
            m = (c[:-1] / c[-1:]).numpy()
            return np.stack([np.sign(m[0]) * m[0] * m[0], m[2], m[4], np.sign(m[1]) * m[1] * m[1], m[3], m[5]])

        arr = self._checked(w, f"map unit ({u},{v})", make, lambda a: a[0])
        with self.cond:
            if self.world is not w:
                raise WorldClosed("the world was closed while generating")
        w.map.put_unit(u, v, arr)
        log.info("[MAP] coarse unit (%d,%d) of %s in %.2fs", u, v, w.id, time.perf_counter() - t)
        job.source = "generated"

    def map_job(self, w: World, kind: str, a: int, b: int) -> int:
        """Queues map work at the lowest priority, newest first. Returns 1 if it is (now) waiting, else 0."""
        with self.cond:
            job = self.pending.get((w.id, kind, a, b))
        if job is not None and job.taken:
            return 1
        self.block_job(w, a, b, PRIO_MAP, order=-time.time(), kind=kind, ttl=MAP_JOB_TTL)
        self._trim_map_queue()
        return 1

    def cancel_map(self, world_id: str) -> int:
        """The map was closed: its queued work leaves the queue now (a job also wanted by the flight or the
        pre-generation stays). The job already running finishes."""
        with self.cond:
            keep, drop = [], []
            for e in self.queue:
                (drop if e[0] == PRIO_MAP and e[3].world_id == world_id else keep).append(e)
            if not drop:
                return 0
            self.queue = keep
            heapq.heapify(self.queue)
            alive = {id(e[3]) for e in keep}
            n = 0
            for e in drop:
                job = e[3]
                if id(job) in alive or job.taken or job.done.is_set():
                    continue
                job.error = "dropped (the map was closed)"
                job.done.set()
                key = (job.world_id, job.kind, job.bi, job.bj)
                if self.pending.get(key) is job:
                    del self.pending[key]
                n += 1
        if n:
            log.info("[MAP] closed: %d queued map job(s) dropped", n)
        return n

    def _trim_map_queue(self):
        """Keeps the newest MAP_QUEUE_CAP map jobs (one entry each); the rest leave the queue. No version bump: the map
        client asks again for tiles that are still not final every few seconds (without `since`), queueing them again."""
        with self.cond:
            entries = [e for e in self.queue if e[0] == PRIO_MAP and not e[3].taken and not e[3].done.is_set()]
            entries.sort(key=lambda e: e[1])  # most negative order = newest first
            seen, drop = set(), []
            for e in entries:
                if id(e[3]) in seen or len(seen) >= MAP_QUEUE_CAP:
                    drop.append(e)
                else:
                    seen.add(id(e[3]))
            if not drop:
                return
            dropped = {id(e) for e in drop}
            self.queue = [e for e in self.queue if id(e) not in dropped]
            heapq.heapify(self.queue)
            alive = {id(e[3]) for e in self.queue}
            for e in drop:
                job = e[3]
                if id(job) in alive or job.done.is_set():
                    continue  # still queued: newer map entry, the flight or the pre-generation
                job.error = "dropped (the map view moved on)"
                job.done.set()
                key = (job.world_id, job.kind, job.bi, job.bj)
                if self.pending.get(key) is job:
                    del self.pending[key]

    def _lowres(self, w: World, bi: int, bj: int) -> np.ndarray:
        """The block's LOWRES^2 grid (every LOW_STEP native px) from the latents' low-frequency channel, without decoding.
        Latent pixel p is centred on native pixel 8p + 3.5 (bilinear resize, align_corners=False in laplacian_decode)."""
        from scipy import ndimage
        import torch

        lc = int(self.config.get("latent_compression", 8))
        i0, j0 = blocks.origin(bi, bj)
        r0 = i0 // lc - 1
        c0 = j0 // lc - 1
        span = blocks.BLOCK // lc + 3
        with torch.no_grad():
            lat = w.pipeline.latents[:, r0:r0 + span, c0:c0 + span]
        lat = lat.detach().float().cpu()
        norm = (lat[:-1] / lat[-1:]).numpy()
        lowfreq = norm[4] * 38.6 - 31.4  # LOWFREQ_STD / MEAN of WorldPipeline._compute_elev; sqrt-elevation space
        k = np.arange(blocks.LOWRES, dtype=np.float64)
        rows = (i0 + k * blocks.LOW_STEP - (lc - 1) / 2.0) / lc - r0
        cols = (j0 + k * blocks.LOW_STEP - (lc - 1) / 2.0) / lc - c0
        rr, cc = np.meshgrid(rows, cols, indexing="ij")
        sq = ndimage.map_coordinates(lowfreq.astype(np.float64), [rr, cc], order=1, mode="nearest")
        bp = self._block_plan(w, bi, bj, make=False)  # its lakes when the region is planned already: never waits for it
        return w.layout.finish_grid((np.sign(sq) * sq * sq).astype(np.float32), i0, j0, blocks.LOW_STEP, bp)

    def _generate(self, w: World, bi: int, bj: int):
        """(region plan around the block or None, the model's heights with block_pad samples around) of a block."""
        return self._checked(w, f"block ({bi},{bj})", lambda: self._get(w, bi, bj), lambda a: a[1])

    def _checked(self, w: World, what: str, make, elev_of=lambda a: a):
        """Runs a generation; if the GPU device was lost or the result cannot be real, loads the networks again and
        makes a new pipeline (its cached coarse map and latents may be the GPU's garbage too), then tries once more.
        A second bad result fails the job (nothing is saved; the game asks again later)."""
        for attempt in (0, 1):
            try:
                out = make()
            except Exception as e:
                if attempt or not any(m in str(e).lower() for m in DEVICE_LOST_MARKERS):
                    raise
                log.warning("[GPU] the GPU device was lost during %s (%s): loading the networks again", what, e)
            else:
                bad = implausible(elev_of(out), w.settings.vertical_exaggeration)
                if bad is None:
                    return out
                if attempt:
                    raise RuntimeError(f"{what}: the GPU returned {bad} again; nothing saved")
                log.warning("[GPU] %s: the GPU returned %s (a GPU fault?): dropping the pipeline's cache and loading "
                            "the networks again", what, bad)
            self.stats["gpuRecoveries"] = self.stats.get("gpuRecoveries", 0) + 1
            self.migraphx = False  # its driver context may not survive a reset; DirectML makes a new device
            self._load_networks()
            w.pipeline = self._make_pipeline(w)
        raise AssertionError("unreachable")

    def _get(self, w: World, bi: int, bj: int):
        import torch

        bp = self._block_plan(w, bi, bj)
        i0, j0 = blocks.origin(bi, bj)
        n = blocks.SAMPLES
        pad = w.layout.block_pad
        with torch.no_grad():
            out = w.pipeline.get(i0 - pad, j0 - pad, i0 + n + pad, j0 + n + pad, with_climate=False)
        elev = out["elev"].detach().float().cpu().numpy()
        if elev.shape != (n + 2 * pad, n + 2 * pad):
            raise RuntimeError(f"pipeline returned {elev.shape}, expected {(n + 2 * pad, n + 2 * pad)}")
        return bp, elev

    def _finish(self, job: Job):
        with self.done_lock:
            self._account(job)

    def _account(self, job: Job):
        w = self.world
        if job.kind in ("block", "lowres", "mapcoarse", "hydro", "region", "fine", "survey"):
            key = (job.world_id, job.kind, job.bi, job.bj)
            with self.cond:
                if self.pending.get(key) is job:
                    del self.pending[key]
            if w is not None and w.id == job.world_id and not job.error:
                w.map.bump()
        if job.kind == "survey" and job.error and not job.error.startswith("dropped") and w is not None and w.id == job.world_id:
            w.air.lost[job.bi, job.bj] = w.air.lost.get((job.bi, job.bj), 0) + 1
        if job.kind == "block" and w is not None and w.id == job.world_id:
            p = w.pregen
            if p is not None and (job.bi, job.bj) in p["waiting"]:
                p["waiting"].discard((job.bi, job.bj))
                if job.error:
                    p["failed"] += 1
                else:
                    p["done"] += 1
                if not p["waiting"]:
                    p["state"] = "done"
                    p["seconds"] = time.time() - p["started"]
                    log.info("[PREGEN] %s: %d blocks ready, %d failed, in %.1fs", w.id, p["done"], p["failed"],
                             p["seconds"])
            if w.spawn is None:
                try:
                    self._try_spawn(w)
                except Exception as e:
                    log.warning("[SPAWN] search failed: %s", e)
            self.queue_fine(w)
        job.done.set()
        if job.again and not job.error and w is not None and w.id == job.world_id and job.wanted_until > time.time():
            ttl = None if job.wanted_until == float("inf") else job.wanted_until - time.time()
            self.block_job(w, job.bi, job.bj, PRIO_PREGEN if ttl is None else PRIO_MAP,
                           order=-1.0 if ttl is None else -time.time(), kind=job.kind, ttl=ttl)

    def _try_spawn(self, w: World):
        """Nearest block first: the first one with good land (1 km of land around a flat point) gives the spawn. Once
        the pre-generation is done without one, the best small patch of land anywhere in it is taken, else water."""
        radius = w.pregen["radius"] if w.pregen else 0  # under done_lock: the finishers and /pregen all come here
        for bi, bj in blocks.ring_order(radius):
            if (bi, bj) in w.no_land:
                continue
            elev = w.store.read(bi, bj)
            if elev is None:
                return  # a nearer block is not there yet
            s = blocks.find_spawn(elev, bi, bj, w.spacing)
            if s is None:
                w.no_land.add((bi, bj))
                continue
            return self._set_spawn(w, s, "land")
        if not (w.pregen and w.pregen["state"] == "done"):
            return
        best = None
        for bi, bj in blocks.ring_order(radius):
            elev = w.store.read(bi, bj)
            s = None if elev is None else blocks.find_spawn(elev, bi, bj, w.spacing, land_window_px=5, min_height=3.0)
            if s is not None and (best is None or s["score"] < best["score"]):
                best = s
        if best is not None:
            return self._set_spawn(w, best, "small island")
        s = {"x": 0.0, "z": 0.0, "height": 0.0, "slope": 0.0, "heading": 0.0, "block": [0, 0], "distanceKm": 0.0,
             "water": True}
        self._set_spawn(w, s, f"no land within {radius} blocks: over water")

    def _set_spawn(self, w: World, s: dict, what: str):
        s.setdefault("water", False)
        s.update(seed=w.seed, key=w.store.key, kind=what)
        with self.cond:
            if self.world is not w:
                return
            w.spawn = s
            w.store.write_spawn(s)
        log.info("[SPAWN] %s: %s at (%.1f, %.1f) km, %.0f m, slope %.1f%%, heading %.0f", w.id, what, s["x"] / 1000,
                 s["z"] / 1000, s["height"], s["slope"] * 100, s["heading"])

    # --- requests --------------------------------------------------------------------------------------------------

    def open_world(self, world_id: str, seed: int, folder: str, settings: WorldSettings | None = None,
                   client_key: str = "", gullies: bool = True, civil: civ.Options = civ.Options()) -> World:
        settings = settings or WorldSettings()
        key = blocks.key_for(seed, self.decoder_tile, self.decoder_stride)
        key.update(generator=settings.digest(), client=str(client_key), spacing=settings.spacing)
        with self.cond:
            w = self.world
            if (w is not None and w.id == world_id and w.seed == int(seed) and Path(folder) == w.store.world_folder
                    and w.store.key == key and w.gullies == gullies and w.civ.options == civil):
                return w
            if w is not None:
                self._drop_jobs(w.id)
            # Inside the lock: a block of the previous world can't be written after this one cleaned the folder.
            self.world = w = World(world_id, seed, folder, key, settings, gullies, civil)
        log.info("[WORLD] %s opened (seed %d, folder %s)%s", world_id, w.seed, folder,
                 f"; {w.removed} stale file(s) removed" if w.removed else "")
        log.info("[WORLD] %s settings: %s", world_id, settings.describe())
        self._push(Job("open", world_id), PRIO_WORLD)
        return w

    def close_world(self):
        with self.cond:
            w, self.world = self.world, None
            if w is not None:
                self._drop_jobs(w.id)
        if w:
            log.info("[WORLD] %s closed", w.id)

    def _drop_jobs(self, world_id: str) -> None:
        """Under self.cond: forget the queued work of a world that is closing; anyone waiting on it gets an error."""
        keep = []
        for e in self.queue:
            job = e[3]
            if job.world_id == world_id and not job.taken:
                if not job.done.is_set():
                    job.error = "the world was closed"
                    job.done.set()
            else:
                keep.append(e)
        self.queue = keep
        heapq.heapify(self.queue)
        for k in [k for k in self.pending if k[0] == world_id]:
            if not self.pending[k].taken:
                del self.pending[k]

    def block_job(self, w: World, bi: int, bj: int, prio: int, order: float | None = None, kind: str = "block",
                  ttl: float | None = None) -> Job:
        """Queues (or finds) the job making a block (kind "block") or its low-resolution grid ("lowres"). order sorts jobs
        of one priority: the client passes its distance to the block, nearest first; default: distance from the origin.
        ttl: seconds the asker still wants it (a waiting request, the map); None = until the world closes (pre-generation)."""
        with self.cond:
            job = self.pending.get((w.id, kind, bi, bj))
            fresh = job is None
            if fresh:
                job = Job(kind, w.id, bi, bj)
                self.pending[(w.id, kind, bi, bj)] = job
            until = float("inf") if ttl is None else time.time() + ttl
            job.wanted_until = until if fresh else max(job.wanted_until, until)
        self._push(job, prio, float(bi * bi + bj * bj) if order is None else float(order))  # a second entry raises the priority
        return job

    def start_pregen(self, w: World, radius: int, fine_km: float = 0.0) -> dict:
        with self.done_lock:
            w.fine_radius = max(0.0, min(float(fine_km), 20.0)) * 1000.0
            status = self._start_pregen(w, radius)
            self.queue_fine(w)
            return status

    def _start_pregen(self, w: World, radius: int) -> dict:
        radius = max(0, min(int(radius), 16))
        order = blocks.ring_order(radius)
        waiting = set()
        done = 0
        for bi, bj in order:
            if w.store.has(bi, bj):
                done += 1
            else:
                waiting.add((bi, bj))
        w.pregen = {"radius": radius, "total": len(order), "done": done, "failed": 0, "waiting": waiting,
                    "state": "running" if waiting else "done", "started": time.time(), "seconds": 0.0}
        for bi, bj in order:
            if (bi, bj) in waiting:
                self.block_job(w, bi, bj, PRIO_PREGEN)
        log.info("[PREGEN] %s: %d blocks within radius %d, %d already on disk", w.id, len(order), radius, done)
        if not waiting and w.spawn is None:
            self._try_spawn(w)
        return self.pregen_status(w)

    def _watch_memory(self):
        """Notices when the networks no longer fit on the card beside the game: Windows then keeps them in system memory and
        everything takes 10 times longer, which looked like a hang. (Normally the system memory part is only DirectML's
        copy of the weights, less than what the card holds.)"""
        try:
            memory = gpu.ProcessMemory(os.getpid())
        except OSError:
            return
        while True:
            time.sleep(5)
            m = memory.read()
            if m is None:
                continue
            self.gpu_memory = m
            slow = m[0] + m[1] > 1000 and m[1] > m[0]
            if slow != self.slow_memory:
                self.slow_memory = slow
                if slow:
                    log.warning("[GPU] the card's memory is full: %.1f GB of the generator's memory sits in system memory (%.1f GB on "
                                "the card), generating is about 10 times slower. Close other programs that use the GPU, then "
                                "restart the game", m[1] / 1024, m[0] / 1024)
                else:
                    log.info("[GPU] the generator is back on the card (%.1f GB there, %.1f GB in system memory)", m[0] / 1024,
                             m[1] / 1024)

    def pregen_status(self, w: World) -> dict:
        p = w.pregen
        if p is None:
            return {"state": "idle", "total": 0, "done": 0, "failed": 0, "spawn": w.spawn is not None}
        return {"state": p["state"], "radius": p["radius"], "total": p["total"], "done": p["done"],
                "failed": p["failed"], "seconds": round(p["seconds"] or (time.time() - p["started"]), 1),
                "spawn": w.spawn is not None, "worldState": w.state, "planning": w.planning,
                "slowMemory": self.slow_memory}

    def health(self) -> dict:
        w = self.world
        with self.cond:
            queued = sum(1 for e in self.queue if not e[3].taken and not e[3].done.is_set())
        return {
            "ok": True, "version": VERSION, "api": API, "pid": os.getpid(), "parentPid": self.args.parent_pid,
            "state": self.state, "error": self.error,
            "profile": self.profile.name, "precision": self.precision, "decoder": self.decoder, "device": self.settings.get("provider", "dml"),
            "loadSeconds": self.load_seconds, "uptime": round(time.time() - self.started, 1), "queue": queued,
            "block": blocks.BLOCK, "spacing": self.spacing,
            "world": None if w is None else {"id": w.id, "seed": w.seed, "state": w.state, "spawn": w.spawn is not None,
                                             "spacing": w.spacing, "settings": w.digest},
            "stats": self.stats, "activity": self.activity(), "slowMemory": self.slow_memory,
            "gpuMemoryMb": None if self.gpu_memory is None else [round(x) for x in self.gpu_memory],
        }


class LocalServer(ThreadingHTTPServer):
    # Windows: SO_REUSEADDR would let a second server bind the same port; refuse instead.
    allow_reuse_address = False
    daemon_threads = True


def make_handler(server: Server):
    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, fmt, *args):  # the game polls; keep the log for what matters
            pass

        def _json(self, code: int, obj) -> None:
            data = json.dumps(obj).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def _body(self) -> dict:
            n = int(self.headers.get("Content-Length") or 0)
            return json.loads(self.rfile.read(n) or b"{}") if n else {}

        def _world(self, world_id: str | None):
            w = server.world
            if w is None or (world_id and w.id != world_id):
                self._json(409, {"error": f"world {world_id!r} is not open", "open": w.id if w else None})
                return None
            return w

        def do_GET(self):
            try:
                url = urlparse(self.path)
                q = {k: v[0] for k, v in parse_qs(url.query).items()}
                if url.path == "/health":
                    return self._json(200, server.health())
                if url.path == "/pregen":
                    w = self._world(q.get("world"))
                    return w and self._json(200, server.pregen_status(w))
                if url.path == "/spawn":
                    w = self._world(q.get("world"))
                    if w is None:
                        return
                    return self._json(200, w.spawn) if w.spawn else self._json(404, {"error": "no spawn yet"})
                if url.path == "/block":
                    return self._block(q)
                if url.path == "/lowres":
                    return self._lowres(q)
                if url.path == "/fine":
                    return self._fine(q)
                if url.path == "/water":
                    return self._water(q)
                if url.path == "/climate":
                    return self._climate(q)
                if url.path == "/civ":
                    return self._civ(q)
                if url.path == "/airfields":
                    return self._airfields(q)
                if url.path == "/rivers":
                    return self._rivers(q)
                if url.path == "/map/tile":
                    return self._map_tile(q)
                if url.path == "/map/probe":
                    w = self._world(q.get("world"))
                    if w is None:
                        return
                    with cpu.map_job():
                        value = maptiles.probe(w, float(q["x"]), float(q["z"]), float(q.get("reach", 0.0)))
                    return self._json(200, value)
                if url.path == "/map/info":
                    w = self._world(q.get("world"))
                    return w and self._json(200, {
                        "version": w.map.version, "tile": maptiles.TILE, "maxLevel": maptiles.MAX_LEVEL,
                        "spacing": w.spacing, "layers": list(maptiles.LAYERS), "fullLevels": maptiles.FULL_LEVELS,
                        "lowresLevels": maptiles.LOWRES_LEVELS, "coarseLevels": maptiles.COARSE_LEVELS,
                        "plateSizeKm": w.settings.plate_size_km})
                self._json(404, {"error": f"unknown path {url.path}"})
            except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError):
                pass  # the client stopped waiting (the plugin's short /health probes while the model loads)
            except Exception as e:
                log.error("[HTTP] GET %s failed: %s\n%s", self.path, e, traceback.format_exc())
                self._json(500, {"error": str(e)})

        def _block(self, q: dict):
            w = self._world(q.get("world"))
            if w is None:
                return
            bi, bj = int(q["bi"]), int(q["bj"])
            data = w.store.read_bytes(bi, bj)
            source = "disk"
            if data is None:
                if q.get("wait", "1") == "0":
                    return self._json(404, {"error": "not generated"})
                order = float(q["order"]) if "order" in q else None
                job = server.block_job(w, bi, bj, PRIO_INTERACTIVE, order, ttl=server.args.block_timeout + 5.0)
                if not job.done.wait(server.args.block_timeout):
                    return self._json(504, {"error": "timed out"})
                if job.error:
                    return self._json(500, {"error": job.error})
                data = w.store.read_bytes(bi, bj)
                source = job.source or "generated"
                if data is None:
                    return self._json(500, {"error": "block missing after generation"})
            else:
                server.stats["servedFromDisk"] += 1
            self.send_response(200)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("X-Block-Samples", str(blocks.SAMPLES))
            self.send_header("X-Source", source)
            self.end_headers()
            self.wfile.write(data)

        def _fine(self, q: dict):
            """A unit of fine ground. The blocks under its window are generated first when they are missing."""
            w = self._world(q.get("world"))
            if w is None:
                return
            u, v = int(q["u"]), int(q["v"])
            data, source = w.store.read_fine_bytes(u, v), "disk"
            if data is None:
                if q.get("wait", "1") == "0":
                    return self._json(404, {"error": "not generated"})
                order = float(q.get("order", 0.0))
                end = time.time() + server.args.block_timeout
                ttl = server.args.block_timeout + 5.0
                need = [server.block_job(w, bi, bj, PRIO_INTERACTIVE, order, ttl=ttl)
                        for bi, bj in terrainsr.blocks_needed(u, v) if not w.store.has(bi, bj)]
                for k in range(len(need) + 1):
                    job = need[k] if k < len(need) else server.block_job(w, u, v, PRIO_INTERACTIVE, order, kind="fine", ttl=ttl)
                    if not job.done.wait(max(0.0, end - time.time())):
                        return self._json(504, {"error": "timed out"})
                    if job.error:
                        return self._json(500, {"error": job.error})
                data, source = w.store.read_fine_bytes(u, v), job.source or "generated"
                if data is None:
                    return self._json(500, {"error": "fine unit missing after generation"})
            self.send_response(200)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("X-Block-Samples", str(terrainsr.SAMPLES))
            self.send_header("X-Source", source)
            self.end_headers()
            self.wfile.write(data)

        def _water(self, q: dict):
            """A block's Crest water levels (raw float32, SAMPLES^2, final metres): 204 when they are the plain sea level
            everywhere (or the world has no rivers), 404 while the block is not generated."""
            w = self._world(q.get("world"))
            if w is None:
                return
            bi, bj = int(q["bi"]), int(q["bj"])
            if not w.store.has(bi, bj):
                return self._json(404, {"error": "block not generated"})
            data, state = w.store.read_water_bytes(bi, bj)
            if data is None:
                self.send_response(204)
                self.send_header("Content-Length", "0")
                self.send_header("X-Water", state if w.hydro is not None else "off")
                self.end_headers()
                return
            self.send_response(200)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("X-Block-Samples", str(blocks.SAMPLES))
            self.send_header("X-Water", state)
            self.end_headers()
            self.wfile.write(data)

        def _rivers(self, q: dict):
            """A block's rivers as lines (valleys.pack_lines: row px, column px, level m, width m; downstream): 204 when it
            has none, 404 while the block is not generated."""
            w = self._world(q.get("world"))
            if w is None:
                return
            bi, bj = int(q["bi"]), int(q["bj"])
            if not w.store.has(bi, bj):
                return self._json(404, {"error": "block not generated"})
            data = w.store.read_rivers_bytes(bi, bj)
            self.send_response(204 if data is None else 200)
            if data is not None:
                self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Length", str(len(data or b"")))
            self.end_headers()
            if data is not None:
                self.wfile.write(data)

        def _lowres(self, q: dict):
            """A block's low-resolution grid: from the block itself when it exists (exactly its samples), else from the
            latents (a few times cheaper than decoding). X-Source: full, latent (cached on disk) or generated."""
            w = self._world(q.get("world"))
            if w is None:
                return
            bi, bj = int(q["bi"]), int(q["bj"])
            data, source = w.store.read_lowres_bytes(bi, bj)
            if data is None:
                if q.get("wait", "1") == "0":
                    return self._json(404, {"error": "not generated"})
                order = float(q["order"]) if "order" in q else None
                job = server.block_job(w, bi, bj, PRIO_INTERACTIVE + 1 if q.get("background") else PRIO_INTERACTIVE,
                                       order, kind="lowres", ttl=server.args.block_timeout + 5.0)
                if not job.done.wait(server.args.block_timeout):
                    return self._json(504, {"error": "timed out"})
                if job.error:
                    return self._json(500, {"error": job.error})
                data, source = w.store.read_lowres_bytes(bi, bj)
                if data is None:
                    return self._json(500, {"error": "lowres missing after generation"})
                if job.source == "latent":
                    source = "generated"
            self.send_response(200)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("X-Block-Samples", str(blocks.LOWRES))
            self.send_header("X-Source", source)
            self.end_headers()
            self.wfile.write(data)

        def _climate(self, q: dict):
            """The coarse map's unit (u, v) as it is kept (maptiles.UNIT² cells): elevation, temperature, rain, p5, seasonality
            x 100, rain variability, float32. 404 while it is not made (asking queues it): ask again later."""
            w = self._world(q.get("world"))
            if w is None:
                return
            u, v = int(q["u"]), int(q["v"])
            unit = w.map.unit(u, v)
            if unit is None:
                server.block_job(w, u, v, PRIO_PREGEN, order=-1.0, kind="mapcoarse", ttl=60.0)
                return self._json(404, {"error": "not made yet", "queued": True})
            data = np.ascontiguousarray(unit, dtype="<f4").tobytes()
            self.send_response(200)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def _civ(self, q: dict):
            """A region's settlements, roads and airport requests (civ/settle.py). 404 while it is not planned (asking queues what
            it needs): ask again later."""
            w = self._world(q.get("world"))
            if w is None:
                return
            u, v = int(q["u"]), int(q["v"])
            p = w.civ.region(u, v)
            if p is not None:
                return self._json(200, p)
            if w.plans is None:
                return self._json(404, {"error": "a world without rivers has only its cities", "queued": False})
            queued = civ_draw.request(server, w, u, v)
            return self._json(404, {"error": w.civ.failed.get((u, v), "not planned yet"), "queued": queued > 0})

        def _airfields(self, q: dict):
            """The airfields of the regions chosen so far, and the blocks and fine units they changed since version `since` (0: since the world
            was opened): whoever has those in memory reads them again."""
            w = self._world(q.get("world"))
            if w is None:
                return
            if w.plans is not None and "x" in q and "z" in q:  # where the flight is: its blocks may all come from the disk
                region = drainage.N * drainage.CELL
                at = lambda metres: int((metres / w.spacing - drainage.region_start(0) * drainage.CELL) // region)
                x, z, near = float(q["x"]), float(q["z"]), 0.1 * region * w.spacing
                for u, v in {(at(-z + i * near), at(x + j * near)) for i in (-1, 1) for j in (-1, 1)}:
                    if w.plans.has_region(u, v):
                        w.air.want(u, v)
            return self._json(200, w.air.news(int(q.get("since", 0))))

        def _map_tile(self, q: dict):
            """A map tile: raw RGB, TILE x TILE, rows south to north. 304 when nothing changed since `since` (the map
            version the client saw for this tile, which was not final then)."""
            w = self._world(q.get("world"))
            if w is None:
                return
            layer = q.get("layer", "terrain")
            if layer not in maptiles.LAYERS:
                return self._json(400, {"error": f"unknown layer {layer!r}"})
            level, tx, ty = int(q["level"]), int(q["tx"]), int(q["ty"])
            version = w.map.version
            if q.get("since") is not None and int(q["since"]) == version:
                self.send_response(304)
                self.send_header("Content-Length", "0")
                self.send_header("X-Version", str(version))
                self.end_headers()
                return
            t = time.perf_counter()
            with cpu.map_job():  # lowest-priority thread, a few at a time: the game keeps its cores
                out = maptiles.render(server, w, layer, level, tx, ty)
            data = out["rgb"]
            self.send_response(200)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("X-Tile", str(maptiles.TILE))
            self.send_header("X-Quality", out["quality"])
            self.send_header("X-Final", "1" if out["final"] else "0")
            self.send_header("X-Queued", str(out["queued"]))
            self.send_header("X-Version", str(version))
            self.send_header("X-Render-Ms", f"{(time.perf_counter() - t) * 1000:.0f}")
            self.end_headers()
            self.wfile.write(data)

        def do_POST(self):
            try:
                url = urlparse(self.path)
                body = self._body()
                if url.path == "/world/open":
                    settings = WorldSettings.from_json(body.get("settings"))
                    w = server.open_world(str(body["id"]), int(body["seed"]), str(body["folder"]), settings,
                                          str(body.get("genKey", "")), bool(body.get("gullies", True)),
                                          civ.Options.from_json(body.get("civ")))
                    return self._json(200, {"id": w.id, "state": w.state, "spawn": w.spawn is not None,
                                            "removed": w.removed})
                if url.path == "/world/close":
                    server.close_world()
                    return self._json(200, {"ok": True})
                if url.path == "/pregen":
                    w = self._world(body.get("world"))
                    return w and self._json(200, server.start_pregen(w, int(body.get("radius", 2)),
                                                                    float(body.get("fineKm", 0.0) or 0.0)))
                if url.path == "/map/cancel":
                    return self._json(200, {"dropped": server.cancel_map(str(body.get("world", "")))})
                if url.path == "/shutdown":
                    self._json(200, {"ok": True})
                    log.info("[PY] shutdown requested")
                    threading.Thread(target=lambda: (time.sleep(0.2), os._exit(0)), daemon=True).start()
                    return
                self._json(404, {"error": f"unknown path {url.path}"})
            except KeyError as e:
                self._json(400, {"error": f"missing field {e}"})
            except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError):
                pass  # the client stopped waiting
            except Exception as e:
                log.error("[HTTP] POST %s failed: %s\n%s", self.path, e, traceback.format_exc())
                self._json(500, {"error": str(e)})

    return Handler


def watch_parent(pid: int):
    import psutil

    while True:
        time.sleep(2.0)
        if not psutil.pid_exists(pid):
            log.info("[PY] the game (pid %d) is gone: exiting", pid)
            os._exit(0)


def main(argv=None):
    ap = argparse.ArgumentParser(description="SP2 Terrain Diffusion tile server")
    ap.add_argument("--port", type=int, default=47860)
    ap.add_argument("--parent-pid", type=int, default=0, help="exit when this process exits (the game)")
    ap.add_argument("--profile", default="auto", choices=["auto", *profiles.PROFILES])
    ap.add_argument("--memory-cache-mb", type=int, default=1024, help="the pipeline's in-memory tile cache")
    ap.add_argument("--block-timeout", type=float, default=180.0, help="seconds a /block request waits")
    ap.add_argument("--log", default="", help="log file (without it the log is printed)")
    ap.add_argument("--cpu-priority", default="below_normal", choices=list(cpu.PRIORITY_CLASSES),
                    help="process priority against the game")
    ap.add_argument("--cpu-threads", type=int, default=2,
                    help="most threads of NumPy / PyTorch / ONNX Runtime (read by run_server.py; 0 = their defaults)")
    ap.add_argument("--map-jobs", type=int, default=1, help="map tiles drawn on the CPU at the same time")
    ap.add_argument("--finish-jobs", type=int, default=2,
                    help="blocks finished on the CPU (rock relief, rivers, files) at the same time, beside the GPU thread")
    ap.add_argument("--precision", default="fp32", choices=["fp32", "fp16"],
                    help="number format of the networks loaded at start (each world then asks for its own)")
    ap.add_argument("--migraphx", action="store_true",
                    help="detail network on AMD's MIGraphX when setup.ps1 -Migraphx install has prepared it (fp16 worlds)")
    args = ap.parse_args(argv)

    handlers = []
    if args.log:
        Path(args.log).parent.mkdir(parents=True, exist_ok=True)
        handlers.append(logging.FileHandler(args.log, mode="w", encoding="utf-8"))
    else:
        handlers.append(logging.StreamHandler(sys.stdout))
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(message)s", datefmt="%H:%M:%S", handlers=handlers)
    os.environ.setdefault("HF_HUB_OFFLINE", "1")

    try:
        httpd = LocalServer(("127.0.0.1", args.port), None)
    except OSError as e:
        log.error("[PY] port %d is taken (%s): another server is probably running", args.port, e)
        sys.exit(2)
    log.info("[PY] CPU: %s", cpu.apply(args.cpu_priority, args.map_jobs))
    server = Server(args)
    httpd.RequestHandlerClass = make_handler(server)
    log.info("[PY] SP2 Terrain Diffusion server %s on 127.0.0.1:%d, pid %d, profile %s, parent %s", VERSION, args.port,
             os.getpid(), server.profile.name, args.parent_pid or "none")
    if args.parent_pid:
        threading.Thread(target=watch_parent, args=(args.parent_pid,), daemon=True, name="parent").start()
    threading.Thread(target=server.run_worker, daemon=True, name="gpu").start()
    httpd.serve_forever()
