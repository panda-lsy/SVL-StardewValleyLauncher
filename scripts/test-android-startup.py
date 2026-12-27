import importlib.util
import unittest
from pathlib import Path
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("startup", Path(__file__).with_name("android-startup.py"))
startup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(startup)

LOG = """[SVL.Startup] packIndexes=2/3; warmFailures=1
[SVL] PC run=0123456789; firstDrawMs=950; mods=4; packs=3; observedErrors=0
[SVL.Startup] PC startup run=0123456789; offsetsMs=[Scan=10,Metadata=50,LoadMods=100,ModsListed=145,LaunchMods=160,ModsReady=260,FirstUpdate=900,FirstDraw=950]
[SVL.Startup] PC assets run=0123456789; calls/inclusiveMs=[Lookup=45/6,OpenPng=30/140,GameLaunched=1/430]
[SVL] PC run=0123456789; firstDrawMs=950; mods=4; packs=3; observedErrors=9
"""


class Tests(unittest.TestCase):
    def test_mod_rows_are_sorted_by_cpu_and_bound_to_the_same_launch(self):
        one = "[SVL.Startup] PC mod run=0123456789; phase=Entry; mod=sample.A; calls=1; wallUs=3000; cpuUs=-1"
        two = one.replace("Entry", "GameLoop.UpdateTicked").replace("cpuUs=-1", "cpuUs=1900")
        lines = LOG.splitlines()
        run, rows = startup.summarize([*lines, one, two], mods=True)
        self.assertEqual((run, rows), startup.summarize([*lines, one, two + "; jsonCalls=81; jsonUs=600"], mods=True))
        _, data = startup.summarize([*lines, one, two + "; jsonCalls=81; jsonUs=600"], mod_json=True)
        self.assertEqual(data, [rows[0] + (81, 600, "-", "-"), rows[1] + ("-",) * 4])
        recent = two + "; jsonCalls=81; jsonUs=600; firstWallUs=2500; firstCpuUs=1800"
        self.assertEqual(startup.summarize([*lines, recent], mod_json=True)[1],
                         [rows[0] + (81, 600, 2500, 1800)])
        self.assertEqual(rows, [(run, "GameLoop.UpdateTicked", "sample.A", 1, 3000, 1900),
                                (run, "Entry", "sample.A", 1, 3000, -1)])
        self.assertEqual(startup.summarize(lines), startup.summarize([*lines, one]))
        for extra in ([], [one, one], [one.replace("0123456789", "abcdef1234")],
                      [one.replace("sample.A", "not/an/id")]):
            with self.assertRaises(ValueError):
                startup.summarize([*lines, *extra], mods=True)

    def test_optional_gc_cache_and_xml_details_do_not_change_default_csv(self):
        lines = LOG.splitlines()
        lines[0] += "; packSnapshots=1"
        lines.extend([
            "[SVL.Startup] gcBuild=marksweep; gcEnv=unknown; fastPath=True; control=PixelReuse; disabled=[PixelReuse]",
            "[SVL.Startup] pngHits=2/2; pngBytes=20; pngStale=0; pixelHits=0; pixelBytes=0",
            "[SVL.Startup] serializerHits=3/5; serializerMs=11; xmlSaveGameUs=7421; xmlSaveGameCpuUs=5176; "
            "xmlFarmerUs=1832; xmlFarmerCpuUs=-1",
        ])
        run, row = startup.summarize(lines, details=True)
        self.assertEqual(row, [run, 950, "marksweep", "unknown", "True", "PixelReuse", 1, 0, 0, 7421, 5176, 1832, -1])
        self.assertEqual(len(startup.summarize(lines)[1]), 53)

    def test_offsets_not_overlapping_totals_and_only_first_sample(self):
        run, row = startup.summarize(LOG.splitlines())
        self.assertEqual(run, "0123456789")
        self.assertEqual(row, [4, 3, 0, 950, 40, 50, 45, 15, 100, 640, 50, 2, 3, 1, 45, 6, 30, 140, 430]
                         + ["-"] * 34)
        _, before = startup.summarize(LOG.splitlines()[1:])
        self.assertEqual(before[11:14], ["-"] * 3)

    def test_walk_and_png_counters_are_optional_and_must_be_unique(self):
        walk = "[SVL.Startup] walkFiles=410; walkMs=32"
        png = "[SVL.Startup] pngHits=12/14; pngBytes=8506; pngStale=1"
        lines = LOG.replace("OpenPng=30/140", "OpenPng=30/140,DecodePng=30/65").splitlines()
        _, row = startup.summarize([walk, *lines, png])
        self.assertEqual(row[19:29], [410, 32, 12, 14, 8506, 1, 30, 65, "-", "-"])
        self.assertEqual(startup.summarize(lines)[1][19:29], ["-"] * 6 + [30, 65, "-", "-"])
        _, reused = startup.summarize([*lines, png + "; pngReuses=5; pngPaths=21"])
        self.assertEqual(reused[27:29], [5, 21])
        for duplicate in (walk, png):
            with self.assertRaises(ValueError):
                startup.summarize([walk, *lines, png, duplicate])

    def test_startup_events_and_json_do_not_replace_legacy_fields(self):
        json = "[SVL.Startup] jsonHits=3/4; manifestReads=1; jsonBytes=45; jsonStale=1; jsonReadMs=6"
        lines = LOG.replace("Lookup=45/6", "Entry=2/48,Ticked=1/36,Json=3/11,Lookup=45/6").splitlines()
        _, row = startup.summarize([json, *lines])
        self.assertEqual(row[29:44], [48, "-", "-", "-", "-", 36, "-", "-", 11, 3, 4, 1, 45, 1, 6])
        with self.assertRaises(ValueError):
            startup.summarize([json, *lines, json])

    def test_optional_validation_and_serializer_timings(self):
        lines = LOG.replace("Lookup=", "Validate=1/7,Dependencies=1/13,Lookup=").splitlines()
        lines.extend(["[SVL.Startup] dllIndexes=19; dllPaths=200",
                      "[SVL.Startup] serializerHits=3/5; serializerMs=225"])
        self.assertEqual(startup.summarize(lines)[1][44:], [19, 200, 3, 5, 225, 7, 13, "-", "-"])

    def test_reject_mixed_truncated_or_inconsistent_measurements(self):
        for bad in (LOG.replace("0123456789", "abcdef1234", 1),
                    LOG.replace("FirstUpdate=900", "FirstUpdate=1900"),
                    LOG.replace("FirstDraw=950", "FirstDraw=951"),
                    LOG.split("PC assets")[0]):
            with self.assertRaises(ValueError):
                startup.summarize(bad.splitlines())

    @patch.object(startup.subprocess, "run")
    def test_device_names_are_validated_before_invoking_adb(self, run):
        for bad in ("../file", "20261226-191716-955-game-13519.log;id", "launcher.log"):
            with self.assertRaises(ValueError):
                startup.read_device("test", [bad])
        run.assert_not_called()

    @patch.object(startup.subprocess, "run")
    def test_batch_keeps_runs_and_untagged_indexes_separate(self, run):
        names = ["20261226-191716-955-game-13519.log", "20261226-191226-754-game-12092.log"]
        run.return_value.stdout = "\n".join(
            "/sdcard/SVL/logs/" + names[i] + ":" + line
            for i in (1, 0) for line in LOG.splitlines()[i:])
        after, before = startup.read_device("test", names)
        self.assertEqual(startup.summarize(after)[1][11], 2)
        self.assertEqual(startup.summarize(before)[1][11], "-")


if __name__ == "__main__":
    unittest.main()
