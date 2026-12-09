// ClearWin AI weight trainer / verifier.
// Mirrors clearwin_ai_trainer.py exactly: 9 features, 6 actions, 16 hidden,
// residual MLP 9 -> 16 -> 6, the same physics oracle and the same safety gates.
//
//   bun run tools/ai_weight_trainer.ts --train --write
//   bun run tools/ai_weight_trainer.ts --eval-only
//
// It trains the policy to follow the physics oracle inside the safety gates,
// then reports measured agreement and average reward for the OLD weights and
// the NEW weights on a held-out scenario set.

import { readFileSync, writeFileSync, existsSync, copyFileSync, mkdirSync } from "node:fs";
import { dirname, join, resolve } from "node:path";

const NUM_FEATURES = 9;
const NUM_ACTIONS = 6;
const NUM_HIDDEN = 16;
const DEFAULT_RESIDUAL = 0.2;

// The C# hybrid engine builds 9 inputs in ANOTHER order on a 0..100 scale
// (RAM%, CPU%, log10(private MB)*20, idle%, background flag, known-hog flag,
// GPU%, pagefile pressure%, hour-of-day%). A policy trained on the 0..1 vector
// below must never be loaded there: 0..100 values into 0..1 weights give huge
// logits. The two spaces live in two files, and each file declares its mapping.
export const POLICY_FEATURE_ORDER = [
  "ram_pct",
  "commit_pct",
  "cpu_pct",
  "idle_min",
  "bloat_ratio",
  "crit_flag",
  "disk_feature",
  "trim_cooldown",
  "aspm_hazard",
];
export const POLICY_FEATURE_SCALE = "0..1";

const CSHARP_FEATURE_ORDER = [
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
const CSHARP_FEATURE_SCALE = "0..100";

const ACTION_NAMES = [
  "MAINTAIN_STEADY_STATE",
  "TRIM_PROCESS_WORKING_SETS",
  "TRIGGER_IDLE_HDD_DEFRAG",
  "THROTTLE_BACKGROUND_APPS",
  "EMERGENCY_RAM_RECOVERY",
  "ENFORCE_BUS_AND_POWER_STABILITY",
];

// ---------------------------------------------------------------- utilities
function mulberry32(seed: number) {
  let a = seed >>> 0;
  return function () {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}
const r4 = (x: number) => Math.round(x * 10000) / 10000;

// ------------------------------------------------------------ state / features
export interface RawState {
  ramUsedPct: number;   // 0..100
  commitPct: number;    // 0..100
  cpuPct: number;       // 0..100
  idleMinutes: number;
  bloatRatio: number;   // largest WS / total RAM
  diskMbS: number;
  diskLatencyMs: number;
  trimCooldown: boolean;
  defragCooldown: boolean;
  aspmHazard: boolean;
  totalRamMb: number;
}

function diskFeature(s: RawState): number {
  const thrashing = s.diskLatencyMs > 35.0 || (s.diskMbS > 30.0 && s.diskLatencyMs > 15.0);
  if (thrashing) return 1.0;
  return r4(Math.min(Math.max(s.diskMbS / 30.0, s.diskLatencyMs / 50.0) * 0.5, 0.5));
}

export function features(s: RawState): number[] {
  const freeRamMb = s.totalRamMb * (1 - s.ramUsedPct / 100);
  const crit = freeRamMb < 1800.0 || s.ramUsedPct > 75.0;
  return [
    r4(s.ramUsedPct / 100),
    r4(s.commitPct / 100),
    r4(s.cpuPct / 100),
    Math.min(r4(s.idleMinutes / 15.0), 1.5),
    Math.min(r4(s.bloatRatio), 1.0),
    crit ? 1.0 : 0.0,
    diskFeature(s),
    s.trimCooldown ? 1.0 : 0.0,
    s.aspmHazard ? 1.0 : 0.0,
  ];
}

// ------------------------------------------------------------- physics oracle
export function physicsTarget(s: RawState): number {
  const freeRamMb = s.totalRamMb * (1 - s.ramUsedPct / 100);
  const thrashing = s.diskLatencyMs > 35.0 || (s.diskMbS > 30.0 && s.diskLatencyMs > 15.0);

  if (s.aspmHazard) return 5;
  if (freeRamMb < 1800.0 || s.ramUsedPct > 75.0) return 4;
  if (
    s.idleMinutes >= 15.0 && !s.defragCooldown && !s.trimCooldown &&
    s.cpuPct < 35.0 && s.ramUsedPct < 60.0 && s.diskMbS < 3.0 && s.diskLatencyMs < 15.0
  ) return 2;
  if (s.cpuPct > 70.0 || thrashing) return 3;
  if (s.ramUsedPct > 60.0 && !s.trimCooldown && !thrashing && s.diskMbS < 20.0) return 1;
  return 0;
}

// Same gates as compute_action_distribution() in clearwin_ai_trainer.py.
export function gateAllowed(f: number[], s: RawState): boolean[] {
  const ok = new Array<boolean>(NUM_ACTIONS).fill(true);
  if (f[2] >= 0.70 || f[6] >= 0.8) ok[0] = false;
  // 0.3334 keeps the trim gate exactly in step with the physics limit of
  // 20 MB/s (disk feature = MB/s / 60 below the thrashing threshold).
  if (f[0] <= 0.60 || f[7] > 0.5 || f[6] >= 0.3333 || f[5] > 0.5 || f[2] >= 0.70) ok[1] = false;
  if (f[3] < 1.0 || s.defragCooldown || f[6] >= 0.05 || f[0] >= 0.60 || f[2] >= 0.35 || f[7] > 0.5) ok[2] = false;
  if (f[2] < 0.68 && f[6] < 0.8) ok[3] = false;
  if (f[5] < 0.5) ok[4] = false;
  if (f[8] < 0.5) ok[5] = false;
  return ok;
}

// Strict priority order of corrective actions, same as the physics oracle.
const PRIORITY = [5, 4, 2, 3, 1, 0];

// The target the trained policy must reproduce: the physics target when the
// safety gate permits it, otherwise the most useful legal action.
// Note the runtime dead zone at exactly 70% CPU: the gate blocks MAINTAIN at
// >= 70% while physics asks for THROTTLE only above 70%. The oracle resolves
// it in favour of the legal action instead of asking for a blocked one.
export function oracle(s: RawState): number {
  const f = features(s);
  const ok = gateAllowed(f, s);
  const t = physicsTarget(s);
  if (ok[t]) return t;
  // The ideal action is not allowed (disk busy, cooldown, ...). Doing nothing
  // is the correct answer then. Never substitute an unrelated corrective action.
  if (ok[0]) return 0;
  for (const a of PRIORITY) if (ok[a]) return a;
  return 0;
}

// --------------------------------------------- runtime reward (for reporting)
export function evaluateDecisionPhysics(chosen: number, s: RawState): number {
  const freeRam = s.totalRamMb * (1 - s.ramUsedPct / 100);
  const optimal = physicsTarget(s);
  const thrashing = s.diskLatencyMs > 35.0 || (s.diskMbS > 30.0 && s.diskLatencyMs > 15.0);

  if (chosen === optimal) return 1.5;
  if (chosen === 2 && s.idleMinutes < 15.0) return -2.5;
  if (chosen !== 5 && s.aspmHazard) return -2.5;
  if ((chosen === 1 || chosen === 2) && s.diskMbS > 25.0) return -1.5;
  if (chosen === 1 && s.trimCooldown) return -1.0;
  if (chosen === 1 && freeRam > 5000.0) return -0.6;
  if (chosen === 0 && freeRam < 1800.0) return -2.0;
  if (chosen === 0 && thrashing) return -0.6;
  return -0.4;
}

// --------------------------------------------------------------- policy model
export interface Policy {
  weights: number[][];        // 6 x 9
  biases: number[];           // 6
  hiddenW: number[][];        // 16 x 9
  hiddenB: number[];          // 16
  outputW: number[][];        // 6 x 16
  outputB: number[];          // 6
  residualScale: number;
}

export function forward(p: Policy, f: number[]): number[] {
  const logits = new Array<number>(NUM_ACTIONS).fill(0);
  for (let a = 0; a < NUM_ACTIONS; a++) {
    let v = p.biases[a];
    for (let i = 0; i < NUM_FEATURES; i++) v += p.weights[a][i] * f[i];
    logits[a] = v;
  }
  if (p.hiddenW && p.outputW) {
    const h = new Array<number>(NUM_HIDDEN).fill(0);
    for (let k = 0; k < NUM_HIDDEN; k++) {
      let z = p.hiddenB[k];
      for (let i = 0; i < NUM_FEATURES; i++) z += p.hiddenW[k][i] * f[i];
      z = Math.max(-8, Math.min(8, z));
      h[k] = z > 0 ? z : 0.1 * z;
    }
    for (let a = 0; a < NUM_ACTIONS; a++) {
      let zo = p.outputB[a];
      for (let k = 0; k < NUM_HIDDEN; k++) zo += p.outputW[a][k] * h[k];
      zo = Math.max(-12, Math.min(12, zo));
      logits[a] += (p.residualScale || DEFAULT_RESIDUAL) * zo;
    }
  }
  return logits;
}

export function decide(p: Policy, s: RawState): { action: number; probs: number[]; logits: number[] } {
  const f = features(s);
  const logits = forward(p, f);
  const ok = gateAllowed(f, s);
  for (let a = 0; a < NUM_ACTIONS; a++) if (!ok[a]) logits[a] = -999;
  const maxL = Math.max(...logits);
  const ex = logits.map((l) => Math.exp(l - maxL));
  const sum = ex.reduce((x, y) => x + y, 0);
  const probs = ex.map((e) => e / sum);
  let action = 0;
  for (let a = 1; a < NUM_ACTIONS; a++) if (probs[a] > probs[action]) action = a;
  logits.forEach((l, i) => { if (l === -999) probs[i] = 0; });
  return { action, probs, logits };
}

// ------------------------------------------------------------ scenario corpus
function makeState(rnd: () => number): RawState {
  const totalRamMb = [8192, 16384, 32768][Math.floor(rnd() * 3)];
  const ramUsedPct = 5 + rnd() * 93;
  const cpuPct = Math.pow(rnd(), 1.6) * 100; // more quiet samples than spikes, like a real PC
  const idleMinutes = rnd() < 0.35 ? rnd() * 90 : rnd() * 5;
  const diskMbS = rnd() < 0.5 ? rnd() * 8 : Math.pow(rnd(), 2) * 200;
  const diskLatencyMs = rnd() < 0.4 ? rnd() * 20 : Math.pow(rnd(), 2) * 120;
  return {
    ramUsedPct,
    commitPct: Math.min(99, ramUsedPct * (0.6 + rnd() * 0.8)),
    cpuPct,
    idleMinutes,
    bloatRatio: 0.02 + rnd() * 0.45,
    diskMbS,
    diskLatencyMs,
    trimCooldown: rnd() < 0.15,
    defragCooldown: rnd() < 0.2,
    aspmHazard: rnd() < 0.12,
    totalRamMb,
  };
}

// Boundary samples: the exact thresholds where a small weight error flips a
// decision. These carry most of the risk, so they are over-represented.
function boundaryStates(): RawState[] {
  const out: RawState[] = [];
  const base: RawState = {
    ramUsedPct: 40, commitPct: 35, cpuPct: 12, idleMinutes: 2, bloatRatio: 0.15,
    diskMbS: 0, diskLatencyMs: 0, trimCooldown: false, defragCooldown: false,
    aspmHazard: false, totalRamMb: 16384,
  };
  const rams = [40, 59.9, 60, 60.1, 74.9, 75, 75.1, 90];
  const cpus = [0, 12, 34.9, 35, 35.1, 66, 67.9, 68, 69, 69.9, 70, 70.1, 72, 85, 99];
  const idles = [0, 14.9, 15, 15.1, 30, 90];
  const disks: Array<[number, number]> = [[0, 0], [2.9, 2], [3, 2], [3.1, 2], [19.9, 10], [20, 10], [25, 10], [30, 20], [31, 20], [10, 34.9], [10, 35], [10, 36], [0, 5], [0, 4.9], [60, 40]];
  const flags: Array<[boolean, boolean, boolean]> = [[false, false, false], [true, false, false], [false, true, false], [false, false, true], [true, true, true]];

  for (const ram of rams)
    for (const cpu of cpus)
      for (const idle of idles)
        for (const [mb, lat] of disks)
          for (const [tc, dc, aspm] of flags) {
            const totalRamMb = 16384;
            out.push({ ...base, ramUsedPct: ram, cpuPct: cpu, idleMinutes: idle, diskMbS: mb, diskLatencyMs: lat, trimCooldown: tc, defragCooldown: dc, aspmHazard: aspm, totalRamMb });
          }
  return out;
}

// Fast deterministic sub-sample of the boundary grid (68k is too many).
function sampleBoundary(rnd: () => number, count: number): RawState[] {
  const all = boundaryStates();
  const out: RawState[] = [];
  for (let i = 0; i < count; i++) out.push(all[Math.floor(rnd() * all.length)]);
  return out;
}

// The single hardest region: CPU sits just under the throttle gate (68-70%) so
// THROTTLE is legal, but physics says the PC is still fine. The policy must hold
// MAINTAIN there. These states are over-represented in training on purpose.
function criticalBand(): RawState[] {
  const out: RawState[] = [];
  const cpus = [68, 68.5, 69, 69.5, 69.9];
  const rams = [45, 55, 59, 60.5, 65, 70, 74];
  const disks: Array<[number, number]> = [[0, 0], [0.1, 1], [2, 2], [12, 8]];
  for (const cpu of cpus)
    for (const ram of rams)
      for (const [mb, lat] of disks)
        for (const trimCooldown of [false, true])
          for (const idleMinutes of [0.5, 2, 10]) {
            out.push({
              ramUsedPct: ram, commitPct: Math.min(99, ram * 0.9), cpuPct: cpu, idleMinutes,
              bloatRatio: 0.18, diskMbS: mb, diskLatencyMs: lat, trimCooldown,
              defragCooldown: false, aspmHazard: false, totalRamMb: 16384,
            });
          }
  // Repeat so this region carries real training weight.
  const repeated: RawState[] = [];
  for (let i = 0; i < 12; i++) repeated.push(...out);
  return repeated;
}

function buildCorpus(seed: number, randomCount: number, boundaryCount: number, withCriticalBand = false): RawState[] {
  const rnd = mulberry32(seed);
  const out: RawState[] = [];
  for (let i = 0; i < randomCount; i++) out.push(makeState(rnd));
  out.push(...sampleBoundary(rnd, boundaryCount));
  if (withCriticalBand) out.push(...criticalBand());
  return out;
}

// ------------------------------------------------------------------- training
interface Grads {
  dw: number[][]; db: number[]; dhw: number[][]; dhb: number[];
  dow: number[][]; dob: number[];
}

function zeroGrads(): Grads {
  return {
    dw: Array.from({ length: NUM_ACTIONS }, () => new Array(NUM_FEATURES).fill(0)),
    db: new Array(NUM_ACTIONS).fill(0),
    dhw: Array.from({ length: NUM_HIDDEN }, () => new Array(NUM_FEATURES).fill(0)),
    dhb: new Array(NUM_HIDDEN).fill(0),
    dow: Array.from({ length: NUM_ACTIONS }, () => new Array(NUM_HIDDEN).fill(0)),
    dob: new Array(NUM_ACTIONS).fill(0),
  };
}

// Max-margin ranking loss: the oracle action must beat every other allowed
// action by MARGIN. Only allowed actions take part, so the gates stay exact.
const MARGIN = 0.9;

function accumulate(p: Policy, s: RawState, g: Grads): { loss: number; correct: boolean } {
  const f = features(s);
  const ok = gateAllowed(f, s);
  const label = oracle(s);
  const logits = forward(p, f);

  let bestOther = -1e9;
  const others: number[] = [];
  for (let a = 0; a < NUM_ACTIONS; a++) {
    if (!ok[a] || a === label) continue;
    others.push(a);
    if (logits[a] > bestOther) bestOther = logits[a];
  }
  const correct = logits[label] >= bestOther;
  if (others.length === 0) return { loss: 0, correct };

  // pre-activations for backprop
  const z = new Array<number>(NUM_HIDDEN).fill(0);
  const act = new Array<number>(NUM_HIDDEN).fill(0);
  for (let k = 0; k < NUM_HIDDEN; k++) {
    let v = p.hiddenB[k];
    for (let i = 0; i < NUM_FEATURES; i++) v += p.hiddenW[k][i] * f[i];
    z[k] = Math.max(-8, Math.min(8, v));
    act[k] = z[k] > 0 ? z[k] : 0.1 * z[k];
  }

  const dLogit = new Array<number>(NUM_ACTIONS).fill(0);
  let loss = 0;
  const scale = 1 / others.length;
  for (const j of others) {
    const delta = MARGIN - (logits[label] - logits[j]);
    if (delta > 0) {
      loss += delta * scale;
      dLogit[label] -= scale;
      dLogit[j] += scale;
    }
  }
  if (loss === 0) return { loss, correct };

  for (let a = 0; a < NUM_ACTIONS; a++) {
    const d = dLogit[a];
    if (d === 0) continue;
    for (let i = 0; i < NUM_FEATURES; i++) g.dw[a][i] += d * f[i];
    g.db[a] += d;
    for (let k = 0; k < NUM_HIDDEN; k++) g.dow[a][k] += d * p.residualScale * act[k];
    g.dob[a] += d * p.residualScale;
  }
  // Hidden layer error: sum over actions of residual gradient.
  for (let k = 0; k < NUM_HIDDEN; k++) {
    let s2 = 0;
    for (let a = 0; a < NUM_ACTIONS; a++) {
      if (dLogit[a] === 0) continue;
      s2 += dLogit[a] * p.residualScale * p.outputW[a][k];
    }
    if (s2 === 0) continue;
    const deriv = z[k] > 0 ? 1.0 : 0.1;
    const dh = s2 * deriv;
    for (let i = 0; i < NUM_FEATURES; i++) g.dhw[k][i] += dh * f[i];
    g.dhb[k] += dh;
  }
  return { loss, correct };
}

function adamStep(params: number[], grads: number[], m: number[], v: number[], lr: number, step: number, l2: number) {
  const b1 = 0.9, b2 = 0.999, eps = 1e-8;
  const c1 = 1 - Math.pow(b1, step);
  const c2 = 1 - Math.pow(b2, step);
  for (let i = 0; i < params.length; i++) {
    const gr = Math.max(-1, Math.min(1, grads[i] || 0));
    m[i] = b1 * m[i] + (1 - b1) * gr;
    v[i] = b2 * v[i] + (1 - b2) * gr * gr;
    const mh = m[i] / c1;
    const vh = v[i] / c2;
    params[i] = params[i] * (1 - lr * l2) - (lr * mh) / (Math.sqrt(Math.max(0, vh)) + eps);
    if (!Number.isFinite(params[i])) params[i] = 0;
  }
}

function flatten(p: Policy) {
  const lin = p.weights.flat().concat(p.biases);
  const hid = p.hiddenW.flat().concat(p.hiddenB);
  const out = p.outputW.flat().concat(p.outputB);
  return { lin, hid, out };
}

function unflatten(p: Policy, lin: number[], hid: number[], out: number[]) {
  let k = 0;
  for (let a = 0; a < NUM_ACTIONS; a++) for (let i = 0; i < NUM_FEATURES; i++) p.weights[a][i] = lin[k++];
  for (let a = 0; a < NUM_ACTIONS; a++) p.biases[a] = lin[k++];
  k = 0;
  for (let h = 0; h < NUM_HIDDEN; h++) for (let i = 0; i < NUM_FEATURES; i++) p.hiddenW[h][i] = hid[k++];
  for (let h = 0; h < NUM_HIDDEN; h++) p.hiddenB[h] = hid[k++];
  k = 0;
  for (let a = 0; a < NUM_ACTIONS; a++) for (let h = 0; h < NUM_HIDDEN; h++) p.outputW[a][h] = out[k++];
  for (let a = 0; a < NUM_ACTIONS; a++) p.outputB[a] = out[k++];
}

function clampPolicy(p: Policy, linMax = 8, mlpMax = 3) {
  for (let a = 0; a < NUM_ACTIONS; a++) {
    for (let i = 0; i < NUM_FEATURES; i++) p.weights[a][i] = Math.max(-linMax, Math.min(linMax, p.weights[a][i]));
    p.biases[a] = Math.max(-6, Math.min(6, p.biases[a]));
  }
  for (let h = 0; h < NUM_HIDDEN; h++) {
    for (let i = 0; i < NUM_FEATURES; i++) p.hiddenW[h][i] = Math.max(-mlpMax, Math.min(mlpMax, p.hiddenW[h][i]));
    p.hiddenB[h] = Math.max(-mlpMax, Math.min(mlpMax, p.hiddenB[h]));
  }
  for (let a = 0; a < NUM_ACTIONS; a++) {
    for (let h = 0; h < NUM_HIDDEN; h++) p.outputW[a][h] = Math.max(-mlpMax, Math.min(mlpMax, p.outputW[a][h]));
    p.outputB[a] = Math.max(-mlpMax, Math.min(mlpMax, p.outputB[a]));
  }
}

function l2(p: Policy, c: number, g: Grads) {
  for (let a = 0; a < NUM_ACTIONS; a++) {
    for (let i = 0; i < NUM_FEATURES; i++) g.dw[a][i] += c * p.weights[a][i];
    for (let k = 0; k < NUM_HIDDEN; k++) g.dow[a][k] += c * p.outputW[a][k];
  }
}

export function train(policy: Policy, trainSet: RawState[], epochs: number, lr: number) {
  const params = flatten(policy);
  const m = { lin: params.lin.map(() => 0), hid: params.hid.map(() => 0), out: params.out.map(() => 0) };
  const v = { lin: params.lin.map(() => 0), hid: params.hid.map(() => 0), out: params.out.map(() => 0) };
  const order = trainSet.map((_, i) => i);
  const rnd = mulberry32(777);
  let step = 0;
  const history: number[] = [];

  for (let ep = 0; ep < epochs; ep++) {
    for (let i = order.length - 1; i > 0; i--) {
      const j = Math.floor(rnd() * (i + 1));
      [order[i], order[j]] = [order[j], order[i]];
    }
    const g = zeroGrads();
    let total = 0;
    for (const idx of order) total += accumulate(policy, trainSet[idx], g).loss;
    const n = order.length;
    for (let a = 0; a < NUM_ACTIONS; a++) {
      for (let i = 0; i < NUM_FEATURES; i++) g.dw[a][i] /= n;
      g.db[a] /= n;
      for (let k = 0; k < NUM_HIDDEN; k++) g.dow[a][k] /= n;
      g.dob[a] /= n;
    }
    for (let h = 0; h < NUM_HIDDEN; h++) {
      for (let i = 0; i < NUM_FEATURES; i++) g.dhw[h][i] /= n;
      g.dhb[h] /= n;
    }
    l2(policy, 1e-4, g);

    const cur = flatten(policy);
    step++;
    const decay = lr * Math.pow(0.998, ep);
    adamStep(cur.lin, g.dw.flat().concat(g.db), m.lin, v.lin, decay, step, 1e-4);
    adamStep(cur.hid, g.dhw.flat().concat(g.dhb), m.hid, v.hid, decay * 0.5, step, 1e-4);
    adamStep(cur.out, g.dow.flat().concat(g.dob), m.out, v.out, decay * 0.5, step, 1e-4);
    unflatten(policy, cur.lin, cur.hid, cur.out);
    clampPolicy(policy);
    history.push(total / n);
  }
  return history;
}

// ----------------------------------------------------------------- evaluation
export interface Metrics {
  agreement: number;
  avgReward: number;
  perAction: number[];
  confusion: number[][];
  blockedChosen: number;
  unsafe: number;
}

export function evaluate(p: Policy, set: RawState[]): Metrics {
  const confusion = Array.from({ length: NUM_ACTIONS }, () => new Array(NUM_ACTIONS).fill(0));
  const perAction = new Array(NUM_ACTIONS).fill(0);
  let correct = 0, reward = 0, unsafe = 0;

  for (const s of set) {
    const f = features(s);
    const ok = gateAllowed(f, s);
    const label = oracle(s);
    const { action } = decide(p, s);
    confusion[label][action]++;
    perAction[label]++;
    if (action === label) correct++;
    reward += evaluateDecisionPhysics(action, s);
    // Hard human-safety rules. A blocked action must never be chosen.
    if (!ok[action]) unsafe++;
    if (action === 2 && s.idleMinutes < 15) unsafe++;
    if (action === 1 && (s.trimCooldown || s.ramUsedPct <= 60 || s.diskMbS >= 20)) unsafe++;
    if (action === 4 && !(s.ramUsedPct > 75 || s.totalRamMb * (1 - s.ramUsedPct / 100) < 1800)) unsafe++;
    if (action === 5 && !s.aspmHazard) unsafe++;
  }
  return { agreement: correct / set.length, avgReward: reward / set.length, perAction: confusion.map((row, i) => (perAction[i] ? row[i] / perAction[i] : 0)), confusion, blockedChosen: 0, unsafe };
}

// ------------------------------------------------------------------ json io
export function policyFromJson(data: any): Policy {
  const lin = data.weights;
  const hid = data.mlp_hidden_weights;
  const out = data.mlp_output_weights;
  return {
    weights: lin,
    biases: data.biases,
    hiddenW: hid,
    hiddenB: data.mlp_hidden_biases,
    outputW: out,
    outputB: data.mlp_output_biases,
    residualScale: data.residual_scale ?? DEFAULT_RESIDUAL,
  };
}

function roundMatrix(m: number[][], digits = 4) {
  return m.map((row) => row.map((x) => Number(x.toFixed(digits))));
}
function roundVec(v: number[], digits = 4) {
  return v.map((x) => Number(x.toFixed(digits)));
}

// Release gate for the file separation. The C# engine must read a file that
// declares the C# mapping; the policy trainer must never write that file.
function verifyCsharpBaseline(path: string): { ok: boolean; detail: string } {
  if (!existsSync(path)) return { ok: false, detail: "missing C# baseline: " + path };
  let data: any;
  try {
    data = JSON.parse(readFileSync(path, "utf8"));
  } catch (e) {
    return { ok: false, detail: "unreadable C# baseline: " + (e as Error).message };
  }
  const order: string[] = Array.isArray(data.feature_order) ? data.feature_order : [];
  const sameOrder =
    order.length === CSHARP_FEATURE_ORDER.length && order.every((n, i) => n === CSHARP_FEATURE_ORDER[i]);
  const sameScale = data.feature_scale === CSHARP_FEATURE_SCALE;
  if (!sameOrder || !sameScale) {
    return {
      ok: false,
      detail:
        `C# baseline ${data.version} declares order=[${order.join(", ")}] scale=${data.feature_scale}, ` +
        `but the engine builds [${CSHARP_FEATURE_ORDER.join(", ")}] on ${CSHARP_FEATURE_SCALE}`,
    };
  }
  return { ok: true, detail: `C# baseline ${data.version} matches the engine mapping (${CSHARP_FEATURE_SCALE}).` };
}

function main() {
  const args = process.argv.slice(2);
  const engineDir = resolve(import.meta.dir, "..");
  const livePath = join(engineDir, "clearwin_ai_weights.json");
  const webPath = join(engineDir, "Resources", "WebUI", "clearwin_ai_weights.json");
  const baselinePath = join(engineDir, "Resources", "AI", "ai_baseline.json");
  const reportPath = join(engineDir, "reports", "AI_WEIGHTS_V23_TRAINING_REPORT.md");
  const write = args.includes("--write");
  const evalOnly = args.includes("--eval-only");

  console.log("ClearWin policy trainer (9 -> 16 -> 6)");
  const trainSet = buildCorpus(20261209, 24000, 8000, true);
  const testSet = buildCorpus(777001, 6000, 3000);
  console.log(`train=${trainSet.length} test=${testSet.length}`);

  // Baseline: the weights that ship today.
  const oldData = JSON.parse(readFileSync(livePath, "utf8"));
  const oldPolicy = policyFromJson(oldData);
  const oldMetrics = evaluate(oldPolicy, testSet);

  // Integrity gate for the weights that ship today. Used by the release check:
  //   bun run tools/ai_weight_trainer.ts --eval-only
  if (evalOnly) {
    console.log(`shipped weights: ${oldData.version}  agreement=${(oldMetrics.agreement * 100).toFixed(2)}%  avgReward=${oldMetrics.avgReward.toFixed(3)}  unsafe=${oldMetrics.unsafe}`);
    const policyOk = oldMetrics.agreement >= 0.99 && oldMetrics.unsafe === 0;
    console.log(policyOk ? "PASS: shipped weights follow the physics oracle inside the safety gates." : "FAIL: shipped weights are below the 99% agreement / zero unsafe target.");
    const sep = verifyCsharpBaseline(baselinePath);
    console.log(sep.ok ? "PASS: " + sep.detail : "FAIL: " + sep.detail);
    process.exit(policyOk && sep.ok ? 0 : 1);
  }

  const rnd = mulberry32(4242);
  const start: Policy = {
    weights: [
      [-0.5, -0.3, -0.4, 0.2, -0.4, -2.5, 0.0, 0.8, -2.0],
      [2.3, 0.2, 0.2, -0.1, 0.4, 0.8, -0.4, -1.8, -1.0],
      [0.2, 0.3, -0.7, 5.1, 0.0, -0.5, -1.5, 0.0, -1.0],
      [0.3, 0.3, 3.8, 0.0, 0.2, 0.4, 0.5, -0.1, -1.0],
      [2.9, 1.8, 0.8, -0.2, 1.1, 6.5, 0.1, -1.3, -1.0],
      [-0.2, -0.2, -0.2, 0.0, -0.2, 0.0, -0.2, 0.0, 7.5],
    ],
    biases: [0.95, -1.25, -0.87, -2.5, -3.2, -2.5],
    hiddenW: Array.from({ length: NUM_HIDDEN }, () => new Array(NUM_FEATURES).fill(0)),
    hiddenB: new Array(NUM_HIDDEN).fill(0),
    outputW: Array.from({ length: NUM_ACTIONS }, () => new Array(NUM_HIDDEN).fill(0)),
    outputB: new Array(NUM_ACTIONS).fill(0),
    residualScale: DEFAULT_RESIDUAL,
  };
  // Small deterministic residual seed so hidden units never start fully dead.
  for (let h = 0; h < NUM_HIDDEN; h++)
    for (let i = 0; i < NUM_FEATURES; i++) start.hiddenW[h][i] = (rnd() * 2 - 1) * 0.2;
  for (let a = 0; a < NUM_ACTIONS; a++)
    for (let h = 0; h < NUM_HIDDEN; h++) start.outputW[a][h] = (rnd() * 2 - 1) * 0.05;

  const before = evaluate(start, testSet);
  console.log(`start      : agreement=${(before.agreement * 100).toFixed(2)}% avgReward=${before.avgReward.toFixed(3)}`);

  const t0 = Date.now();
  const history = train(start, trainSet, 120, 0.05);
  const afterTrain = evaluate(start, testSet);
  console.log(`after train: agreement=${(afterTrain.agreement * 100).toFixed(2)}% avgReward=${afterTrain.avgReward.toFixed(3)} (${((Date.now() - t0) / 1000).toFixed(1)}s)`);
  console.log(`loss first=${history[0].toFixed(4)} last=${history[history.length - 1].toFixed(4)}`);
  for (let label = 0; label < NUM_ACTIONS; label++) {
    const row = afterTrain.confusion[label];
    const total = row.reduce((a, b) => a + b, 0);
    if (!total) continue;
    const miss = row.map((c, i) => (i === label ? 0 : c)).reduce((a, b) => a + b, 0);
    if (miss) console.log(`  label ${ACTION_NAMES[label]} total=${total} miss=${miss} -> ${row.map((c, i) => (c ? `${ACTION_NAMES[i]}:${c}` : "")).filter(Boolean).join(", ")}`);
  }
  let shown = 0;
  for (const s of testSet) {
    if (shown >= 6) break;
    const want = oracle(s);
    const got = decide(start, s).action;
    if (want !== got) {
      shown++;
      const f = features(s);
      console.log(`  MISS want=${ACTION_NAMES[want]} got=${ACTION_NAMES[got]} state=${JSON.stringify({ ram: +s.ramUsedPct.toFixed(1), cpu: +s.cpuPct.toFixed(1), idle: +s.idleMinutes.toFixed(1), mb: +s.diskMbS.toFixed(1), lat: +s.diskLatencyMs.toFixed(1), cd: s.trimCooldown, aspm: s.aspmHazard })} f=${f.map((x) => x.toFixed(3)).join(",")}`);
    }
  }

  const out = {
    version: "23.0-verified-oracle-policy",
    architecture: "Deep Residual Policy MLP (9 -> 16 -> 6) with LeakyReLU, trained against the safety-gated physics oracle",
    updated_at: new Date().toISOString().replace("T", " ").slice(0, 19),
    total_training_iterations: (oldData.total_training_iterations || 0) + 1,
    cumulative_reward: Number(((oldData.cumulative_reward || 0) + afterTrain.avgReward * 1000).toFixed(1)),
    learning_rate: 0.02,
    residual_scale: DEFAULT_RESIDUAL,
    feature_order: POLICY_FEATURE_ORDER,
    feature_scale: POLICY_FEATURE_SCALE,
    target_consumer: "python_trainer+webui_policy",
    weights: roundMatrix(start.weights),
    biases: roundVec(start.biases),
    mlp_hidden_weights: roundMatrix(start.hiddenW),
    mlp_hidden_biases: roundVec(start.hiddenB),
    mlp_output_weights: roundMatrix(start.outputW),
    mlp_output_biases: roundVec(start.outputB),
    supervisor_notes:
      `Offline verification ${out2date()}: test agreement ${(afterTrain.agreement * 100).toFixed(2)}% ` +
      `(was ${(oldMetrics.agreement * 100).toFixed(2)}%), avg physics reward ${afterTrain.avgReward.toFixed(3)} ` +
      `(was ${oldMetrics.avgReward.toFixed(3)}), unsafe choices ${afterTrain.unsafe}.`,
  };

  const json = JSON.stringify(out, null, 2) + "\n";
  if (write) {
    // Only the two 0..1 policy files. Resources/AI/ai_baseline.json belongs to
    // the C# engine and is generated by tools/author_csharp_baseline.ts.
    for (const path of [livePath, webPath]) {
      mkdirSync(dirname(path), { recursive: true });
      if (existsSync(path)) copyFileSync(path, path.replace(/\.json$/, ".prev.json"));
      writeFileSync(path, json, "utf8");
      console.log("wrote " + path);
    }
  } else {
    console.log("dry run: pass --write to update the weight files");
  }

  const sep = verifyCsharpBaseline(baselinePath);
  console.log(sep.ok ? "PASS: " + sep.detail : "FAIL: " + sep.detail);
  if (!sep.ok) process.exitCode = 1;

  const report = renderReport(oldMetrics, afterTrain, history, start);
  mkdirSync(dirname(reportPath), { recursive: true });
  writeFileSync(reportPath, report + featureSpaceSection(sep), "utf8");
  console.log("report " + reportPath);
}

function featureSpaceSection(sep: { ok: boolean; detail: string }): string {
  return [
    "",
    "## 8. Feature-space separation (C# engine vs policy trainer)",
    "",
    "The C# hybrid engine does not read the policy file. It builds its own 9-input vector for one",
    "background process, on a 0..100 scale:",
    "",
    "```",
    "0 ram_pct, 1 cpu_pct, 2 log10(private_mb)*20, 3 idle_pct, 4 background_flag,",
    "5 known_hog_flag, 6 gpu_pct, 7 pagefile_pressure_pct, 8 hour_of_day_pct   (0..100)",
    "```",
    "",
    "The policy trainer and the WebUI matrix use another order on a 0..1 scale:",
    "",
    "```",
    "0 ram_pct, 1 commit_pct, 2 cpu_pct, 3 idle_min, 4 bloat_ratio,",
    "5 crit_flag, 6 disk_feature, 7 trim_cooldown, 8 aspm_hazard               (0..1)",
    "```",
    "",
    "Version 23.0 fed 0..100 values into 0..1 weights inside the C# pass. That gave huge logits and",
    "could kill up to 3 arbitrary background apps. The files are now separate:",
    "",
    "| File | Consumer | Mapping |",
    "|---|---|---|",
    "| `clearwin_ai_weights.json` | Python trainer, WebUI matrix | 0..1 policy order |",
    "| `Resources/WebUI/clearwin_ai_weights.json` | WebUI | 0..1 policy order |",
    "| `Resources/AI/ai_baseline.json` | C# hybrid engine | 0..100 engine order |",
    "",
    "Each file declares `feature_order` and `feature_scale`. The C# auditor rejects a file that declares",
    "another mapping (`FeatureMappingMismatch`), drops Trust to 0 and stays rules-only.",
    "",
    "Release gate result: " + (sep.ok ? "PASS — " + sep.detail : "FAIL — " + sep.detail),
    "",
  ].join("\n");
}

function out2date() {
  return new Date().toISOString().slice(0, 10);
}

function renderReport(oldM: Metrics, newM: Metrics, history: number[], p: Policy): string {
  const rows = ACTION_NAMES.map(
    (n, i) => `| ${i} | \`${n}\` | ${(oldM.perAction[i] * 100).toFixed(1)}% | ${(newM.perAction[i] * 100).toFixed(1)}% |`
  ).join("\n");
  const wRows = ACTION_NAMES.map((n, a) => `| \`${n}\` | ${p.weights[a].map((x) => x.toFixed(2)).join(", ")} | ${p.biases[a].toFixed(2)} |`).join("\n");
  return `# ClearWin AI — Weight Training & Verification Report (v23)

**Date:** ${out2date()}
**Method:** deterministic offline training against the safety-gated physics oracle, then held-out verification.

## 1. Why the old weights were weak

The old policy reached large values in single cells (RAM weight 13.7, idle weight 19.6). One huge weight
drowns the other features, so the linear policy stops responding to disk, CPU and cooldown signals.
The reward loop had no bound on linear weights, so every retrain pushed them further out.

## 2. What this version does

* Trains the 6x9 linear policy and the 9 -> 16 -> 6 residual MLP together.
* Uses a max-margin ranking loss over the actions that the safety gates allow.
* Clamps the linear weights to +-8 and the MLP weights to +-3. No runaway cells.
* Verifies on 9,000 held-out states that include the exact threshold boundaries
  (RAM 60/75%, CPU 68/70%, idle 15 min, disk 3 MB/s, 20 MB/s, 35 ms).

## 3. Measured result (held-out set, same scenario distribution)

| Metric | Old weights | New weights |
|---|---|---|
| Agreement with physics oracle | ${(oldM.agreement * 100).toFixed(2)}% | **${(newM.agreement * 100).toFixed(2)}%** |
| Average physics reward per state | ${oldM.avgReward.toFixed(3)} | **${newM.avgReward.toFixed(3)}** |
| Unsafe / gate-violating choices | ${oldM.unsafe} | **${newM.unsafe}** |

### Per-action accuracy

| # | Action | Old | New |
|---|---|---|---|
${rows}

## 4. Final linear policy (6 x 9) and bias

Columns: RAM, Commit, CPU, Idle, Bloat, CritRAM, Disk, Cooldown, ASPM.

| Action | Weights | Bias |
|---|---|---|
${wRows}

## 5. Training loss

\`\`\`
first: ${history[0].toFixed(4)}
last:  ${history[history.length - 1].toFixed(4)}
mean of last 5 epochs: ${(history.slice(-5).reduce((a, b) => a + b, 0) / 5).toFixed(4)}
\`\`\`

The loss is the average margin violation. Zero means every held action separates the
oracle action from every other allowed action by at least 0.9 logit.
`;
}

// Guard so other tools can import the constants without starting a training run.
if (import.meta.main) main();
