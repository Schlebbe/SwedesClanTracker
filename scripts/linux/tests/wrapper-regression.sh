#!/usr/bin/env bash
# Synthetic remote shell for the Linux and Windows Pi wrapper regressions.
# Invoked with two arguments by the PowerShell harness, otherwise runs Linux tests.
set -eu

mock_systemctl() {
  case "$*" in
    "stop "*) [[ $scenario != stop-fail ]] || return 33 ;;
    "start "*)
      if [[ $* == *swedesclantracker-worker* ]]; then echo STARTED-WORKER; fi
      if [[ $* == *swedesclantracker-api* && $scenario == api-fail ]]; then return 42; fi
      ;;
    "reload "*) [[ $scenario != reload-fail ]] || return 14 ;;
    "show "*)
      if [[ $scenario == still-active ]]; then echo active; else echo inactive; fi ;;
    *"status "*) echo status; [[ $scenario != status-fail ]] || return 3 ;;
    "is-active "*|"is-enabled "*)
      local mode=$1 service any=1
      shift
      for service; do
        if [[ $mode == is-enabled ]]; then
          if [[ $scenario == disabled && $service == swedesclantracker-api ]]; then echo disabled; continue; fi
          echo enabled
        elif [[ $scenario == worker-inactive && $service == swedesclantracker-worker ]]; then
          echo inactive; continue
        else
          echo active
        fi
        any=0 # systemctl succeeds for multiple names if ANY one is active.
      done
      return "$any" ;;
    *) echo "Unexpected service command" >&2; return 99 ;;
  esac
}
systemctl() { mock_systemctl "$@"; }
sudo() {
  if [[ $1 == -n ]]; then shift; fi
  if [[ $1 == -u ]]; then shift 2; fi
  case "$1" in
    systemctl) shift; mock_systemctl "$@" ;;
    true|mkdir|chown|find|ls|journalctl|sh) return 0 ;;
    psql) [[ $scenario != sql-fail ]] || return 3 ;;
    rm) echo CLEANUP-RAN; [[ $scenario != cleanup-fail ]] || return 1 ;;
    rsync) echo INSTALL-RAN; [[ $scenario != copy-fail ]] || return 23 ;;
    *) echo "Unexpected privileged command" >&2; return 99 ;;
  esac
}
curl() {
  case "$scenario" in
    bad-http) echo 500 ;;
    partial-http) echo 200; return 28 ;;
    *) echo 401 ;;
  esac
}
ls() { :; }
hostname() { echo mock; }
whoami() { echo fixture; }
head() { local line; while IFS= read -r line; do echo "$line"; done; }
dirname() { echo "${1%/*}"; }
# This harness isolates the remote commands. bundle-regression.sh exercises
# the real local verifier before any remote command can run.
node() { [[ $1 == */scripts/assert-production-bundle.mjs && $2 == "$OUTPUT_ROOT/frontend" ]]; }
rsync() { :; }
ssh() (
  # Only run synthetic commands. Never execute the upload-preparation rm/mkdir.
  local command="${!#}"
  if [[ $command == 'rm -rf /tmp/swedesclantracker-'* || $command == "rm -rf '/tmp/swedesclantracker-"* ]]; then
    exit 0
  fi
  # The remote does NOT inherit errexit from the local deployment wrapper.
  set +eu
  set +o pipefail
  eval "$command"
)

if [[ $# -eq 2 ]]; then
  scenario=$1
  PATH=/nonexistent-sct-test-bin
  if [[ $scenario == discord-* ]]; then
    # The entire staging workflow is synthetic; never touch a real path.
    mkdir() {
      [[ $(umask) == 0077 && $* == '-m 0700 -- /tmp/sct-worker-env-'* && $scenario != discord-denied ]] || return 1
      echo CREATED
    }
    id() { [[ $* == -u ]] && echo 1234; }
    stat() {
      case "$scenario" in
        discord-wrong-owner) echo 1235:700 ;;
        discord-wrong-mode) echo 1234:755 ;;
        *) echo 1234:700 ;;
      esac
    }
    rm() {
      [[ $* == '-f -- /tmp/sct-worker-env-'*/worker.env && $scenario != discord-*cleanup-fail ]] || return 1
      echo REMOVED
    }
    rmdir() {
      [[ $* == '-- /tmp/sct-worker-env-'* ]] || return 1
      echo CLEARED
    }
    sudo() {
      case "$*" in
        '-n install -m 0600 /tmp/sct-worker-env-'*'/worker.env /etc/swedesclantracker/worker.env')
          [[ $scenario != discord-install-fail ]] || return 1
          echo INSTALLED ;;
        '-n systemctl stop swedesclantracker-worker')
          [[ $scenario != discord-stop-fail ]] || return 1
          echo STOPPED ;;
        '-n systemctl start swedesclantracker-worker')
          [[ $scenario != discord-start-fail ]] || return 1
          echo STARTED ;;
        '-n systemctl is-active swedesclantracker-worker') [[ $scenario != discord-inactive ]] ;;
        *) return 99 ;;
      esac
    }
  fi
  set +eu
  source "$2"
  exit $?
fi

here="$(cd "${BASH_SOURCE[0]%/*}/.." && pwd)"
OUTPUT_ROOT=$(mktemp -d)
trap 'rmdir "$OUTPUT_ROOT/api" "$OUTPUT_ROOT/worker" "$OUTPUT_ROOT/frontend" "$OUTPUT_ROOT"' EXIT
mkdir "$OUTPUT_ROOT/api" "$OUTPUT_ROOT/worker" "$OUTPUT_ROOT/frontend"
failed=0
test_entry() {
  local scenario=$1 script=$2 expected=$3 output code
  set +e
  output=$(PATH=/nonexistent-sct-test-bin; source "$here/$script.sh" mock.invalid 2>&1)
  code=$?
  set -e
  if [[ ( $expected == ok && $code != 0 ) || ( $expected == fail && $code == 0 ) ||
        ( $scenario == stop-fail && $output == *INSTALL-RAN* ) ||
        ( $scenario == api-fail && $output == *STARTED-WORKER* ) ||
        ( $expected == ok && $script == deploy-to-pi && $output != *STARTED-WORKER* ) ]]; then
    echo "FAIL $script/$scenario: exit=$code: $output"
    failed=1
  else
    echo "PASS $script/$scenario"
  fi
}
test_entry ok deploy-to-pi ok
test_entry ok verify-pi-stack ok
for scenario in stop-fail copy-fail api-fail reload-fail worker-inactive; do
  test_entry "$scenario" deploy-to-pi fail
done
for scenario in disabled worker-inactive bad-http partial-http; do
  test_entry "$scenario" verify-pi-stack fail
done
exit "$failed"
