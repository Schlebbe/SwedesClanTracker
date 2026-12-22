import { lstat, readdir, readFile } from "node:fs/promises";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

// Inspect only the artifact. Never load a developer's proxy configuration or
// print matching content. These are regression canaries, not a secrets audit.
const markers = [
  "operator-console-gate3-fixture",
  "VITE_API_PROXY_TARGET",
  "sct-dev-proxy.invalid",
  "127.0.0.1:5166",
  "localhost:5166",
];
const root = resolve(process.argv[2] ?? fileURLToPath(new URL("../dist/", import.meta.url)));
let hasEntry = false;
let hasScript = false;
class BundleError extends Error {}

async function inspect(dir, prefix = "") {
  for (const entry of await readdir(dir, { withFileTypes: true })) {
    const path = join(dir, entry.name);
    const relative = prefix + entry.name;
    if (/^\.env(?:\.|$)/i.test(entry.name) || markers.some((marker) => entry.name.includes(marker))) {
      throw new BundleError("development-only file or directory found");
    }
    if (entry.isDirectory()) {
      await inspect(path, relative + "/");
      continue;
    }
    if (!entry.isFile()) throw new BundleError("links and special files are not allowed");

    const bytes = await readFile(path);
    if (markers.some((marker) => bytes.includes(marker))) {
      throw new BundleError("development fixture or proxy marker found");
    }
    if (bytes.length > 0) {
      if (relative === "index.html") hasEntry = true;
      if (relative.startsWith("assets/") && relative.endsWith(".js")) hasScript = true;
    }
  }
}

try {
  if (!(await lstat(root)).isDirectory()) throw new BundleError("expected an artifact directory");
  await inspect(root);
  if (!hasEntry || !hasScript) throw new BundleError("expected index.html and a JavaScript asset");
  console.log("Production bundle passed the development marker check.");
} catch (error) {
  const reason = error instanceof BundleError ? error.message : "unable to read the complete artifact";
  console.error(`Production bundle check failed: ${reason}.`);
  process.exitCode = 1;
}
