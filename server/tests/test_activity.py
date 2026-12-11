"""/health's "activity": what the generator is making and how much waits (the flight panel shows it). No networks."""

import json
import queue
import sys
import threading
import types
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from sp2td import server as S  # noqa: E402


def bare_server():
    s = object.__new__(S.Server)
    s.cond = threading.Condition()
    s.queue, s.seq, s.pending, s.busy = [], iter(range(10**6)), {}, {}
    s.finish_queue = queue.PriorityQueue()
    s.finish_slots = threading.BoundedSemaphore(8)
    s.stats = {}
    s.world = types.SimpleNamespace(planning=(3, 36))
    s._finish = lambda job: job.done.set()
    return s


class Activity(unittest.TestCase):
    def test_counts_each_waiting_job_once(self):
        s = bare_server()
        a, b, c, taken = (S.Job("block", "w", k, 0) for k in range(4))
        s._push(a, S.PRIO_PREGEN)
        s._push(a, S.PRIO_INTERACTIVE)  # asked again by the flight
        s._push(b, S.PRIO_PREGEN)
        s._push(c, S.PRIO_MAP)
        taken.taken = True
        s._push(taken, S.PRIO_INTERACTIVE)
        got = s.activity()
        self.assertEqual((got["flight"], got["start"], got["map"]), (1, 1, 1))
        self.assertEqual((got["running"], got["planning"]), ([], (3, 36)))
        self.assertEqual(json.loads(json.dumps(got))["planning"], [3, 36])

    def test_follows_a_job_through_both_halves(self):
        s = bare_server()
        s._load_networks = lambda: None
        seen, gates = [], {"gpu": threading.Event(), "cpu": threading.Event()}
        at = {"gpu": threading.Event(), "cpu": threading.Event()}

        def half(name):
            at[name].set()
            gates[name].wait(10)

        def run(job):
            half("gpu")
            return lambda: half("cpu")

        s._run = run
        threading.Thread(target=s.run_worker, daemon=True).start()
        threading.Thread(target=s._finisher, daemon=True).start()
        job = S.Job("fine", "w", 5, -2)
        s._push(job, S.PRIO_INTERACTIVE)
        for name in ("gpu", "cpu"):
            self.assertTrue(at[name].wait(30))
            seen.append([(r["kind"], r["a"], r["b"], r["on"]) for r in s.activity()["running"]])
            gates[name].set()
        self.assertTrue(job.done.wait(10))
        self.assertEqual(seen, [[("fine", 5, -2, "gpu")], [("fine", 5, -2, "cpu")]])
        self.assertEqual(s.activity()["running"], [])


if __name__ == "__main__":
    unittest.main()
