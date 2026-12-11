"""Layout checks that need no model (stdlib unittest, run from server/):

    .venv\\Scripts\\python.exe -m unittest discover -s tests -v
"""
from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from sp2td import blocks  # noqa: E402
from sp2td.lake import LakeField, guaranteed_km  # noqa: E402
from sp2td.pipeline import Layout  # noqa: E402
from sp2td.settings import WorldSettings, Zone  # noqa: E402
from sp2td.tectonics import Tectonics  # noqa: E402

VANILLA = dict(min_x=0.0, min_z=-40500.0, max_x=16200.0, max_z=8100.0)
SEED = 1627423718


def hybrid(lake_km: float, **kw) -> WorldSettings:
    s = WorldSettings(lake_size_km=lake_km, **kw)
    s.zones = [Zone("lake", "vanilla", size_km=lake_km, **VANILLA),
               Zone("island", "East Island", 140000.0, -42000.0, 260000.0, 42000.0, 15.0)]
    return s


def blocks_over(zone: Zone, margin_m: float, spacing: float):
    """Blocks touching the zone's rectangle grown by margin_m."""
    span = blocks.BLOCK * spacing
    bj0 = int(np.floor((zone.min_x - margin_m) / span + 0.5)) - 1
    bj1 = int(np.floor((zone.max_x + margin_m) / span + 0.5)) + 1
    bi0 = int(np.floor((-zone.max_z - margin_m) / span + 0.5)) - 1
    bi1 = int(np.floor((-zone.min_z + margin_m) / span + 0.5)) + 1
    return [(bi, bj) for bi in range(bi0, bi1 + 1) for bj in range(bj0, bj1 + 1)]


def rect_distance(X, Z, z: Zone):
    dx = np.maximum(0.0, np.maximum(z.min_x - X, X - z.max_x))
    dz = np.maximum(0.0, np.maximum(z.min_z - Z, Z - z.max_z))
    return np.sqrt(dx * dx + dz * dz)


class NoLandInReservedZones(unittest.TestCase):
    """Acceptance (P6): whatever the model draws, the final blocks have no land inside a reserved zone or within its
    guaranteed margin (0.5 x size)."""

    def check(self, settings: WorldSettings, ground: float, kinds=("lake",)):
        layout = Layout(SEED, settings)
        sp = settings.spacing
        for zone in [z for z in settings.zones if z.kind in kinds]:
            g = 1000.0 * guaranteed_km(zone)
            checked = 0
            for bi, bj in blocks_over(zone, g, sp):
                i0, j0 = blocks.origin(bi, bj)
                n = blocks.SAMPLES
                X = (j0 + np.arange(n))[None, :] * sp
                Z = -(i0 + np.arange(n))[:, None] * sp
                X, Z = np.broadcast_arrays(X, Z)
                inside = rect_distance(X, Z, zone) <= g
                if not inside.any():
                    continue
                rng = np.random.default_rng(abs(bi * 1000 + bj))
                elev = (ground + 400.0 * rng.standard_normal((n, n))).astype(np.float32)
                out = layout.finish_block(elev, i0, j0)
                self.assertLessEqual(float(out[inside].max()), 0.0, f"land in block ({bi},{bj}) of {zone.name}")
                checked += int(inside.sum())
            self.assertGreater(checked, 0)

    def test_small_lake(self):
        self.check(hybrid(5.0), ground=1500.0)

    def test_default_lake(self):
        self.check(hybrid(25.0), ground=800.0, kinds=("lake", "island"))

    def test_scaled_world(self):
        self.check(hybrid(12.0, horizontal_scale=2.0, vertical_exaggeration=2.5), ground=600.0)


class LakeSize(unittest.TestCase):
    """The shore sits about LakeSizeKm from the vanilla area (the menu value), not at a fixed distance."""

    def shore_distances(self, km: float):
        s = hybrid(km)
        s.zones = s.zones[:1]  # the vanilla lake only (East Island's sea would be in the window)
        lake = LakeField(SEED, s, Tectonics(SEED, s))
        zone = s.zones[0]
        r = 2.2 * km * 1000.0
        step = max(100.0, r / 150.0)
        X, Z = np.meshgrid(np.arange(zone.min_x - r, zone.max_x + r, step), np.arange(zone.min_z - r, zone.max_z + r, step))
        sh = lake.shore(X, Z)
        d = rect_distance(X, Z, zone)
        coast = (np.abs(sh) < step) & (d > 0)
        return d[coast] / 1000.0

    def test_follows_menu(self):
        for km in (5.0, 25.0, 100.0):
            d = self.shore_distances(km)
            self.assertGreater(d.size, 10)
            self.assertGreater(d.min(), 0.45 * km, km)
            self.assertLess(d.max(), 2.2 * km, km)
            self.assertTrue(0.6 * km < np.median(d) < 1.4 * km, (km, float(np.median(d))))


class Consistency(unittest.TestCase):
    def test_shared_edges_match(self):
        layout = Layout(SEED, hybrid(5.0))
        n = blocks.SAMPLES
        rng = np.random.default_rng(3)
        base = (300.0 + 100.0 * rng.standard_normal((2 * n, 2 * n))).astype(np.float32)
        i0, j0 = blocks.origin(0, 0)
        a = layout.finish_block(base[:n, :n], i0, j0)
        b = layout.finish_block(base[:n, n - 1:2 * n - 1], i0, j0 + blocks.BLOCK)
        np.testing.assert_array_equal(a[:, -1], b[:, 0])

    def test_grid_matches_block(self):
        layout = Layout(SEED, hybrid(5.0))
        n = blocks.SAMPLES
        rng = np.random.default_rng(4)
        elev = (200.0 + 50.0 * rng.standard_normal((n, n))).astype(np.float32)
        i0, j0 = blocks.origin(0, 1)
        full = layout.finish_block(elev, i0, j0)
        low = layout.finish_grid(elev[::blocks.LOW_STEP, ::blocks.LOW_STEP], i0, j0, blocks.LOW_STEP)
        np.testing.assert_allclose(full[::blocks.LOW_STEP, ::blocks.LOW_STEP], low, atol=1e-3)

    def test_deterministic_and_keyed(self):
        a, b = hybrid(25.0), hybrid(25.0)
        self.assertEqual(a.digest(), b.digest())
        self.assertNotEqual(a.digest(), hybrid(26.0).digest())
        t1 = Tectonics(SEED, a).elevation(np.array([123.4, -800.0]), np.array([-55.0, 900.0]))
        t2 = Tectonics(SEED, b).elevation(np.array([123.4, -800.0]), np.array([-55.0, 900.0]))
        np.testing.assert_array_equal(t1, t2)

    def test_no_zone_no_change(self):
        layout = Layout(SEED, WorldSettings(mode="ProceduralOnly"))
        elev = np.full((blocks.SAMPLES, blocks.SAMPLES), 123.0, dtype=np.float32)
        np.testing.assert_array_equal(layout.finish_block(elev, 0, 0), elev)


class WaterBias(unittest.TestCase):
    def test_more_bias_more_water(self):
        x = np.linspace(-8000, 8000, 300)
        X, Z = np.meshgrid(x, x)
        land = [float((Tectonics(SEED, WorldSettings(water_bias=b)).elevation(X, Z) > 0).mean()) for b in (-1, 0, 1)]
        self.assertGreater(land[0], land[1])
        self.assertGreater(land[1], land[2])


class Continuity(unittest.TestCase):
    """The tectonic field has no steps: where fine cells or large plates swap, nothing jumps (10 m apart, the
    steepest belts change by a few metres)."""

    def test_no_steps(self):
        rng = np.random.default_rng(7)
        for plate_km, sub_km in ((300.0, 300.0), (200.0, 50.0), (5000.0, 1250.0)):
            t = Tectonics(SEED, WorldSettings(plate_size_km=plate_km, sub_plate_km=sub_km))
            for _ in range(2):
                a = rng.uniform(0.0, np.pi)
                x0, z0 = rng.uniform(-2.0 * plate_km, 2.0 * plate_km, 2)
                d = np.arange(0.0, 300.0, 0.01)
                e = t.elevation(x0 + d * np.cos(a), z0 + d * np.sin(a))
                self.assertLess(float(np.abs(np.diff(e)).max()), 25.0, f"plates {plate_km:g}/{sub_km:g} km")


class ReliefFromSetting(unittest.TestCase):
    """The coarse map's relief channel scaled by the tectonic setting (relief.py)."""

    def setUp(self):
        self.layout = Layout(SEED, WorldSettings(mode="ProceduralOnly", plate_size_km=200.0, sub_plate_km=50.0))
        xk, zk = self.layout.cell_centres_km(0, 48, 0, 48)
        e = self.layout.tect.elevation(xk, zk)
        s0 = np.sign(e) * np.sqrt(np.abs(e))
        self.sample = np.stack([s0, s0 - 1.14, np.zeros_like(s0)])

    def test_bounded_and_keeps_mean(self):
        p5 = self.layout.relief_coarse(self.sample, 0, 0)
        f = (self.sample[0] - p5) / 1.14
        self.assertTrue(np.all(f >= 0.19) and np.all(f <= 5.0), (f.min(), f.max()))
        self.assertGreater(float(f.std()), 0.05)  # the setting changes it from place to place

    def test_off(self):
        s = WorldSettings(mode="ProceduralOnly", plate_size_km=200.0, sub_plate_km=50.0, relief_strength=0.0)
        self.assertIsNone(Layout(SEED, s).relief_coarse(self.sample, 0, 0))

    def test_keyed(self):
        a = WorldSettings(relief_strength=1.0).digest()
        self.assertNotEqual(a, WorldSettings(relief_strength=0.5).digest())
        self.assertNotEqual(a, WorldSettings(elevation_cond_noise=0.2).digest())


class ModelInputView(unittest.TestCase):
    """The map's "input" layer shows exactly the elevation channel the coarse model gets."""

    def test_same_as_conditioning(self):
        import types
        from sp2td import maptiles
        layout = Layout(SEED, hybrid(25.0))
        raw = np.zeros((5, 32, 32))
        raw[3] = 800.0
        cond = layout.conditioning_raw(raw, -16, 16, -16, 16)[0]
        w = types.SimpleNamespace(layout=layout, spacing=layout.spacing, map=types.SimpleNamespace(unit=lambda u, v: None))
        # level 5: a tile spans 32 x 32 cells; tile (-1, -1) starts at cell (-32, -32)
        cells, px = maptiles.input_cells(w, 5, -1, -1)
        self.assertEqual(px, maptiles.TILE // 32)
        np.testing.assert_array_equal(cells[16:, 16:], cond[:16, :16])
        self.assertLess(cond.min(), -299.0)  # the lake is in there
        p = maptiles.probe(w, (-3 + 0.5) * maptiles.CELL_PX * layout.spacing, -(-5 + 0.5) * maptiles.CELL_PX * layout.spacing)
        self.assertEqual(p["cell"], [-5, -3])
        self.assertAlmostEqual(p["inputM"], float(cond[-5 + 16, -3 + 16]), places=0)


if __name__ == "__main__":
    unittest.main()


class ClimateFromGeography(unittest.TestCase):
    """climate.py: the geography and the latitude zones in the climate channels."""

    @staticmethod
    def stack(h, w):
        raw = np.empty((5, h, w), np.float32)
        raw[0], raw[1], raw[2], raw[3], raw[4] = 0.0, 22.24, -1.18, 589.0, 60.6  # the noise's medians
        return raw

    def test_tiles_agree(self):
        # on the continent of this seed, in the band where the two winds blend
        layout = Layout(SEED, WorldSettings(plate_size_km=5000.0, climate_zones_km=2000.0, start_latitude_deg=50.0))
        a, sa = layout._conditioning_raw(self.stack(32, 32), 600, 632, 0, 32)
        b, sb = layout._conditioning_raw(self.stack(32, 32), 616, 648, 16, 48)
        self.assertGreater((a[0] > 0).mean(), 0.3)
        self.assertTrue(((sa[0] > 25) & (sa[0] < 35)).any())
        np.testing.assert_allclose(a[:, 16:, 16:], b[:, :16, :16], rtol=1e-5, atol=1e-3)
        fa = layout.climate.adjust_final(a.copy(), a, sa)
        fb = layout.climate.adjust_final(b.copy(), b, sb)
        np.testing.assert_allclose(fa[:, 16:, 16:], fb[:, :16, :16], rtol=1e-5, atol=1e-3)

    def test_off(self):
        layout = Layout(SEED, WorldSettings(plate_size_km=5000.0, climate_geography=0.0))
        self.assertFalse(layout.climate.active)
        raw = self.stack(8, 8)
        self.assertIsNone(layout.climate.adjust_raw(raw, None, None, None))
        cond = raw.copy()
        cond[2] = 1234.0
        self.assertEqual(float(layout.climate.adjust_final(cond, raw, None)[2, 0, 0]), 1234.0)

    def test_coasts_wetter_and_milder(self):
        from sp2td import climate
        t = climate.table()
        near = t.departure("rain", np.array([0.0]), np.array([0.0]))[0]
        far = t.departure("rain", np.array([2000.0]), np.array([4000.0]))[0]
        self.assertGreater(near, 0.3)
        self.assertLess(far, -0.1)
        self.assertLess(t.departure("seasonality", np.array([0.0]), np.array([0.0]))[0], -0.2)

    def test_zones(self):
        layout = Layout(SEED, WorldSettings(climate_zones_km=6000.0, start_latitude_deg=40.0))
        c = layout.climate
        self.assertAlmostEqual(float(c.latitude(np.array([0.0]))[0]), 40.0)
        self.assertAlmostEqual(float(c.latitude(np.array([3000.0]))[0]), 60.0 - 10.0)  # past 60, back down
        lat = np.array([5.0, 55.0])
        raw = np.zeros((5, 1, 2))
        raw[1], raw[3] = 22.24, 589.0
        c.strength = 0.0
        c.adjust_raw(raw, None, None, np.array([[(5.0 - 40.0) / 60.0 * 6000.0, (55.0 - 40.0) / 60.0 * 6000.0]]))
        self.assertGreater(raw[1, 0, 0], raw[1, 0, 1] + 15.0)  # the tropics warmer
        self.assertGreater(raw[3, 0, 0], 2.0 * raw[3, 0, 1])  # and wetter
        self.assertEqual(len(c.winds(np.array([0.0]))), 2)

    def test_keyed(self):
        a = WorldSettings().digest()
        self.assertNotEqual(a, WorldSettings(climate_geography=0.5).digest())
        self.assertNotEqual(a, WorldSettings(climate_zones_km=6000.0).digest())


class GpuGarbageGuard(unittest.TestCase):
    """server._checked: a GPU that returns heights of thousands of km gets a fresh pipeline and one more try."""

    def test_guard(self):
        import types
        from sp2td import server as S
        self.assertIsNone(S.implausible(np.array([-9000.0, 8000.0]), 1.0))
        self.assertIsNotNone(S.implausible(np.array([-1650279.0, 8724312.0]), 1.0))
        self.assertIsNotNone(S.implausible(np.array([np.nan]), 1.0))
        self.assertIsNone(S.implausible(np.array([24000.0]), 2.0))
        reloads = []
        fake = types.SimpleNamespace(stats={}, _load_networks=lambda: reloads.append(1),
                                     _make_pipeline=lambda w: "fresh")
        w = types.SimpleNamespace(settings=WorldSettings(), pipeline="old")
        outs = iter([np.array([1e7]), np.array([500.0])])
        got = S.Server._checked(fake, w, "test", lambda: next(outs))
        self.assertEqual(float(got[0]), 500.0)
        self.assertEqual((len(reloads), w.pipeline), (1, "fresh"))
        with self.assertRaises(RuntimeError):
            S.Server._checked(fake, w, "test", lambda: np.array([1e7]))


class DeviceLostText(unittest.TestCase):
    """A DirectML error in the Windows code page (ORT cannot decode it) still reads as a lost device."""

    def test_undecodable_error(self):
        import types
        from sp2td import backend_onnx, server as S

        class Session:
            def get_inputs(self):
                return [types.SimpleNamespace(name="x", type="tensor(float)")]

            def get_outputs(self):
                return [types.SimpleNamespace(name="y")]

            def run(self, names, feeds):
                raw = "O dispositivo foi removido (887A0005)".encode("cp1252")
                raise UnicodeDecodeError("utf-8", raw, 5, 6, "invalid continuation byte")

        net = backend_onnx._ort_net_class()("base", Session())
        with self.assertRaises(RuntimeError) as cm:
            net._run([np.zeros(1, np.float32)])
        text = str(cm.exception).lower()
        self.assertIn("887a0005", text)
        self.assertTrue(any(m in text for m in S.DEVICE_LOST_MARKERS))


class MigraphxGuard(unittest.TestCase):
    """The MIGraphX decoder is used only when it was compiled for this provider and network; else the caller gets a reason."""

    def test_needs_a_matching_compilation(self):
        from sp2td import migraphx
        with tempfile.TemporaryDirectory() as d:
            d = Path(d)
            (d / "site" / "onnxruntime").mkdir(parents=True)
            model = d / "m.onnx"
            model.write_bytes(b"x")
            with mock.patch.multiple(migraphx, SITE=d / "site", CACHE=d, READY=d / "ready.json", _library="v1",
                                     _session=lambda m: "session"), mock.patch.object(sys, "path", [str(d / "site"), *sys.path]):
                with self.assertRaisesRegex(RuntimeError, "not compiled"):
                    migraphx.session(model)
                (d / "a.mxr").write_bytes(b"x")
                migraphx.READY.write_text(json.dumps(migraphx._stamp(model, "v1")))
                self.assertEqual(migraphx.session(model), "session")
                migraphx._library = "v2"  # Windows updated the provider
                with self.assertRaisesRegex(RuntimeError, "another provider version"):
                    migraphx.session(model)


class GpuWait(unittest.TestCase):
    """OrtNet on DirectML: the call sleeps through most of the GPU's work and returns the bound output."""

    def test_sleeps(self):
        import time
        import types
        from sp2td import backend_onnx

        class Io:
            def bind_cpu_input(self, name, a): self.x = a
            def bind_output(self, name, device, index): self.device = device

            def copy_outputs_to_cpu(self):  # spins until the "GPU" is done
                while time.perf_counter() < self.ready:
                    pass
                return [self.x * 2]

        class Session:
            def get_providers(self): return ["DmlExecutionProvider", "CPUExecutionProvider"]
            def get_inputs(self): return [types.SimpleNamespace(name="x", type="tensor(float)")]
            def get_outputs(self): return [types.SimpleNamespace(name="y")]
            def io_binding(self): return Io()
            def run_with_iobinding(self, io): io.ready = time.perf_counter() + 0.1

        net = backend_onnx._ort_net_class()("base", Session())
        net._run([np.ones(1, np.float32)])
        cpu, wall = time.thread_time(), time.perf_counter()
        for _ in range(5):
            self.assertEqual(float(net._run([np.ones(1, np.float32)])[0]), 2.0)
        wall = time.perf_counter() - wall
        self.assertLess(time.thread_time() - cpu, 0.5 * wall)
        self.assertLess(wall, 0.8)


class FinisherThreads(unittest.TestCase):
    """The CPU halves of jobs: an error ends only its job, and the slot comes back whatever happens."""

    def test_errors_and_slots(self):
        import threading
        import types
        from sp2td import server as S

        finished = []
        fake = types.SimpleNamespace(finish_slots=threading.BoundedSemaphore(1), _finish=finished.append, _mark=lambda job, half: None)

        def fail():
            raise ValueError("boom")

        def closed():
            raise S.WorldClosed("the world was closed")

        for work, error in ((fail, "boom"), (closed, "the world was closed"), (lambda: None, None)):
            fake.finish_slots.acquire()
            job = S.Job("block", "w")
            S.Server._run_finish(fake, job, work, 0.0)
            self.assertEqual(job.error, error)
            self.assertIs(finished[-1], job)
        self.assertTrue(fake.finish_slots.acquire(blocking=False))

    def test_precision_key(self):
        a, b = WorldSettings.from_json({}), WorldSettings.from_json({"precision": "fp16"})
        self.assertEqual(a.digest(), WorldSettings().digest())
        self.assertNotIn("precision", a.to_json())  # the keys of the worlds made before the option stay
        self.assertNotEqual(a.digest(), b.digest())


class GeologyAndRock(unittest.TestCase):
    """geology.py: rock classes from the Earth's tables in nested units, and the rock relief on blocks."""

    SMALL = dict(plate_size_km=500.0, sub_plate_km=100.0)

    def test_fast_noise_is_noise(self):
        from sp2td import fastnoise as F, noise as N
        rng = np.random.default_rng(11)
        x = rng.uniform(-3e4, 3e4, 5000)
        y = rng.uniform(-3e4, 3e4, 5000)
        ix = rng.integers(-2 ** 40, 2 ** 40, 5000)
        iy = rng.integers(-2 ** 40, 2 ** 40, 5000)
        np.testing.assert_array_equal(F.u01(SEED, 5, ix, iy), N.u01(SEED, 5, ix, iy))
        np.testing.assert_array_equal(F.value_noise(x, y, SEED, 6), N.value_noise(x, y, SEED, 6))
        np.testing.assert_array_equal(F.fbm(x / 7, y / 7, SEED, 7, 5, 2.0, 0.6), N.fbm(x / 7, y / 7, SEED, 7, 5, 2.0, 0.6))
        a = F.worley(x / 50, y / 50, SEED, 8)
        u = F.units(x, y, 3.0, 0.5, SEED, 9, 5, 0.6)
        saved = F.njit
        try:
            F.njit = None  # the NumPy fallback
            b = F.worley(x / 50, y / 50, SEED, 8)
            v = F.units(x, y, 3.0, 0.5, SEED, 9, 5, 0.6)
        finally:
            F.njit = saved
        np.testing.assert_allclose(a[0], b[0], atol=1e-12)
        np.testing.assert_allclose(a[1], b[1], atol=1e-12)
        np.testing.assert_array_equal(u[0], v[0])
        np.testing.assert_array_equal(u[1], v[1])

    def test_shares(self):
        from sp2td import geology as G, relief as R
        t = G.table()
        n = 200
        g = np.full(n, R.GROUPS.index("far"))
        d = np.full(n, 1500.0)
        e = np.linspace(-300.0, 5000.0, n)
        np.testing.assert_allclose(t.shares(g, d, e, np.full(n, 600.0)).sum(axis=1), 1.0, atol=1e-9)
        ev = G.CLASSES.index("ev")
        self.assertTrue(np.all(t.shares(g, d, e, np.full(n, 80.0))[:, ev] > t.shares(g, d, e, np.full(n, 3000.0))[:, ev]))
        volc = [G.CLASSES.index(c) for c in ("py", "va", "vi", "vb")]  # the volcanic arc behind a trench
        arc = t.shares(np.array([R.GROUPS.index("sub_cont")]), np.array([300.0]), np.array([1500.0]), None)[0]
        far = t.shares(np.array([R.GROUPS.index("far")]), np.array([1500.0]), np.array([1500.0]), None)[0]
        self.assertGreater(arc[volc].sum(), 3.0 * far[volc].sum())
        sc = G.CLASSES.index("sc")  # limestone in fold-and-thrust belts
        belt = t.shares(np.array([R.GROUPS.index("collision")]), np.array([60.0]), np.array([1500.0]), None)[0]
        self.assertGreater(belt[sc], 2.0 * far[sc])

    def test_classes_pure_and_bedrock(self):
        from sp2td import geology as G
        geo = Layout(SEED, WorldSettings(**self.SMALL)).geology
        rng = np.random.default_rng(12)
        x = rng.uniform(-60.0, 60.0, 4000)
        z = rng.uniform(-60.0, 60.0, 4000)
        c, bed = geo.classes(x, z, bedrock=True)
        np.testing.assert_array_equal(geo.classes(x[::-1], z[::-1]), c[::-1])  # a point's class is its own
        np.testing.assert_array_equal(geo.classes(x[:100], z[:100]), c[:100])
        self.assertFalse((bed == G.COVER).any())
        np.testing.assert_array_equal(bed[c != G.COVER], c[c != G.COVER])
        self.assertGreater(len(np.unique(c)), 3)
        steep = geo.surface_classes(x, z, np.full(x.shape, 1.0))
        self.assertFalse((steep == G.COVER).any())

    def test_rock_relief_blocks_agree(self):
        from sp2td import geology as G, noise as N
        layout = Layout(SEED, WorldSettings(**self.SMALL))
        P, n = G.PAD, blocks.SAMPLES
        i0, j0 = blocks.origin(0, 0)
        rows = np.arange(i0 - P, i0 + n + P, dtype=np.float64)
        cols = np.arange(j0 - P, j0 + n + blocks.BLOCK + P, dtype=np.float64)
        h = (700.0 + 1400.0 * N.fbm(cols[None, :] * 30.0 / 5000.0, -rows[:, None] * 30.0 / 5000.0, 3, 1, 6)).astype(np.float32)
        a = layout.finish_block(h[:, :n + 2 * P], i0, j0, P)
        b = layout.finish_block(h[:, blocks.BLOCK:blocks.BLOCK + n + 2 * P], i0, j0 + blocks.BLOCK, P)
        np.testing.assert_allclose(a[:, -1], b[:, 0], atol=1e-3)
        d = a - h[P:-P, P:P + n]
        self.assertGreater(float(np.abs(d).max()), 3.0)
        self.assertLess(float(np.abs(d).max()), 80.0)
        m = d[:512, :512].reshape(64, 8, 64, 8).mean(axis=(1, 3))  # the low grid (240 m) hardly moves
        self.assertLess(float(np.percentile(np.abs(m), 99)), 8.0)

    def test_flat_off_keyed(self):
        from sp2td import geology as G
        layout = Layout(SEED, WorldSettings(**self.SMALL))
        k = blocks.SAMPLES + 2 * G.PAD
        np.testing.assert_array_equal(layout.finish_block(np.full((k, k), 400.0, np.float32), 0, 0, G.PAD), 400.0)
        self.assertEqual(Layout(SEED, WorldSettings(rock_relief=0.0)).block_pad, 0)
        self.assertNotEqual(WorldSettings().digest(), WorldSettings(rock_relief=0.5).digest())

    def test_map_layer_and_probe(self):
        import types
        from sp2td import geology as G, maptiles
        layout = Layout(SEED, WorldSettings(**self.SMALL))
        cache = types.SimpleNamespace(fields=None, _lru_get=lambda c, k: None, _lru_put=lambda c, k, v, n: None,
                                      unit=lambda u, v: None)
        w = types.SimpleNamespace(layout=layout, spacing=layout.spacing, map=cache)
        level, tx, ty = 7, 0, -1
        p = 2 ** level
        r = np.arange(maptiles.TILE, dtype=np.float64)
        ii = (ty * maptiles.TILE * p + (r + 0.5) * p)[:, None] * np.ones((1, maptiles.TILE))
        jj = (tx * maptiles.TILE * p + (r + 0.5) * p)[None, :] * np.ones((maptiles.TILE, 1))
        cls, bed = maptiles.geology_classes(w, level, tx, ty, ii, jj)  # zoomed out: shares on a sparse grid
        self.assertIsNone(bed)
        s = layout.spacing / 1000.0
        fine = layout.geology.classes(jj * s, -ii * s, min_km=4.0 * p * s)
        self.assertGreater(float(np.mean(cls == fine)), 0.85)
        img = maptiles.geology_image(w, level, tx, ty, ii, jj, np.full(cls.shape, 300.0), p * layout.spacing)
        self.assertEqual(img.shape, (maptiles.TILE, maptiles.TILE, 3))
        q = maptiles.probe(w, 1000.0, -2000.0)
        self.assertIn(q["rock"], G.NAMES)
