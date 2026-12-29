"""GPU facts for picking a VRAM profile: the DXGI adapters (same order DirectML's device_id uses) and per-process
VRAM use from the Windows 'GPU Process Memory' counters. Windows only; no extra packages (ctypes)."""
from __future__ import annotations

import ctypes
import functools
import subprocess
import threading
from ctypes import wintypes
from dataclasses import dataclass


@dataclass
class Adapter:
    index: int        # DXGI enumeration index == DirectML device_id
    name: str
    vendor_id: int
    dedicated_mb: int  # dedicated video memory
    software: bool


class _GUID(ctypes.Structure):
    _fields_ = [("Data1", wintypes.DWORD), ("Data2", wintypes.WORD), ("Data3", wintypes.WORD),
                ("Data4", ctypes.c_ubyte * 8)]


class _DESC1(ctypes.Structure):
    _fields_ = [("Description", ctypes.c_wchar * 128), ("VendorId", ctypes.c_uint), ("DeviceId", ctypes.c_uint),
                ("SubSysId", ctypes.c_uint), ("Revision", ctypes.c_uint), ("DedicatedVideoMemory", ctypes.c_size_t),
                ("DedicatedSystemMemory", ctypes.c_size_t), ("SharedSystemMemory", ctypes.c_size_t),
                ("LuidLow", wintypes.DWORD), ("LuidHigh", wintypes.LONG), ("Flags", ctypes.c_uint)]


# IID_IDXGIFactory1 {770aae78-f26f-4dba-a829-253c83d1b387}
_IID_FACTORY1 = _GUID(0x770AAE78, 0xF26F, 0x4DBA, (ctypes.c_ubyte * 8)(0xA8, 0x29, 0x25, 0x3C, 0x83, 0xD1, 0xB3, 0x87))
_DXGI_ERROR_NOT_FOUND = 0x887A0002
_FLAG_SOFTWARE = 2


def _method(obj, index, restype, *argtypes):
    vtbl = ctypes.cast(obj, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p))).contents
    return ctypes.WINFUNCTYPE(restype, ctypes.c_void_p, *argtypes)(vtbl[index])


def adapters() -> list[Adapter]:
    """All DXGI adapters, in enumeration order. Empty list if DXGI is unavailable."""
    try:
        dxgi = ctypes.WinDLL("dxgi")
    except OSError:
        return []
    factory = ctypes.c_void_p()
    if dxgi.CreateDXGIFactory1(ctypes.byref(_IID_FACTORY1), ctypes.byref(factory)) != 0:
        return []
    out = []
    try:
        i = 0
        while True:
            adapter = ctypes.c_void_p()
            # IDXGIFactory1::EnumAdapters1 is vtable slot 12; IDXGIAdapter1::GetDesc1 is slot 10; Release is 2.
            hr = _method(factory, 12, ctypes.c_long, ctypes.c_uint, ctypes.POINTER(ctypes.c_void_p))(
                factory, i, ctypes.byref(adapter))
            if hr & 0xFFFFFFFF == _DXGI_ERROR_NOT_FOUND or hr != 0:
                break
            desc = _DESC1()
            if _method(adapter, 10, ctypes.c_long, ctypes.POINTER(_DESC1))(adapter, ctypes.byref(desc)) == 0:
                out.append(Adapter(i, desc.Description, desc.VendorId, desc.DedicatedVideoMemory // 2**20,
                                   bool(desc.Flags & _FLAG_SOFTWARE)))
            _method(adapter, 2, ctypes.c_ulong)(adapter)
            i += 1
    finally:
        _method(factory, 2, ctypes.c_ulong)(factory)
    return out


@functools.lru_cache(maxsize=1)
def primary_adapter() -> Adapter | None:
    """The card the networks run on: the one with the most memory of its own. On many laptops the first adapter is the
    processor's graphics and the real card comes second."""
    hw = [a for a in adapters() if not a.software]
    return max(hw, key=lambda a: a.dedicated_mb) if hw else None  # the first of equals


def device_id() -> int:
    """DirectML's number for primary_adapter()."""
    a = primary_adapter()
    return a.index if a else 0


def process_vram_mb(pid: int) -> float | None:
    """Dedicated VRAM a process holds now (Windows performance counters), or None."""
    cmd = (f"(Get-Counter -Counter '\\GPU Process Memory(pid_{pid}_*)\\Dedicated Usage' -ErrorAction Stop)"
           ".CounterSamples | Measure-Object -Property CookedValue -Sum | ForEach-Object Sum")
    try:
        r = subprocess.run(["powershell", "-NoProfile", "-Command", cmd], capture_output=True, text=True, timeout=60)
        return round(float(r.stdout.strip()) / 2**20, 1)
    except Exception:
        return None


class _PdhValue(ctypes.Structure):  # PDH_FMT_COUNTERVALUE
    _fields_ = [("status", wintypes.DWORD), ("value", ctypes.c_double)]


class _PdhItem(ctypes.Structure):  # PDH_FMT_COUNTERVALUE_ITEM_W
    _fields_ = [("name", ctypes.c_wchar_p), ("v", _PdhValue)]


class ProcessMemory:
    """(card, ram): MB of GPU memory this process holds on the card and in system memory, from the same Windows counters read
    in-process (PDH; microseconds a call). None when they cannot be read."""

    def __init__(self, pid: int):
        self.pdh = ctypes.WinDLL("pdh")
        self.query = ctypes.c_void_p()
        if self.pdh.PdhOpenQueryW(None, None, ctypes.byref(self.query)) != 0:
            raise OSError("PdhOpenQuery failed")
        self.counters = []
        for what in ("Dedicated Usage", "Shared Usage"):
            c = ctypes.c_void_p()
            path = f"\\GPU Process Memory(pid_{pid}_*)\\{what}"
            if self.pdh.PdhAddEnglishCounterW(self.query, ctypes.c_wchar_p(path), None, ctypes.byref(c)) & 0xFFFFFFFF:
                raise OSError("no GPU memory counters")
            self.counters.append(c)

    def read(self) -> tuple[float, float] | None:
        if self.pdh.PdhCollectQueryData(self.query) != 0:
            return None
        out = []
        for c in self.counters:
            size, n = wintypes.DWORD(0), wintypes.DWORD(0)
            self.pdh.PdhGetFormattedCounterArrayW(c, 0x200, ctypes.byref(size), ctypes.byref(n), None)  # PDH_FMT_DOUBLE
            if not size.value:
                return None
            buf = ctypes.create_string_buffer(size.value)
            if self.pdh.PdhGetFormattedCounterArrayW(c, 0x200, ctypes.byref(size), ctypes.byref(n), buf) != 0:
                return None
            items = ctypes.cast(buf, ctypes.POINTER(_PdhItem))
            out.append(sum(items[i].v.value for i in range(n.value)) / 2**20)
        return out[0], out[1]


class VramSampler:
    """Samples a process's dedicated VRAM once a second in a child PowerShell; .peak_mb after stop()."""

    def __init__(self, pid: int, interval: int = 1):
        script = (f"while ($true) {{ try {{ $s = (Get-Counter -Counter '\\GPU Process Memory(pid_{pid}_*)\\"
                  f"Dedicated Usage' -ErrorAction Stop).CounterSamples | Measure-Object -Property CookedValue -Sum; "
                  f"[Console]::Out.WriteLine($s.Sum); [Console]::Out.Flush() }} catch {{}}; "
                  f"Start-Sleep -Seconds {interval} }}")
        self.samples: list[float] = []
        self._proc = subprocess.Popen(["powershell", "-NoProfile", "-Command", script], stdout=subprocess.PIPE,
                                      stderr=subprocess.DEVNULL, text=True)
        self._thread = threading.Thread(target=self._read, daemon=True)
        self._thread.start()

    def _read(self):
        for line in self._proc.stdout:
            try:
                self.samples.append(float(line.strip()) / 2**20)
            except ValueError:
                pass

    def stop(self) -> None:
        self._proc.kill()

    @property
    def peak_mb(self) -> float | None:
        return round(max(self.samples), 1) if self.samples else None


if __name__ == "__main__":
    for a in adapters():
        print(a)
