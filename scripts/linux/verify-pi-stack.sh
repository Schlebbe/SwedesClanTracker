#!/usr/bin/env bash
set -euo pipefail

if [ "$#" -lt 1 ]; then
  echo "Usage: $0 <user@host> [ssh-key-path]" >&2
  exit 1
fi

target="$1"
ssh_key="${2:-}"

ssh_args=(-o BatchMode=yes -o ConnectTimeout=8)
if [ -n "$ssh_key" ]; then
  ssh_args+=(-i "$ssh_key")
fi

run_remote() {
  ssh "${ssh_args[@]}" "$target" "$1"
}

echo "== Host =="
run_remote "hostname && whoami"

echo
echo "== Required files =="
run_remote 'if sudo -n true 2>/dev/null; then
  sudo -n ls -l /etc/swedesclantracker/api.env /etc/swedesclantracker/worker.env
else
  ls -l /etc/swedesclantracker/api.env /etc/swedesclantracker/worker.env
fi'

echo
echo "== Service states =="
run_remote 'set -e
if sudo -n true 2>/dev/null; then
  ctl() { sudo -n systemctl "$@"; }
else
  ctl() { systemctl "$@"; }
fi
for service in swedesclantracker-api swedesclantracker-worker nginx; do
  echo "$service"
  enabled=$(ctl is-enabled "$service")
  active=$(ctl is-active "$service")
  echo "$enabled $active"
  [ "$enabled" = enabled ] && [ "$active" = active ] || exit 1
done'

echo
echo "== API localhost probe =="
run_remote 'code=$(curl -s --max-time 10 -o /dev/null -w "%{http_code}" http://127.0.0.1:5166/api/dashboard) || exit 1
echo "api_status=$code"
case "$code" in 200|401) ;; *) exit 1 ;; esac'

echo
echo "Verification complete."
