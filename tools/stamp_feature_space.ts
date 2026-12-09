// Stamp the 0..1 policy mapping onto the two policy files.
// Numbers are preserved as-is (JSON round-trip); only the mapping fields are added.
//
//   bun run tools/stamp_feature_space.ts

import { readFileSync, writeFileSync, copyFileSync, existsSync } from "node:fs";
import { join, resolve } from "node:path";
import { POLICY_FEATURE_ORDER, POLICY_FEATURE_SCALE } from "./ai_weight_trainer";

const engineDir = resolve(import.meta.dir, "..");
const files = [join(engineDir, "clearwin_ai_weights.json"), join(engineDir, "Resources", "WebUI", "clearwin_ai_weights.json")];

for (const path of files) {
  if (!existsSync(path)) {
    console.log("missing " + path);
    process.exitCode = 1;
    continue;
  }
  const data = JSON.parse(readFileSync(path, "utf8"));
  const stamped = {
    ...data,
    feature_order: POLICY_FEATURE_ORDER,
    feature_scale: POLICY_FEATURE_SCALE,
    target_consumer: "python_trainer+webui_policy",
  };
  copyFileSync(path, path.replace(/\.json$/, ".before_stamp.json"));
  writeFileSync(path, JSON.stringify(stamped, null, 2) + "\n", "utf8");
  console.log(`stamped ${data.version} -> ${path}`);
}
