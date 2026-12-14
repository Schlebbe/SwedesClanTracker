#!/usr/bin/env bash
# Real release wrappers and verifier, synthetic trees, no build tools or network.
set -euo pipefail

src="$(cd "${BASH_SOURCE[0]%/*}/../../.." && pwd)"
node_bin="$(command -v node)"
root="$(mktemp -d /tmp/sct-bundle-test.XXXXXXXX)"
[[ $root =~ ^/tmp/sct-bundle-test\.[[:alnum:]]{8}$ && -d $root && ! -L $root ]] || exit 1
trap 'command rm -rf -- "$root"' EXIT
cd "$root"
frontend="$root/swedesclantracker-frontend"
OUTPUT_ROOT="$root/out"
mkdir -p scripts/linux "$frontend/scripts" "$OUTPUT_ROOT/api" "$OUTPUT_ROOT/worker"
cp "$src/scripts/linux/"{publish-release,deploy-to-pi}.sh scripts/linux/
cp "$src/swedesclantracker-frontend/scripts/assert-production-bundle.mjs" "$frontend/scripts/"
for bundle in "$frontend/dist" "$OUTPUT_ROOT/frontend"; do
  mkdir -p "$bundle/assets/chunks"
  echo '<main></main>' >"$bundle/index.html"
  echo 'fetch("/api/status")' >"$bundle/assets/chunks/main-aBcD1234.js"
done

# No executable except the known Node binary is reachable inside a wrapper.
dirname() { echo "${1%/*}"; }
node() { "$node_bin" "$@"; }
npm() { :; }
dotnet() { echo BACKEND; }
rm() { echo REMOVE; }
mkdir() { echo MKDIR; }
cp() { echo COPY; }
ssh() { echo SSH; }
rsync() { echo UPLOAD; }

failed=0
check() {
  local script=$1 expect=$2 output code
  set +e
  output=$(PATH=/nonexistent-sct-test-bin; source "$root/scripts/linux/$script.sh" mock.invalid 2>&1)
  code=$?
  set -e
  if [[ $expect == clean && $code == 0 && $output == *'Production bundle'* &&
        ( ( $script == publish-release && $output == *COPY* ) || ( $script == deploy-to-pi && $output == *UPLOAD* ) ) ]]; then
    echo "PASS $script/$expect"
  elif [[ $expect == blocked && $code != 0 && $output == *'Production bundle'* &&
          ! $output =~ (BACKEND|REMOVE|MKDIR|COPY|SSH|UPLOAD) ]]; then
    echo "PASS $script/$expect"
  else
    echo "FAIL $script/$expect: $output"
    failed=1
  fi
}
check publish-release clean
check deploy-to-pi clean
echo 'https://sct-dev-proxy.invalid:5166' >"$frontend/dist/assets/chunks/main-aBcD1234.js"
echo 'operator-console-gate3-fixture' >"$OUTPUT_ROOT/frontend/index.html"
check publish-release blocked
check deploy-to-pi blocked
exit "$failed"
