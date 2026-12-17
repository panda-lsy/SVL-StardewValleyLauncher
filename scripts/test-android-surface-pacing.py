import importlib.util
import unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location("pacing", Path(__file__).with_name("android-surface-pacing.py"))
pacing = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pacing)
PACKAGE = "io.qzz.svl.steaminstallpreview"
LAYER = f"SurfaceView[{PACKAGE}/crc123.MainActivity](BLAST)#42"

def dump(layer=LAYER, epoch=100, counts=(20, 2, 0), total=23):
    return f"""SurfaceFlinger TimeStats:
statsStart = {epoch}
layerName = {layer}
totalFrames = {total}
presentToPresent histogram:
0ms=0 8ms={counts[0]} 16ms={counts[1]} 50ms={counts[2]}
post2present histogram:
8ms=100 16ms=100
layerName = SurfaceView[other.app/.MainActivity](BLAST)#9
totalFrames = 123
present2present histogram:
0ms=0 8ms=120 16ms=2 50ms=0
"""

class Tests(unittest.TestCase):
    def test_only_target_delta(self):
        a = pacing.parse_dump(dump(), PACKAGE)
        b = pacing.parse_dump(dump(counts=(120, 8, 2), total=131), PACKAGE)
        result = pacing.summarize(a, b, "MainActivity", 120)
        self.assertEqual(list(a["layers"]), [LAYER])
        self.assertEqual(result["status"], "ok")
        self.assertEqual(result["intervals"], 108)
        self.assertEqual(result["p95_bucket_ms"], 16)
        self.assertEqual(result["p99_bucket_ms"], 50)
        self.assertEqual(result["over_1_5x_budget"], 8)

    def test_reset_and_recreation_fail_closed(self):
        a = pacing.parse_dump(dump(), PACKAGE)
        for changed in (dump(epoch=101), dump(layer=LAYER.replace("#42", "#43")),
                        dump(counts=(1, 0, 0), total=1), dump()):
            b = pacing.parse_dump(changed, PACKAGE)
            self.assertEqual(pacing.summarize(a, b, "MainActivity", 120)["status"], "unavailable")

    def test_latency_filters_pending_and_repeated_presentations(self):
        layer = "374640b " + LAYER
        listing = f"RequestedLayerState{{{layer} parentId=12}}\nRequestedLayerState{{Background for {layer} parentId=12}}"
        self.assertEqual(pacing.find_surface_layer(listing, PACKAGE, "MainActivity"), layer)
        period, points = pacing.parse_latency("8333333\n0 0 0\n1 100000000 2\n3 108333333 4\n3 108333333 4\n0 9223372036854775807 0\n4 116666666 5")
        self.assertEqual(len(points), 3)
        summary = pacing.summarize_latency(points, period, 1.0)
        self.assertAlmostEqual(summary["estimated_present_fps"], 120)
        self.assertEqual(summary["intervals"], 2)
        self.assertEqual(pacing.summarize_latency({1, 2}, period, 1)["status"], "unavailable")

    def test_other_layers_not_substitute(self):
        a = pacing.parse_dump(dump(layer=f"{PACKAGE}/.MainActivity#42"), PACKAGE)
        self.assertFalse(a["layers"])
        self.assertEqual(pacing.summarize(a, a, "MainActivity", 120)["status"], "unavailable")

if __name__ == "__main__":
    unittest.main()
