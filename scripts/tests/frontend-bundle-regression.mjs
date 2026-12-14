// Run from the repository root with: node --test scripts/tests/frontend-bundle-regression.mjs
// Install the locked frontend dependencies first. All output lives in a fresh fixture.
import { strict as assert } from "node:assert";
import { spawnSync } from "node:child_process";
import { copyFileSync, mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { basename, dirname, join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const frontend = fileURLToPath(new URL("../../swedesclantracker-frontend/", import.meta.url));
const synthetic = "https://sct-dev-proxy.invalid:5166";
const script = "assert-production-bundle.mjs";

function fixture(t) {
  const root = mkdtempSync(join(tmpdir(), "sct-bundle-"));
  t.after(() => {
    const dir = realpathSync(root);
    assert.equal(dirname(dir), realpathSync(tmpdir()));
    assert.ok(basename(dir).startsWith("sct-bundle-"));
    rmSync(dir, { force: true, recursive: true });
  });
  const checker = join(root, "scripts", script);
  mkdirSync(join(root, "scripts"));
  copyFileSync(join(frontend, "scripts", script), checker);
  const dist = join(root, "dist");
  function check(expected, ...args) {
    const result = spawnSync(process.execPath, [checker, ...args], { encoding: "utf8" });
    assert.equal(result.status, expected, `Unexpected verifier exit: ${result.stderr}`);
    if (expected !== 0) {
      assert.match(result.stderr, /production bundle/i);
      assert.ok(!result.stderr.includes(synthetic), "A target was printed in diagnostics.");
    }
  }
  return { dist, check };
}

test("Vite keeps the synthetic dev proxy out of production", (t) => {
  const { dist, check } = fixture(t);
  const build = spawnSync(process.execPath, ["node_modules/vite/bin/vite.js", "build", "--outDir", dist], {
    cwd: frontend, env: { ...process.env, VITE_API_PROXY_TARGET: synthetic }, encoding: "utf8",
  });
  assert.equal(build.status, 0, build.stderr);
  check(0);
});

test("reject missing or partial builds, but accept clean nested assets", (t) => {
  const { dist, check } = fixture(t);
  check(1);
  mkdirSync(join(dist, "assets", "chunks"), { recursive: true });
  writeFileSync(join(dist, "index.html"), "<main></main>");
  check(1);
  writeFileSync(join(dist, "assets", "chunks", "main-AbCd1234.js"), 'fetch("/api/status")');
  check(0);
});

for (const [file, value] of [
  ["index.html", "operator-console-gate3-fixture"],
  ["index.html", synthetic],
  ["assets/main-AbCd1234.js", synthetic],
  ["assets/chunks/page-9876aBcD.js", "operator-console-gate3-fixture"],
  ["assets/chunks/page-9876aBcD.js", synthetic],
  ["static/other.html", "VITE_API_PROXY_TARGET"],
  ["assets/main-AbCd1234.js.map", "http://127.0.0.1:5166"],
]) {
  test(`reject ${file} with ${value === synthetic ? "substituted proxy" : "development marker"}`, (t) => {
    const { dist, check } = fixture(t);
    mkdirSync(join(dist, "assets"), { recursive: true });
    writeFileSync(join(dist, "index.html"), "<main></main>");
    writeFileSync(join(dist, "assets", "main-AbCd1234.js"), 'fetch("/api/status")');
    const target = join(dist, file);
    mkdirSync(dirname(target), { recursive: true });
    writeFileSync(target, value);
    check(1);
  });
}
