"""ONNX Runtime backend: terrain-diffusion's WorldPipeline with its three networks swapped for ORT sessions.

Everything around the networks (seeded noise, schedulers, tiling, blending, Laplacian decode, climate) stays the
upstream Python code running on the CPU, so the output can be compared with the torch backend number for number.
Only the EDMUnet2D forward passes run in ONNX Runtime, on DirectML (GPU) or the CPU.

The official export (HF xandergos/terrain-diffusion-30m-onnx, made by terrain_diffusion/onnx/export.py) has inputs
x, noise_labels, cond_0..cond_{n-1} and one output. Coarse and base are fixed at 64x64 with a dynamic batch;
the decoder also has dynamic height/width. Upstream's export already uses the static resample, and it was traced on
the CPU, so none of the DirectML fixes in backend_torch are needed here.
"""
from __future__ import annotations

import time
from pathlib import Path

import codecs

import numpy as np

# Marks an ONNX Runtime failure while running a network (on DirectML: usually the device was lost after a driver reset).
RUN_FAILED = "onnx runtime run failed"

from . import SERVER_ROOT, backend_torch, gpu, models
from .backend_torch import World

_NP_TYPES = {"tensor(float)": np.float32, "tensor(float16)": np.float16, "tensor(int64)": np.int64}
NETS = ("coarse_model", "base_model", "decoder_model")
CACHE = SERVER_ROOT / ".cache" / "onnx" / models.ONNX_REVISION[:8]
# Ops kept in fp32 inside fp16 models: the magnitude-preserving pixel norm sums squares over channels.
GPU_SLEEP = 0.85  # part of a GPU call's expected time spent asleep (OrtNet._wait_asleep)
FP16_BLOCK = ["ReduceL2", "ReduceSum", "ReduceMean", "Pow", "Sqrt"]


def plain_sums(model) -> int:
    """Rewrites Unsqueeze(a), Unsqueeze(b) -> Concat -> [Cast fp32] -> ReduceSum -> [Cast fp16] as Add(a, b), in place;
    returns how many. The export writes every sum of two images that way, and each one held both images twice more, once
    in fp32. Same sums, less memory; DirectML fuses the rest differently, so the last bits change (28 cm at the median of
    finished blocks, and a narrow river here and there)."""
    from onnx import helper, numpy_helper

    g = model.graph
    made = {o: n for n in g.node for o in n.output}
    uses = {}
    for n in g.node:
        for i in n.input:
            uses.setdefault(i, []).append(n)
    values = {t.name: t for t in g.initializer}
    out_names = {o.name for o in g.output}

    def attr(n, key, default=None):
        return next((helper.get_attribute_value(a) for a in n.attribute if a.name == key), default)

    def axis0(n):  # the axes of an Unsqueeze or a ReduceSum are just [0]
        axes = attr(n, "axes")
        if axes is None and len(n.input) > 1 and n.input[1] in values:
            axes = numpy_helper.to_array(values[n.input[1]]).ravel().tolist()
        return axes is not None and list(axes) == [0]

    def only_user(name):
        return len(uses.get(name, ())) == 1 and name not in out_names

    done = 0
    gone = set()
    for k, total in enumerate(list(g.node)):
        if total.op_type != "ReduceSum" or attr(total, "keepdims", 1) != 0 or not axis0(total):
            continue
        chain, up = [total], made.get(total.input[0])
        if up is not None and up.op_type == "Cast" and only_user(up.output[0]):
            chain.append(up)
            up = made.get(up.input[0])
        if up is None or up.op_type != "Concat" or attr(up, "axis") != 0 or len(up.input) != 2 or not only_user(up.output[0]):
            continue
        parts = [made.get(i) for i in up.input]
        if any(q is None or q.op_type != "Unsqueeze" or not axis0(q) for q in parts):
            continue
        chain.append(up)
        out = total.output[0]
        if len(chain) == 3:  # summed in fp32: the result goes straight back
            back = uses.get(out, [])
            if len(back) != 1 or back[0].op_type != "Cast" or out in out_names:
                continue
            chain.append(back[0])
            out = back[0].output[0]
        add = helper.make_node("Add", [q.input[0] for q in parts], [out], name=f"plain_sum_{k}")
        at = next(j for j, n in enumerate(g.node) if n is total)
        g.node.insert(at, add)
        gone.update(id(n) for n in chain)
        gone.update(id(q) for q in parts if only_user(q.output[0]))
        done += 1
    if done:
        keep = [n for n in g.node if id(n) not in gone]
        kept = [type(n).FromString(n.SerializeToString()) for n in keep]
        del g.node[:]
        g.node.extend(kept)
    return done


def prepared_model(name: str, variant: str = "folded") -> Path:
    """Path of a network in one of these variants (built once, cached in server/.cache/onnx):

    official  the export as downloaded. It stores every MPConv weight twice (a flat copy for ReduceL2 and one for
              Div) and normalises the weights again on every call.
    folded    constant-folded once by ONNX Runtime (basic, provider-independent optimisations): each weight is
              stored once, already normalised. Same maths, half the file.
    fp16      folded, converted to fp16 (inputs/outputs stay fp32; the norm ops in FP16_BLOCK stay fp32), its sums
              written plainly (plain_sums): the 512 px decoder then holds 1 GB of VRAM instead of 2 (DirectML rounds its
              one buffer up to a power of two). Output closer to fp32 than fp16-export's.
    fp16-export  the same before plain_sums: what MIGraphX's compiled network was made from.
    """
    final = CACHE / f"{name}.{'fp16-sums' if variant == 'fp16' else 'fp16' if variant == 'fp16-export' else variant}.onnx"
    if variant != "official" and final.exists():
        return final
    src = models.onnx_model_dir()
    if src is None:
        raise RuntimeError(f"the {variant} version of {name} is not here and neither is the model it is made from; run the installer again "
                           "(it keeps fp32 networks when [Server] Precision is fp32), or server/setup.ps1 -Onnx download")
    if variant == "official":
        return src / f"{name}.onnx"
    CACHE.mkdir(parents=True, exist_ok=True)
    folded = CACHE / f"{name}.folded.onnx"
    if not folded.exists():
        import onnxruntime as ort

        t = time.perf_counter()
        so = ort.SessionOptions()
        so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_BASIC
        so.optimized_model_filepath = str(folded.with_suffix(".tmp"))
        ort.InferenceSession(str(src / f"{name}.onnx"), so, providers=["CPUExecutionProvider"])
        folded.with_suffix(".tmp").replace(folded)
        print(f"[sp2td] folded {name}: {folded.stat().st_size / 1e6:.0f} MB in {time.perf_counter() - t:.1f}s")
    if variant == "folded":
        return folded
    if variant not in ("fp16", "fp16-export"):
        raise ValueError(f"variant must be official, folded, fp16 or fp16-export, not {variant!r}")
    half = CACHE / f"{name}.fp16.onnx"
    if not half.exists():
        import onnx
        from onnxruntime.transformers.float16 import convert_float_to_float16

        t = time.perf_counter()
        m = convert_float_to_float16(onnx.load(str(folded)), keep_io_types=True, op_block_list=FP16_BLOCK)
        onnx.save(m, str(half.with_suffix(".tmp")))
        half.with_suffix(".tmp").replace(half)
        print(f"[sp2td] fp16 {name}: {half.stat().st_size / 1e6:.0f} MB in {time.perf_counter() - t:.1f}s")
    if variant == "fp16-export":
        return half
    lean = CACHE / f"{name}.fp16-sums.onnx"
    if not lean.exists():
        import onnx

        m = onnx.load(str(half))
        n = plain_sums(m)
        onnx.save(m, str(lean.with_suffix(".tmp")))
        lean.with_suffix(".tmp").replace(lean)
        print(f"[sp2td] {name}: {n} sums written plainly")
    return lean


def make_session(path, provider: str = "dml", fixed_dims: dict | None = None, threads: int | None = None):
    """An InferenceSession on 'dml' (DirectML, on gpu.device_id()) or 'cpu'.

    fixed_dims pins symbolic dimensions (e.g. {'batch': 4}); DirectML can then plan memory and fuse with static
    shapes. Inputs must then match those sizes (OrtNet pads the batch).
    """
    import onnxruntime as ort

    so = ort.SessionOptions()
    so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    so.log_severity_level = 3
    from . import cpu

    if not threads and provider == "dml" and cpu.threads():
        threads = 1  # the graph runs on the GPU; the CPU side only feeds it
    if threads:
        so.intra_op_num_threads = threads
    if cpu.threads():
        so.add_session_config_entry("session.intra_op.allow_spinning", "0")  # no busy-waiting workers
        so.add_session_config_entry("session.inter_op.allow_spinning", "0")
    for name, value in (fixed_dims or {}).items():
        so.add_free_dimension_override_by_name(name, int(value))
    if provider == "dml":
        # Required by the DirectML provider.
        so.enable_mem_pattern = False
        so.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
        providers = [("DmlExecutionProvider", {"device_id": gpu.device_id()}), "CPUExecutionProvider"]
    elif provider == "cpu":
        providers = ["CPUExecutionProvider"]
    else:
        raise ValueError(f"provider must be 'dml' or 'cpu', not {provider!r}")
    sess = ort.InferenceSession(str(path), so, providers=providers)
    if provider == "dml" and sess.get_providers()[0] != "DmlExecutionProvider":
        raise RuntimeError(f"DirectML provider did not load for {path} (got {sess.get_providers()})")
    return sess


def _ort_net_class():
    import torch

    class OrtNet(torch.nn.Module):
        """Drop-in for an EDMUnet2D inside WorldPipeline: same call, forward pass in an ORT session.

        The anchor parameter sits on the CPU, so WorldPipeline.device (read from the first parameter) is 'cpu' and
        all the pipeline's own tensor maths stays there.
        """

        def __init__(self, name: str, session, batch: int | None = None):
            super().__init__()
            self.name = name
            self.session = session
            self.batch = batch
            self.inputs = [(i.name, _NP_TYPES.get(i.type, np.float32)) for i in session.get_inputs()]
            self.output_names = [session.get_outputs()[0].name]
            self.anchor = torch.nn.Parameter(torch.zeros(1), requires_grad=False)
            providers = getattr(session, "get_providers", list)()
            self.on_gpu = bool(providers) and providers[0] == "DmlExecutionProvider"
            self.expected = None  # seconds a GPU call takes

        def _run(self, arrays):
            feeds = {name: np.ascontiguousarray(a, dtype=dt) for (name, dt), a in zip(self.inputs, arrays)}
            try:
                if self.on_gpu and self.expected is None:  # the first call: is leaving the output on the card possible here?
                    try:
                        return self._wait_asleep(feeds)
                    except Exception as e:
                        out = self.session.run(self.output_names, feeds)[0]  # a lost device fails here too
                        self.on_gpu = False
                        print(f"[sp2td] {self.name}: waiting for the GPU the plain way ({e})")
                        return out
                return self._wait_asleep(feeds) if self.on_gpu else self.session.run(self.output_names, feeds)[0]
            except UnicodeDecodeError as e:
                # On a non-English Windows the DirectML error text (e.g. "device removed" after a driver reset) is in
                # the ANSI code page and ORT's UTF-8 decoding of it fails: recover the text, and say what it is.
                text = bytes(e.object).decode("mbcs" if hasattr(codecs, "mbcs_decode") else "cp1252", "replace")
                raise RuntimeError(f"{self.name}: {RUN_FAILED}: {text}") from None
            except Exception as e:
                raise RuntimeError(f"{self.name}: {RUN_FAILED}: {e}") from e

        def _wait_asleep(self, feeds):
            """session.run on DirectML keeps a CPU core spinning until the GPU is done (ep.dml.enable_cpu_sync_spinning does
            not change that). With the output left on the GPU the call returns once the work is submitted; then most of the
            expected time is slept and only the rest is spent spinning in the copy back. Same output, same time."""
            t = time.perf_counter()
            io = self.session.io_binding()
            for name, a in feeds.items():
                io.bind_cpu_input(name, a)
            io.bind_output(self.output_names[0], "dml", 0)
            self.session.run_with_iobinding(io)
            if self.expected is not None:
                time.sleep(max(0.0, GPU_SLEEP * self.expected - (time.perf_counter() - t)))
            out = io.copy_outputs_to_cpu()[0]
            took = time.perf_counter() - t
            # Follows a faster GPU at once and a slower one little by little (it would spin meanwhile, not oversleep).
            self.expected = took if self.expected is None else min(took, 1.05 * self.expected)
            return out

        def forward(self, x, noise_labels, conditional_inputs=()):
            arrays = [t.detach().to("cpu").numpy() for t in (x, noise_labels, *conditional_inputs)]
            if len(arrays) != len(self.inputs):
                raise ValueError(f"{self.name}: {len(arrays)} inputs, model takes {len(self.inputs)}")
            n = arrays[0].shape[0]
            if not self.batch or n == self.batch:
                out = self._run(arrays)
            else:  # fixed batch: run in chunks of self.batch, padding the last one with copies of its first row
                parts = []
                for s in range(0, n, self.batch):
                    chunk = [a[s:s + self.batch] for a in arrays]
                    k = chunk[0].shape[0]
                    if k < self.batch:
                        chunk = [np.concatenate([c, np.repeat(c[:1], self.batch - k, axis=0)]) for c in chunk]
                    parts.append(self._run(chunk)[:k])
                out = np.concatenate(parts)
            return torch.from_numpy(out)

    return OrtNet


def load_world(seed: int, provider: str = "dml", fixed_shapes: bool = False, latents_batch_size: int = 4,
               log_mode: str = "info", threads: int | None = None, variant: str = "official",
               coarse_provider: str | None = None, label: str | None = None, **pipeline_kwargs) -> World:
    """Same pipeline as backend_torch.load_world, with the networks running in ONNX Runtime.

    fixed_shapes pins the batch (coarse/decoder 1, base latents_batch_size) and the decoder tile size.
    variant: official | folded | fp16 (see prepared_model). coarse_provider: run the small coarse network on
    another provider (e.g. 'cpu' to keep it off a small GPU). decoder_tile_size/decoder_tile_stride go through
    pipeline_kwargs; NOTE they change the generated detail (the decoder's noise is tiled by them).
    """
    import torch
    from terrain_diffusion.inference.world_pipeline import WorldPipeline

    t0 = time.perf_counter()
    steps = {}
    folder = models.config_dir()
    if folder is None:
        raise RuntimeError("ONNX export not downloaded; run server/setup.ps1 -Onnx download")
    config = dict(WorldPipeline.load_config(str(folder / "world_pipeline_config.json")))
    config.update(pipeline_kwargs)
    pipeline = WorldPipeline(**config, seed=seed, latents_batch_size=latents_batch_size, log_mode=log_mode)
    steps["config"] = time.perf_counter() - t0

    OrtNet = _ort_net_class()
    tile = pipeline.decoder_tile_size
    fixed = {
        "coarse_model": {"batch": 1},
        "base_model": {"batch": latents_batch_size},
        "decoder_model": {"batch": 1, "height": tile, "width": tile},
    }
    for name in NETS:
        t = time.perf_counter()
        path = prepared_model(name, variant)
        steps[f"prepare_{name}"] = time.perf_counter() - t
        t = time.perf_counter()
        dims = fixed[name] if fixed_shapes else None
        prov = coarse_provider if (name == "coarse_model" and coarse_provider) else provider
        sess = make_session(path, prov, dims, threads)
        setattr(pipeline, name, OrtNet(name, sess, dims["batch"] if dims else None))
        steps[f"session_{name}"] = time.perf_counter() - t

    t = time.perf_counter()
    backend_torch.bind(pipeline)
    steps["bind"] = time.perf_counter() - t
    torch.set_grad_enabled(False)
    seconds = time.perf_counter() - t0
    label = label or (f"ort-{provider}" + ("-fixed" if fixed_shapes else "") + ("" if variant == "official"
                                                                                 else f"-{variant}"))
    print(f"[sp2td] {label} pipeline ready in {seconds:.1f}s "
          f"(native {pipeline.native_resolution} m/px, seed {pipeline.seed})", flush=True)
    return World(pipeline, label, float(pipeline.native_resolution), int(pipeline.seed), seconds, steps)


def load_profile(seed: int, profile: str = "auto", **overrides) -> World:
    """load_world with the settings of a VRAM profile (see sp2td.profiles); 'auto' picks one from the GPU."""
    from . import profiles

    p = profiles.pick() if profile == "auto" else profiles.PROFILES[profile]
    kwargs = dict(p.settings, **overrides)
    print(f"[sp2td] VRAM profile '{p.name}': {p.about}", flush=True)
    return load_world(seed, label=f"profile-{p.name}", **kwargs)
