// Author the weight file that the C# hybrid engine loads.
//
// Why this file exists:
//   The C# engine (src/SmartAgent.HybridAI.cs -> ApplyNeuralThirdPartyPass)
//   builds 9 inputs in its OWN order and on a 0..100 scale. The Python/WebUI
//   policy (clearwin_ai_weights.json, version 23.x) uses another order on a
//   0..1 scale. Loading that policy here fed 0..100 values into 0..1 weights.
//   The two spaces are kept in two files, and each file declares its mapping.
//
// The C# pass only needs a kill score for one background process. The model
// below is deliberately small and auditable: a conservative linear score that
// rises with process working set and RAM pressure. It is NOT oracle-trained,
// because the physics oracle describes system-wide actions, not one process.
//
//   bun run tools/author_csharp_baseline.ts

import { writeFileSync } from "node:fs";
import { join, resolve } from "node:path";

const A = 6; // actions
const H = 16; // hidden units
const I = 9; // inputs

export const CSHARP_FEATURE_ORDER = [
  "ram_pct",
  "cpu_pct",
  "process_ws_mb_log",
  "idle_pct",
  "background_flag",
  "known_hog_flag",
  "gpu_pct",
  "pagefile_pressure_pct",
  "hour_of_day_pct",
];
export const CSHARP_FEATURE_SCALE = "0..100";

const zeros = (rows: number, cols: number) => Array.from({ length: rows }, () => new Array(cols).fill(0));

const weights = zeros(A, I);
// 3 THROTTLE_BACKGROUND_APPS: helps when the app is big and RAM is loaded.
weights[3][0] = 0.012; // RAM %
weights[3][2] = 0.03; // log10(private MB) * 20
// 4 EMERGENCY_RAM_RECOVERY: only for a large app under real RAM pressure.
weights[4][0] = 0.04;
weights[4][2] = 0.035;
// 0 MAINTAIN, 1 TRIM, 2 DEFRAG, 5 BUS are pinned below every kill candidate.
const biases = [-5.0, -5.0, -5.0, -2.6, -5.5, -5.0];

const data = {
  version: "22.1-csharp-per-process-policy",
  architecture: "Linear per-process kill scorer; residual MLP present but zeroed (9 -> 16 -> 6)",
  updated_at: new Date().toISOString().replace("T", " ").slice(0, 19),
  total_training_iterations: 0,
  cumulative_reward: 0,
  learning_rate: 0,
  residual_scale: 0.2,
  feature_order: CSHARP_FEATURE_ORDER,
  feature_scale: CSHARP_FEATURE_SCALE,
  target_consumer: "csharp_hybrid",
  training: "hand-tuned conservative rule, NOT oracle-trained (see tools/author_csharp_baseline.ts)",
  weights,
  biases,
  mlp_hidden_weights: zeros(H, I),
  mlp_hidden_biases: new Array(H).fill(0),
  mlp_output_weights: zeros(A, H),
  mlp_output_biases: new Array(A).fill(0),
  supervisor_notes:
    "Separate from the Python/WebUI policy (clearwin_ai_weights.json, 0..1 scale). " +
    "This file is the only weight file the C# hybrid engine may load. " +
    "Kill candidates are THROTTLE/EMERGENCY; small background apps stay untouched.",
};

const engineDir = resolve(import.meta.dir, "..");
const target = join(engineDir, "Resources", "AI", "ai_baseline.json");
writeFileSync(target, JSON.stringify(data, null, 2) + "\n", "utf8");
console.log("wrote " + target);

// Mirror of PredictHybridAction() so the shipped numbers can be read here.
function score(f: number[]): number[] {
  const s = new Array(A).fill(0);
  for (let a = 0; a < A; a++) {
    let v = data.biases[a];
    for (let i = 0; i < I; i++) v += data.weights[a][i] * f[i];
    s[a] = v;
  }
  return s;
}
const kill = (s: number[]) => Math.max(s[0], s[2], s[3], s[4]);

const cases: Array<[string, number, number, number]> = [
  ["tiny 60 MB, RAM 45%", 60, 45, 10],
  ["small 250 MB, RAM 60%", 250, 60, 15],
  ["medium 800 MB, RAM 70%", 800, 70, 25],
  ["large 1800 MB, RAM 80%", 1800, 80, 30],
  ["huge 3000 MB, RAM 92%", 3000, 92, 40],
];
console.log("process WS / RAM%  ->  kill score (threshold 0.15)  decision");
for (const [name, mb, ram, cpu] of cases) {
  const f = [ram, cpu, Math.log10(Math.max(1, mb)) * 20, 100, 1, 0, 5, ram * 0.5, 12 / 23 * 100];
  const k = kill(score(f));
  console.log(`  ${name.padEnd(24)} -> ${k.toFixed(3)}  ${k >= 0.15 ? "KILL" : "keep"}`);
}
