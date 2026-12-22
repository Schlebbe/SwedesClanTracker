#!/usr/bin/env bash
# Offline only. Redirect all absolute paths in copies; no systemd or PostgreSQL.
set -euo pipefail
PATH=/usr/bin:/bin # Git Bash should not use the Windows find/timeout commands.

src="$(cd "${BASH_SOURCE[0]%/*}/.." && pwd)"
root="$(mktemp -d /tmp/sct-backup-test.XXXXXXXX)"
[[ $root =~ ^/tmp/sct-backup-test\.[[:alnum:]]{8}$ && -d $root && ! -L $root ]] || exit 1
trap 'rm -rf -- "$root"' EXIT
cd "$root"
mkdir -p scripts/linux fixtures units bin
for name in run-pi-backup.sh install-pi-backup-timer.sh; do
  sed -e 's/if \[ "${EUID:-$(id -u)}" -ne 0 \]; then/if false; then/' \
      -e "s#/etc/swedesclantracker#$root/fixtures#g" \
      -e "s#/var/backups/swedesclantracker#$root/dumps#g" \
      -e "s#/usr/local/sbin/#$root/bin/#g" \
      -e "s#/etc/systemd/system/#$root/units/#g" \
      "$src/$name" >"scripts/linux/$name"
  if grep -Eq 'EUID|/etc/|/usr/local|/var/backups' "scripts/linux/$name"; then
    echo "Fixture path replacement failed" >&2; exit 1
  fi
done

sudo() {
  [[ $1 != -n ]] || shift
  [[ $1 == -u && $2 == postgres ]] || return 92
  shift 2
  echo "$*" >>"$root/calls"
  case "$1" in
    pg_dump)
      [[ $* == *"$target"* ]] || return 90
      case "$scenario" in
        partial) printf incomplete; return 3 ;;
        empty) return 0 ;;
        timeout) printf incomplete; return 124 ;;
        *) printf validated ;;
      esac ;;
    pg_restore)
      [[ $* == *--file=/dev/null* && $(cat) == validated && $scenario != invalid ]] || return 1 ;;
    *) return 93 ;;
  esac
}
timeout() {
  [[ $1 == -k && $2 == 30s && $3 == 30m ]] || return 91
  shift 3
  [[ $1 == sudo ]] || return 94
  sudo "${@:2}"
}
systemctl() { echo "stub: $*" >>"$root/calls"; }
date() { echo 20301201T000000Z; }
stat() {
  if [[ $scenario == writable ]]; then echo 777; else echo 750; fi
}
# The install check runs the runner in its own shell; it must not dump.
bash() {
  [[ $1 == "$root/scripts/linux/run-pi-backup.sh" && $2 == --check-target ]] || return 95
  ( source "$1" "$2" )
}
write_env() {
  printf 'ConnectionStrings__DefaultConnection=Host=%s;Port=5432;Database=%s;Username=fixture;Password=CANARY=123\n' "$2" "$3" >"$root/fixtures/$1.env"
}
failures=0
run_case() {
  local scenario=$1 expected=$2 code output script=run-pi-backup.sh
  local target=custom_clan db=custom_clan retention=7
  local -a params=()
  case "$scenario" in
    install-*) script=install-pi-backup-timer.sh ;;
    default) target=swedesclantracker ;;
    invalid-days) retention=0 ;;
  esac
  local BACKUP_DIR="$root/dumps-$scenario"
  mkdir "$BACKUP_DIR"
  local final="$BACKUP_DIR/$target-20301201T000000Z.dump"
  local old="$BACKUP_DIR/$target-20220101T000000Z.dump"
  local other="$BACKUP_DIR/$target-alt-20220101T000000Z.dump"
  touch -t 202201010000 "$old" "$other"
  : >"$root/calls"
  write_env api localhost "$target"
  write_env worker 127.0.0.1 "$target"
  case "$scenario" in
    install-mismatch|mismatch) write_env worker localhost other ;;
    install-custom) params=("$target"); db='' ;;
    install-conflict) params=(another) ;;
    default) db='' ;;
    wrong-port) sed -i 's/Port=5432/Port=5433/' "$root/fixtures/api.env" ;;
    duplicate) cat "$root/fixtures/api.env" >>"$root/fixtures/worker.env" ;;
    bad-host) write_env api elsewhere "$target" ;;
    ambiguous) write_env api localhost "$target;Database=other" ;;
    collision) echo -n original >"$final" ;;
    bad-name) db='bad*' ;;
  esac
  set +e
  output=$(
    unset SWEDES_DB_NAME
    if [[ -n $db ]]; then export SWEDES_DB_NAME="$db"; fi
    export RETENTION_DAYS="$retention"
    set -- "${params[@]}"
    source "$root/scripts/linux/$script" 2>&1
  )
  code=$?
  set -e
  if [[ ( $expected == ok && $code != 0 ) || ( $expected == fail && $code == 0 ) || $output == *CANARY* ||
        ! -f $other ]] || compgen -G "$BACKUP_DIR/.*partial*" >/dev/null; then
    echo "FAIL $scenario (exit $code)"; failures=1; return
  fi
  if [[ $scenario == install-* ]]; then
    if [[ $expected == ok ]]; then
      if ! grep -Fxq "Environment=SWEDES_DB_NAME=$target" "$root/units/swedesclantracker-db-backup.service"; then
        echo "FAIL $scenario (unit)"; failures=1; return
      fi
    elif [[ -s $root/calls ]]; then
      echo "FAIL $scenario (changed systemd)"; failures=1; return
    fi
  elif [[ $expected == ok ]]; then
    if [[ ! -f $final || $(cat "$final") != validated || -f $old ]] || ! grep -q '^pg_restore ' "$root/calls"; then
      echo "FAIL $scenario (publishing or retention)"; failures=1; return
    fi
  elif [[ ! -f $old || ( $scenario != collision && -e $final ) || ( $scenario == collision && $(cat "$final") != original ) ]]; then
    echo "FAIL $scenario (changed final backup or retention on failure)"; failures=1; return
  fi
  case "$scenario" in
    mismatch|bad-host|ambiguous|bad-name|invalid-days|wrong-port|duplicate|writable)
      if [[ -s $root/calls ]]; then echo "FAIL $scenario (attempted dump)"; failures=1; return; fi ;;
  esac
  echo "PASS $scenario"
}
run_case install-mismatch fail
run_case install-conflict fail
run_case install-custom ok
run_case default ok
run_case custom ok
for scenario in partial timeout empty invalid collision invalid-days bad-name mismatch bad-host ambiguous wrong-port duplicate writable; do
  run_case "$scenario" fail
done
exit "$failures"
