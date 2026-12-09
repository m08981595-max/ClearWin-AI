import json, io, statistics, os

p = os.path.join(os.environ["LOCALAPPDATA"], "ClearWin", "outcomes", "outcomes.jsonl")
# utf-8-sig: Append() writes with Encoding.UTF8, which emits a BOM. The C#
# reader tolerates it, but a plain json.loads does not.
rows = [json.loads(l) for l in io.open(p, encoding="utf-8-sig") if l.strip()]
print("records:", len(rows))

order = rows[0]["metric_order"].split(",")
ctrl = [r for r in rows if r["kind"] == "control"]
print("controls:", len(ctrl), " actions:", len([r for r in rows if r["kind"] != "control"]))
print()

print("=== per-window confidence / reward ===")
for i, r in enumerate(ctrl):
    print("  %2d conf=%.2f reward=%+.4f pre=%d post=%d ctrl_n=%d" % (
        i + 1, r["confidence"], r["reward"], r["pre_samples"], r["post_samples"], r["control_count"]))
print()

print("=== measured metrics: presence and drift ===")
print("%-24s %6s %10s %12s %12s" % ("metric", "n", "has", "median_raw", "stdev_raw"))
for m, name in enumerate(order):
    vals = [r["raw_delta"][m] for r in ctrl if r["raw_delta"][m] is not None]
    if not vals:
        print("%-24s %6d %10s %12s %12s" % (name, 0, "-", "-", "-"))
        continue
    med = statistics.median(vals)
    sd = statistics.stdev(vals) if len(vals) > 1 else 0.0
    print("%-24s %6d %10s %+12.5f %12.5f" % (name, len(vals), "yes", med, sd))
print()

print("=== drift baseline as BuildBaseline would compute it ===")
# BuildBaseline takes the median of raw_delta over controls, per metric,
# and marks Has[m] only when at least 3 controls contributed.
baseline = {}
for m, name in enumerate(order):
    vals = [r["raw_delta"][m] for r in ctrl if r["raw_delta"][m] is not None]
    if len(vals) >= 3:
        baseline[name] = statistics.median(vals)
print("metrics with a usable baseline: %d / %d" % (len(baseline), len(order)))
for k, v in baseline.items():
    print("   %-24s %+.6f" % (k, v))
print()

print("=== unmeasured metrics (no state provider attached) ===")
for m, name in enumerate(order):
    if all(r["raw_delta"][m] is None for r in ctrl):
        print("   " + name)
print()

print("=== reward spread across control windows ===")
rew = [r["reward"] for r in ctrl]
print("  min %+.4f  max %+.4f  mean %+.4f  stdev %.4f" % (
    min(rew), max(rew), statistics.mean(rew), statistics.stdev(rew) if len(rew) > 1 else 0))
print("  A control window should score near zero: any spread here is the noise")
print("  floor a real action must clear to be credited with anything.")
