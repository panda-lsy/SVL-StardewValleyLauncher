"""Compare one SVL PC game log per launch, without retaining or printing raw logs.

Use local paths, or --adb SERIAL with basenames from /sdcard/SVL/logs.
Rows are in argument order. Compare runs of the same instance and workload only.
Stage durations are differences between marks; asset times overlap other work.
--mods: inclusive callback wall time and current-thread CPU in microseconds.
--mod-json: add nested same-thread JSON work and first-call times (dash for older logs).
--details: GC configuration, XML root timings and same-launch cache counters.
"""
import argparse
import re
import subprocess
from pathlib import Path


HEADER = re.compile(r"\[SVL(?:\.Startup)?\] (PC|PC startup|PC assets) run=([a-f0-9]{10}); ")
INDEX = re.compile(r"\[SVL\.Startup\] packIndexes=(\d+)/(\d+); warmFailures=(\d+)")
WALK = re.compile(r"\[SVL\.Startup\] walkFiles=(\d+); walkMs=(\d+)")
PNG = re.compile(r"\[SVL\.Startup\] pngHits=(\d+)/(\d+); pngBytes=(\d+); pngStale=(\d+)")
REUSE = re.compile(r"\[SVL\.Startup\] pngHits=.*; pngReuses=(\d+); pngPaths=(\d+)")
JSON = re.compile(r"\[SVL\.Startup\] jsonHits=(\d+)/(\d+); manifestReads=(\d+); jsonBytes=(\d+); jsonStale=(\d+); jsonReadMs=(\d+)")
WORK = ("Entry", "Translations", "MetadataRead", "GameUpdate", "TickEvents", "Ticked", "SecondTick", "Unvalidated", "Json")
DLL = re.compile(r"\[SVL\.Startup\] dllIndexes=(\d+); dllPaths=(\d+)")
XML = re.compile(r"\[SVL\.Startup\] serializerHits=(\d+)/(\d+); serializerMs=(\d+)")
NAME = re.compile(r"[0-9]{8}-[0-9]{6}-[0-9]{3}-game-[0-9]+\.log")
MOD = re.compile(r"\[SVL\.Startup\] PC mod run=([a-f0-9]{10}); "
                 r"phase=(Entry|(?:GameLoop\.)?(?:GameLaunched|UpdateTicked)); "
                 r"mod=([a-zA-Z0-9_.-]{1,96}); calls=([0-9]{1,9}); "
                 r"wallUs=([0-9]{1,15}); cpuUs=(-1|[0-9]{1,15})"
                 r"(?:; jsonCalls=([0-9]{1,9}); jsonUs=([0-9]{1,15})"
                 r"(?:; firstWallUs=([0-9]{1,15}); firstCpuUs=(-1|[0-9]{1,15}))?)?\s*$")
CONFIG = re.compile(r"\[SVL\.Startup\] gcBuild=(marksweep(?:-conc)?); gcEnv=(marksweep(?:-conc)?|unknown); "
                    r"fastPath=(True|False); control=([A-Za-z][A-Za-z+]{0,255});")
DETAILS = {
    "packIndexes": ("packSnapshots",),
    "pngHits": ("pixelHits", "pixelBytes"),
    "serializerHits": ("xmlSaveGameUs", "xmlSaveGameCpuUs", "xmlFarmerUs", "xmlFarmerCpuUs"),
}


def summarize(lines, *, mods=False, details=False, mod_json=False):
    """Only the first sample belongs to first draw. Never combine different runs."""
    fields, ids, summaries = {}, set(), {}
    callbacks, extra, config = {}, {}, None
    for line in lines:
        if "[SVL.Startup] PC mod run=" in line:
            hit = MOD.search(line)
            if not hit:
                raise ValueError("invalid mod timing row")
            run, phase, mod, calls, wall, cpu, reads, duration, first, first_cpu = hit.groups()
            ids.add(run)
            if (phase, mod) in callbacks:
                raise ValueError("duplicate mod timing")
            # Avoid spreadsheet formulas even for a manifest ID beginning with '-'.
            label = "'" + mod if mod.startswith("-") else mod
            callbacks[phase, mod] = (run, phase, label, int(calls), int(wall), int(cpu))
            if mod_json:
                callbacks[phase, mod] += (int(reads), int(duration)) if reads else ("-", "-")
                callbacks[phase, mod] += (int(first), int(first_cpu)) if first else ("-", "-")
            continue
        if details:
            hit = CONFIG.search(line)
            if hit:
                if config is not None:
                    raise ValueError("duplicate startup configuration")
                config = hit.groups()
            for prefix, keys in DETAILS.items():
                if "[SVL.Startup] " + prefix + "=" in line:
                    for key in keys:
                        value = re.search(r"; " + key + r"=(-1|[0-9]{1,15})(?:;|\s*$)", line)
                        if value:
                            extra[key] = int(value.group(1))
        for pattern in (INDEX, WALK, PNG, REUSE, JSON, DLL, XML):
            hit = pattern.search(line)
            if hit:
                if pattern in summaries:
                    raise ValueError("duplicate startup counters")
                summaries[pattern] = tuple(map(int, hit.groups()))
        hit = HEADER.search(line)
        if hit:
            kind, run = hit.groups()
            ids.add(run)
            fields.setdefault(kind, line[hit.end():])
    if len(ids) != 1 or len(fields) != 3:
        raise ValueError("incomplete or mixed runs")

    def numbers(kind):
        return {key: int(value) for key, value in
                re.findall(r"\b([A-Za-z0-9]+)=([0-9]{1,16})\b", fields[kind])}

    sample, stages = numbers("PC"), numbers("PC startup")
    assets = {name: (int(count), int(ms)) for name, count, ms in
              re.findall(r"\b([A-Za-z]+)=(\d{1,10})/(\d{1,12})\b", fields["PC assets"])}
    names = ("Scan", "Metadata", "LoadMods", "ModsListed", "LaunchMods", "ModsReady",
             "FirstUpdate", "FirstDraw")
    if not all(key in stages for key in names) or any(
            stages[a] > stages[b] for a, b in zip(names, names[1:])):
        raise ValueError("missing or non-monotonic SMAPI markers")
    if sample.get("firstDrawMs") != stages["FirstDraw"]:
        raise ValueError("inconsistent first draw")
    if mods or mod_json:
        if not callbacks:
            raise ValueError("no mod timings; check ModTimings switch and first draw")
        return ids.pop(), sorted(callbacks.values(), key=lambda x: (-x[5], -x[4]))
    if details:
        run = ids.pop()
        return run, [run, sample["firstDrawMs"], *(config or ("-",) * 4),
                     *(extra.get(key, "-") for keys in DETAILS.values() for key in keys)]
    durations = [stages[b] - stages[a] for a, b in zip(names, names[1:])]
    try:
        return ids.pop(), [
            sample["mods"], sample["packs"], sample["observedErrors"], sample["firstDrawMs"],
            *durations, *summaries.get(INDEX, ("-",) * INDEX.groups),
            *assets["Lookup"], *assets["OpenPng"],
            assets.get("GameLaunched", (None, "-"))[1],
            *summaries.get(WALK, ("-",) * WALK.groups),
            *summaries.get(PNG, ("-",) * PNG.groups),
            *assets.get("DecodePng", ("-", "-")),
            *summaries.get(REUSE, ("-",) * REUSE.groups),
            *(assets.get(name, (None, "-"))[1] for name in WORK),
            *summaries.get(JSON, ("-",) * JSON.groups),
            *summaries.get(DLL, ("-",) * DLL.groups),
            *summaries.get(XML, ("-",) * XML.groups),
            assets.get("Validate", (None, "-"))[1], assets.get("Dependencies", (None, "-"))[1],
            stages.get("GameCache", "-"), stages.get("CoreReady", "-"),
        ]
    except KeyError:
        raise ValueError("incomplete workload counters") from None


def read_device(serial, names):
    # adb shell parses its arguments again. Only permit SVL-generated basenames.
    if not names or not all(NAME.fullmatch(name) for name in names):
        raise ValueError("expected SVL game log basenames")
    root = "/sdcard/SVL/logs/"
    result = subprocess.run(
        ["adb", "-s", serial, "shell", "grep", "-HE",
         r"'\[SVL(\.Startup)?\] (PC (startup |assets |mod )?run=|gcBuild=|packIndexes=|walkFiles=|pngHits=|jsonHits=|dllIndexes=|serializerHits=)'",
         *(root + name for name in names)],
        capture_output=True, timeout=35, check=True, encoding="utf-8", errors="replace")
    logs = {root + name: [] for name in names}
    for line in result.stdout.splitlines():
        path, _, body = line.partition(":")
        if path in logs:
            logs[path].append(body)
    return [logs[root + name] for name in names]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adb", metavar="SERIAL")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--mods", action="store_true")
    mode.add_argument("--mod-json", action="store_true")
    mode.add_argument("--details", action="store_true")
    parser.add_argument("logs", nargs="+")
    args = parser.parse_args()
    try:
        device = read_device(args.adb, args.logs) if args.adb else None
        rows, seen = [], set()
        for i, path in enumerate(args.logs):
            if device is None:
                with Path(path).open(encoding="utf-8", errors="replace") as lines:
                    run, row = summarize(lines, mods=args.mods, details=args.details, mod_json=args.mod_json)
            else:
                run, row = summarize(device[i], mods=args.mods, details=args.details, mod_json=args.mod_json)
            if run in seen:
                raise ValueError("duplicate run")
            seen.add(run)
            rows.extend(row if args.mods or args.mod_json else [row])
    except subprocess.CalledProcessError as error:
        parser.error(f"ADB/grep failed (exit {error.returncode}); check device and requested log names")
    except (OSError, subprocess.SubprocessError):
        parser.error("cannot read all logs; check paths or ADB connection")
    except ValueError as error:
        parser.error(str(error))
    if args.mods or args.mod_json:
        print("run,phase,mod,calls,wallUs,cpuUs" +
              (",jsonCalls,jsonUs,firstWallUs,firstCpuUs" if args.mod_json else ""))
    elif args.details:
        print("run,firstDrawMs,gcBuild,gcEnv,fastPath,control," +
              ",".join(key for keys in DETAILS.values() for key in keys))
    else:
        print("mods,packs,errors,firstDrawMs,scanMs,metadataMs,loadToListMs,listToLaunchMs,"
              "launchToReadyMs,readyToUpdateMs,updateToDrawMs,indexHits,queued,failures,"
              "lookups,lookupMs,pngOpens,pngOpenMs,gameLaunchedMs,"
              "walkFiles,walkMs,pngHits,pngPrepared,pngBytes,pngStale,pngDecodes,pngDecodeMs,"
              "pngReuses,pngPaths," + ",".join(name + "Ms" for name in WORK) +
              ",jsonHits,jsonPrepared,manifestReads,jsonBytes,jsonStale,jsonReadMs,"
              "dllIndexes,dllPaths,serializerHits,serializerCalls,serializerMs,validateMs,dependenciesMs,"
              "gameCacheAtMs,coreReadyAtMs")
    for row in rows:
        print(*row, sep=",")


if __name__ == "__main__":
    main()
