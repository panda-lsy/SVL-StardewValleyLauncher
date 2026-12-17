"""Read-only SurfaceFlinger layer presentation diagnostics (Android ADB).
See https://developer.android.com/games/optimize/framerate .
No system-wide clear/enable/disable, no raw dump is retained or printed.
"""
import argparse
import json
import math
import re
import shlex
import subprocess
import time
from pathlib import Path

HEADER = re.compile(r"^\s*layerName\s*=\s*(.+?)\s*$", re.M)
BUCKET = re.compile(r"(?<!\w)(\d+)ms\s*=\s*(\d+)")
PRESENT = re.compile(r"^\s*present(?:ToPresent|2present) histogram[^\n]*\n", re.M | re.I)
FIELD = re.compile(r"^\s*(statsStart|totalFrames|droppedFrames|lateAcquireFrames)\s*=\s*(\d+)\s*$", re.M)

def parse_dump(dump, package):
    """Use exact package/Activity ownership, never add overlay or other app frames."""
    layers = {}
    headers = list(HEADER.finditer(dump))
    global_start = FIELD.search(dump)
    epoch = int(global_start.group(2)) if global_start and global_start.group(1) == "statsStart" else None
    prefix = re.compile(r"^(?:[0-9a-fA-F]+ )?SurfaceView\[" + re.escape(package) + "/")
    for i, match in enumerate(headers):
        name = match.group(1)
        if not prefix.match(name):
            continue
        block = dump[match.end():headers[i + 1].start() if i + 1 < len(headers) else len(dump)]
        hit = PRESENT.search(block)
        if not hit:
            continue
        bins = {}
        for line in block[hit.end():].splitlines():
            values = BUCKET.findall(line)
            if not values:
                if bins:
                    break
                continue
            for ms, count in values:
                bucket = int(ms)
                if bucket in bins:
                    raise ValueError("duplicate bucket in presentation histogram")
                bins[bucket] = int(count)
        fields = {k: int(v) for k, v in FIELD.findall(block[:hit.start()])}
        if bins and "totalFrames" in fields:
            if name in layers:
                raise ValueError("ambiguous duplicate layer name")
            layers[name] = {"histogram": bins, "totalFrames": fields["totalFrames"]}
    return {"epoch": epoch, "layers": layers}

def summarize(before, after, activity, refresh_hz):
    """A delta is valid only for one unchanged exact layer in one stats epoch."""
    if before["epoch"] is None or before["epoch"] != after["epoch"]:
        return {"status": "unavailable", "reason": "stats epoch missing or changed"}
    candidates = [name for name in after["layers"] if f".{activity}]" in name]
    if len(candidates) != 1:
        return {"status": "unavailable", "reason": "missing or ambiguous target SurfaceView",
                "matching_layers": len(candidates)}
    name = candidates[0]
    if name not in before["layers"]:
        return {"status": "unavailable", "reason": "layer recreated or absent at baseline"}
    a, b = before["layers"][name], after["layers"][name]
    if a["histogram"].keys() != b["histogram"].keys() or b["totalFrames"] < a["totalFrames"]:
        return {"status": "unavailable", "reason": "histogram schema changed or reset"}
    delta = {ms: b["histogram"][ms] - count for ms, count in a["histogram"].items()}
    if any(v < 0 for v in delta.values()):
        return {"status": "unavailable", "reason": "histogram counters reset"}
    n = sum(delta.values())
    if n < 2 or delta.get(0, 0) or sum(ms * count for ms, count in delta.items()) <= 0:
        return {"status": "unavailable", "reason": "insufficient or zero-ms presentation intervals"}
    def percentile(q):
        rank = math.ceil(n * q)
        cumulative = 0
        for ms, count in sorted(delta.items()):
            cumulative += count
            if cumulative >= rank:
                return ms
    mean_ms = sum(ms * count for ms, count in delta.items()) / n
    return {"status": "ok", "source": "SurfaceFlinger presentToPresent histogram delta",
            "layer": name, "intervals": n, "layer_frame_delta": b["totalFrames"] - a["totalFrames"],
            "estimated_present_fps": round(1000 / mean_ms, 2),
            "p95_bucket_ms": percentile(.95), "p99_bucket_ms": percentile(.99),
            "max_bucket_ms": max(ms for ms, count in delta.items() if count),
            "over_1_5x_budget": sum(count for ms, count in delta.items() if ms > 1500 / refresh_hz),
            "refresh_hz": refresh_hz,
            "histogram_delta": {ms: count for ms, count in delta.items() if count},
            "note": "Histogram buckets are quantized/clamped; includes idle gaps; not GPU execution time."}

def find_surface_layer(listing, package, activity):
    pattern = re.compile(r"^(?:[0-9a-fA-F]+ )?SurfaceView\[" + re.escape(package) +
                         r"/[^\]]*\." + re.escape(activity) + r"\](?:@\d+)?\(BLAST\).*")
    matches = []
    for line in listing.splitlines():
        name = line.strip()
        if name.startswith("RequestedLayerState{"):
            name = name[len("RequestedLayerState{"):].split(" parentId=", 1)[0].rstrip("}")
        if pattern.fullmatch(name):
            matches.append(name)
    if len(set(matches)) != 1:
        raise ValueError("missing or ambiguous target BLAST SurfaceView")
    return matches[0]

def parse_latency(output):
    lines = output.splitlines()
    period = int(lines[0].strip())
    if not 1_000_000 <= period <= 1_000_000_000:
        raise ValueError("invalid refresh period")
    actual = set()
    for line in lines[1:]:
        fields = line.split()
        if len(fields) != 3:
            continue
        try:
            _, present, _ = map(int, fields)
        except ValueError:
            continue
        # Column 2 is actual present time. Exclude unused and pending-fence slots.
        if 0 < present < 9223372036854775807:
            actual.add(present)
    return period, actual

def summarize_latency(points, period, elapsed):
    if len(points) < 3:
        return {"status": "unavailable", "reason": "fewer than three new presentation timestamps"}
    sorted_points = sorted(points)
    intervals = sorted((b - a) / 1e6 for a, b in zip(sorted_points, sorted_points[1:]))
    n = len(intervals)
    budget = period / 1e6
    return {"status": "ok", "source": "SurfaceFlinger layer latency actual presentation timestamps",
            "new_presentations": len(points), "intervals": n,
            "estimated_present_fps": round(1000 * n / sum(intervals), 2),
            "p95_ms": round(intervals[math.ceil(n * .95) - 1], 3),
            "p99_ms": round(intervals[math.ceil(n * .99) - 1], 3),
            "max_ms": round(intervals[-1], 3),
            "over_1_5x_budget": sum(ms > budget * 1.5 for ms in intervals),
            "refresh_hz": round(1e9 / period, 2),
            "sample_seconds": round(elapsed, 2),
            "note": "New distinct presentations only; includes gaps between updates, not GPU execution time."}

def capture_latency(args, foreground):
    def listing():
        return find_surface_layer(adb(args, "dumpsys", "SurfaceFlinger", "--list"), args.package, args.activity)
    layer = listing()
    def read():
        return parse_latency(adb(args, "dumpsys", "SurfaceFlinger", "--latency", shlex.quote(layer)))
    period, baseline = read()
    if abs(1e9 / period - args.refresh_hz) > args.refresh_hz * .03:
        return {"status": "unavailable", "reason": "verified display rate and latency refresh period differ"}
    latest = max(baseline, default=0)
    previous = baseline
    points = set()
    start = time.monotonic()
    while time.monotonic() - start < args.seconds:
        time.sleep(.25)
        current_period, current = read()
        if abs(current_period - period) > period * .03:
            return {"status": "unavailable", "reason": "refresh period changed"}
        if previous and current and not (previous & current):
            return {"status": "unavailable", "reason": "latency ring overlap lost; possible missing frames"}
        points.update(value for value in current if value > latest)
        if current:
            previous = current
    if not foreground() or listing() != layer:
        return {"status": "unavailable", "reason": "foreground or SurfaceView changed"}
    result = summarize_latency(points, period, time.monotonic() - start)
    result["layer"] = layer
    return result

def adb(args, *command):
    return subprocess.run([args.adb, *(['-s', args.serial] if args.serial else []), 'shell', *command],
                          check=True, capture_output=True, text=True, encoding="utf-8", errors="replace",
                          timeout=30).stdout

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adb", default="adb")
    parser.add_argument("--serial")
    parser.add_argument("--package", default="io.qzz.svl.steaminstallpreview")
    parser.add_argument("--activity", choices=["MainActivity", "PcGameHostProbeActivity"], default="MainActivity")
    parser.add_argument("--seconds", type=float, default=10)
    parser.add_argument("--source", choices=["latency", "timestats"], default="latency")
    parser.add_argument("--refresh-hz", type=float, required=True, help="Verified display refresh rate for this sample")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if not 2 <= args.seconds <= 60 or not 1 <= args.refresh_hz <= 500:
        parser.error("seconds must be 2–60 and refresh-hz 1–500")
    def foreground():
        state = adb(args, "dumpsys", "activity", "activities")
        return any(args.package + "/" in line and "." + args.activity in line
                   for line in state.splitlines() if "topResumedActivity" in line)
    def snapshot():
        return parse_dump(adb(args, "dumpsys", "SurfaceFlinger", "--timestats", "-dump", "-maxlayers", "10000"), args.package)
    try:
        if not foreground():
            result = {"status": "unavailable", "reason": "target Activity not foreground"}
        elif args.source == "latency":
            result = capture_latency(args, foreground)
        else:
            before = snapshot()
            if not any(f".{args.activity}]" in name for name in before["layers"]):
                result = {"status": "unavailable", "reason": "target SurfaceView absent from current stats pool; no global reset performed"}
            else:
                start = time.monotonic()
                time.sleep(args.seconds)
                after = snapshot()
                if not foreground():
                    result = {"status": "unavailable", "reason": "foreground changed during sample"}
                else:
                    result = summarize(before, after, args.activity, args.refresh_hz)
                    result["sample_seconds"] = round(time.monotonic() - start, 2)
    except (OSError, ValueError, subprocess.SubprocessError) as exc:
        result = {"status": "unavailable", "reason": type(exc).__name__}
    output = json.dumps(result, ensure_ascii=True, indent=2)
    print(output)
    if args.output:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(output + "\n", encoding="utf-8")
    return 0 if result["status"] == "ok" else 2

if __name__ == "__main__":
    raise SystemExit(main())
