#!/usr/bin/env bash
set -euo pipefail

if [ "${EUID:-$(id -u)}" -ne 0 ]; then
  echo "Run with sudo: sudo $0" >&2
  exit 1
fi

db_name="${SWEDES_DB_NAME-swedesclantracker}"
backup_dir="${BACKUP_DIR-/var/backups/swedesclantracker}"
retention_days="${RETENTION_DAYS-7}"
if [[ ! $db_name =~ ^[a-zA-Z0-9_][a-zA-Z0-9_-]{0,62}$ ]]; then
  echo "Set SWEDES_DB_NAME to a simple PostgreSQL database name." >&2
  exit 1
fi

# Support the simple connection strings in deploy/env/*.example. Validate the
# configured target, not connectivity or running processes. Never shell-source
# the env files, log their contents, or pass credentials as process arguments.
for service in api worker; do
  if ! awk -v expected="$db_name" '
    function trim(s) { sub(/^[ \t]+/, "", s); sub(/[ \t\r]+$/, "", s); return s }
    {
      pos = index($0, "=")
      if (!pos || tolower(trim(substr($0, 1, pos-1))) != "connectionstrings__defaultconnection") next
      line = trim(substr($0, pos+1))
      if (++seen != 1 || line ~ /["\047\\]/) exit 1
      count = split(line, fields, ";")
      for (i=1; i<=count; i++) {
        if (trim(fields[i]) == "") continue
        p = index(fields[i], "=")
        if (!p) exit 1
        key = tolower(trim(substr(fields[i], 1, p-1)))
        val = trim(substr(fields[i], p+1))
        if (key == "host") {
          if (++hosts != 1 || (val != "localhost" && val != "127.0.0.1")) exit 1
        } else if (key == "database") {
          if (++dbs != 1 || (":" val) != (":" expected)) exit 1
        } else if (key == "port") {
          if (++ports != 1 || val !~ /^5432$/) exit 1
        } else if (key != "username" && key != "password") exit 1
      }
    }
    END { if (seen != 1 || dbs != 1 || hosts != 1) exit 1 }
  ' "/etc/swedesclantracker/$service.env"; then
    echo "$service database target unavailable, unsupported or inconsistent; backup refused." >&2
    exit 1
  fi
done
if [[ $# == 1 && $1 == --check-target ]]; then exit 0; fi
if [[ $# != 0 || ! $retention_days =~ ^[1-9][0-9]{0,3}$ || $backup_dir != /* || $backup_dir == / || -L $backup_dir ]]; then
  echo "Expected no arguments, a dedicated absolute backup directory and 1-9999 retention days." >&2
  exit 1
fi

umask 077
mkdir -p -- "$backup_dir"
mode="$(stat -c '%a' -- "$backup_dir")"
if [[ ! -O $backup_dir || $backup_dir -ef / ]] || (( (8#$mode & 0022) != 0 )); then
  echo "Use a dedicated root-owned backup directory not writable by group or others." >&2
  exit 1
fi

timestamp="$(date -u '+%Y%m%dT%H%M%SZ')"
backup_file="$backup_dir/${db_name}-${timestamp}.dump"
partial=$(mktemp -- "$backup_dir/.$db_name.partial.XXXXXXXX")
trap 'rm -f -- "$partial"' EXIT
trap 'exit 1' HUP INT TERM
timeout -k 30s 30m sudo -n -u postgres pg_dump --no-password -Fc -h /var/run/postgresql -p 5432 --dbname="$db_name" >"$partial"
# Read through the archive as SQL, with no restore destination or DB connection.
test -s "$partial"
timeout -k 30s 30m sudo -n -u postgres pg_restore --exit-on-error --file=/dev/null <"$partial"
chmod 640 "$partial"
# Publish only validated data, atomically and without replacing an earlier dump.
ln -T -- "$partial" "$backup_file"
echo "Backup created: $backup_file"

# Never prune a different database that merely shares our prefix.
find "$backup_dir" -maxdepth 1 -regextype posix-extended -type f \
  -regex ".*/${db_name}-[0-9]{8}T[0-9]{6}Z[.]dump" -mtime +"$retention_days" -delete
