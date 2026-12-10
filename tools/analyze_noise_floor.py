import json, io, statistics, os

p = os.path.join(os.environ["LOCALAPPDATA"], "ClearWin", "outcomes", "outcomes.jsonl")
rows = [json.loads(l) for l in io.open(p, encoding="utf-8-sig") if l.strip()]
ctrl = [r for r in rows if r["kind"] == "control"]
order = rows[0]["metric_order"].split(",")

# Mirrors MetricWeight in src/OutcomeProbe.cs exactly, in metric_order.
# Verified against the source: 0.22, 0.12, 0.08, 0.14, 0.00, 0.00, 0.10,
# 0.08, 0.06, 0.04 (sums to 0.84; DPC and ISR are 0.00, dead on this hardware).
# BuildRecord renormalises by weightSum of available metrics, so effective
# weights in the reward calculation sum to 1.0 over the live metrics.
WEIGHT = {
    "avail_ram_mb": 0.22, "commit_pct": 0.12, "page_faults_per_sec": 0.08,
    "cpu_pct": 0.14, "dpc_pct": 0.00, "isr_pct": 0.00,
    "disk_queue_length": 0.10, "ctx_switches_per_sec": 0.08,
    "frame_time_ms": 0.06, "cpu_temp_c": 0.04,
}
# Don't assert sum == 1.0 here; BuildRecord renormalises by weightSum of
# available metrics. The assertion belongs in the probe itself.

print("=== per-metric noise contribution to reward ===")
print("weighted_sd = stdev(raw_delta) * weight  (reward units, before renormalisation)")
print()
print("%-24s %8s %10s %12s %14s" % ("metric", "weight", "sd_raw", "weighted_sd", "share_of_noise"))

contrib = {}
for m, name in enumerate(order):
    vals = [r["raw_delta"][m] for r in ctrl if r["raw_delta"][m] is not None]
    if len(vals) < 2:
        continue
    sd = statistics.stdev(vals)
    contrib[name] = sd * WEIGHT.get(name, 0.0)

total = sum(contrib.values())
for name, c in sorted(contrib.items(), key=lambda kv: -kv[1]):
    m = order.index(name)
    vals = [r["raw_delta"][m] for r in ctrl if r["raw_delta"][m] is not None]
    sd = statistics.stdev(vals)
    print("%-24s %8.2f %10.4f %12.4f %13.1f%%" % (
        name, WEIGHT.get(name, 0.0), sd, c, 100.0 * c / total if total else 0))

print()
print("total weighted noise (sum of weighted sd): %.4f reward units" % total)
print()
print("=== how many control windows would a real action need to be distinguishable? ===")
print("reward stdev across these 15 controls: %.4f" % statistics.stdev([r["reward"] for r in ctrl]))
print("A real action's mean reward must exceed roughly 2x that to be credible,")
print("i.e. about %.2f on a [-1, 1] scale." % (2 * statistics.stdev([r["reward"] for r in ctrl])))
print()
print("=== dead metrics ===")
for m, name in enumerate(order):
    vals = [r["raw_delta"][m] for r in ctrl if r["raw_delta"][m] is not None]
    if vals and all(v == 0.0 for v in vals):
        print("   %-24s constant 0.0 in all %d windows; weight %.2f carries no information"
              % (name, len(vals), WEIGHT.get(name, 0.0)))
