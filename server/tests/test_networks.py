"""The rewrite of the networks' sums (backend_onnx.plain_sums): run with python -m unittest from server/."""
import unittest

import numpy as np


class PlainSums(unittest.TestCase):
    def test_same_numbers(self):
        import onnx
        import onnxruntime as ort
        from onnx import TensorProto as T, helper as h, numpy_helper

        from sp2td.backend_onnx import plain_sums

        def build():
            n = h.make_node
            nodes = [n("Cast", ["a"], ["a16"], to=T.FLOAT16), n("Cast", ["b"], ["b16"], to=T.FLOAT16),
                     n("Unsqueeze", ["a16", "zero"], ["ua"]), n("Unsqueeze", ["b16", "zero"], ["ub"]),
                     n("Concat", ["ua", "ub"], ["c"], axis=0), n("Cast", ["c"], ["c32"], to=T.FLOAT),
                     n("ReduceSum", ["c32", "zero"], ["s32"], keepdims=0), n("Cast", ["s32"], ["s"], to=T.FLOAT16),
                     n("Cast", ["s"], ["y"], to=T.FLOAT),
                     # a sum over another axis has to stay
                     n("ReduceSum", ["y", "one"], ["z"], keepdims=0)]
            g = h.make_graph(nodes, "g", [h.make_tensor_value_info(x, T.FLOAT, [3, 8]) for x in "ab"],
                             [h.make_tensor_value_info("y", T.FLOAT, [3, 8]), h.make_tensor_value_info("z", T.FLOAT, [3])],
                             [numpy_helper.from_array(np.array([k], np.int64), x) for k, x in ((0, "zero"), (1, "one"))])
            return h.make_model(g, opset_imports=[h.make_opsetid("", 17)], ir_version=8)

        before, after = build(), build()
        self.assertEqual(plain_sums(after), 1)
        self.assertEqual([n.op_type for n in after.graph.node].count("Concat"), 0)
        rng = np.random.default_rng(0)
        feeds = {x: (rng.integers(-64, 64, (3, 8)) / 8).astype(np.float32) for x in "ab"}  # exact in fp16
        run = lambda m: ort.InferenceSession(m.SerializeToString(), providers=["CPUExecutionProvider"]).run(None, feeds)
        for x, y in zip(run(before), run(after)):
            np.testing.assert_array_equal(x, y)
        onnx.checker.check_model(after)


class FilesOfThisComputer(unittest.TestCase):
    """The installer's finds: only the published file is taken, wherever it stands in the list."""

    def test_take(self):
        import hashlib
        import tempfile
        from pathlib import Path

        from sp2td.models import _take

        good = b"network" * 1000
        sha = hashlib.sha256(good).hexdigest()
        with tempfile.TemporaryDirectory() as d:
            d = Path(d)
            (d / "changed").write_bytes(b"N" + good[1:])
            (d / "short").write_bytes(good[:-1])
            (d / "good").write_bytes(good)
            target = d / "new" / "x.onnx"
            self.assertFalse(_take([d / "changed", d / "short", d / "none"], target, len(good), sha))
            self.assertFalse(target.exists())
            self.assertTrue(_take([d / "changed", d / "good"], target, len(good), sha))
            self.assertEqual(target.read_bytes(), good)
            target.unlink()
            self.assertEqual((d / "good").read_bytes(), good)  # its owner's file stays

if __name__ == "__main__":
    unittest.main()
