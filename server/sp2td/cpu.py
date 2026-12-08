"""Keeping the server's CPU work out of the game's way.

The server is its own process, so nothing it computes runs on the game's main thread; but it shares the CPU cores
with the game, whose main thread is what limits SimplePlanes 2's frame rate. So:

- the process runs at a lower priority class (below normal by default): when a core is wanted by both, the game wins;
- the CPU-only map work (tiles of the map, the value under the cursor) runs on threads at the lowest priority, and only
  `map_jobs` of them at a time;
- the thread pools of NumPy's BLAS, OpenMP, PyTorch and ONNX Runtime are capped at `threads`, and ONNX Runtime's
  workers do not spin while they wait (spinning keeps cores busy for nothing).

set_thread_pools() must run before numpy / torch are imported (run_server.py does it from the command line).
"""
from __future__ import annotations

import ctypes
import os
import sys
import threading

PRIORITY_CLASSES = {"idle": 0x40, "below_normal": 0x4000, "normal": 0x20}
THREAD_LOWEST = -2

_threads = 2
_map_slots = threading.BoundedSemaphore(1)


def set_thread_pools(threads: int) -> None:
    """Caps the native thread pools; call before numpy / torch / onnxruntime are imported. 0 = the libraries' own
    defaults (every core, spinning workers): only for measuring against."""
    global _threads
    _threads = max(0, int(threads))
    if _threads == 0:
        return
    for name in ("OMP_NUM_THREADS", "OPENBLAS_NUM_THREADS", "MKL_NUM_THREADS", "NUMEXPR_NUM_THREADS"):
        os.environ[name] = str(_threads)
    os.environ["OMP_WAIT_POLICY"] = "PASSIVE"


def threads() -> int:
    """Thread cap of the native pools, 0 = library defaults."""
    return _threads


def apply(priority: str, map_jobs: int) -> str:
    """Process priority class and the number of map renders at a time. Returns what was set, for the log."""
    global _map_slots
    _map_slots = threading.BoundedSemaphore(max(1, int(map_jobs)))
    if _threads:
        try:
            import torch

            torch.set_num_threads(_threads)
        except Exception:  # noqa: BLE001 - torch is optional here
            pass
    if sys.platform != "win32":
        return f"priority unchanged (not Windows), {_threads} CPU threads, {map_jobs} map job(s)"
    value = PRIORITY_CLASSES.get(priority)
    if value is None:
        return f"unknown priority {priority!r}: unchanged"
    k32 = ctypes.windll.kernel32
    k32.GetCurrentProcess.restype = ctypes.c_void_p
    ok = k32.SetPriorityClass(ctypes.c_void_p(k32.GetCurrentProcess()), ctypes.c_uint32(value))
    return (f"priority {priority if ok else 'unchanged (SetPriorityClass failed)'}, {_threads} CPU threads, "
            f"{map_jobs} map job(s) at a time")


def lowest_thread_priority() -> None:
    """The calling thread runs at the lowest priority of the process (Windows)."""
    if sys.platform == "win32":
        k32 = ctypes.windll.kernel32
        k32.GetCurrentThread.restype = ctypes.c_void_p
        k32.SetThreadPriority(ctypes.c_void_p(k32.GetCurrentThread()), ctypes.c_int(THREAD_LOWEST))


class map_job:
    """with map_job(): ... -- one of the few map renders allowed at a time, on a lowest-priority thread."""

    def __enter__(self):
        lowest_thread_priority()
        self.slots = _map_slots
        self.slots.acquire()
        return self

    def __exit__(self, *exc):
        self.slots.release()
        return False
