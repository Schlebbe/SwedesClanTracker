# SwedesClanTracker

Local full-stack OSRS clan rank tracker:
- `SwedesClanTracker.Api` (ASP.NET Core Web API + cookie auth)
- `SwedesClanTracker.Worker` (continuous roster/stat sync worker + Discord bot)
- `SwedesClanTracker.Core` (EF Core models + rank/lifecycle logic)
- `swedesclantracker-frontend` (React + Vite dashboard)

Production is Raspberry Pi first: PostgreSQL, `systemd`, and `nginx`. Windows remains supported for local development and optional service hosting, but SQL Server is no longer used.

## Starting from a clean clone

Use [the frontend guide](docs/FRONTEND_MVP_IMPLEMENTATION.md) for the active
console routes and [rank policy](docs/RANK_POLICY.md) for the live ladder.
[AGENTS.md](AGENTS.md) also requires a private redesign brief,
`docs/CODEX_TASKS.md`, for frontend implementation. It is intentionally
ignored by Git. If it is missing, pause that work and obtain the local brief;
do not commit it. The public guide is not a substitute for the brief.

## Defaults
- Tracker defaults:
  - `Tracker:TempleApiCallsPerMinute = 5`
  - `Tracker:DiscordDeleteDelayMinutes = 5`
  - `Tracker:DiscordDeleteHardCapMinutes = 10`
- Production API bind URL: `http://127.0.0.1:5166`
- Production dashboard: `nginx` on port `80`, intended for LAN-only access.

## API credentials
Set both `Auth:Username` and `Auth:Password` before starting the API. On Windows
and the Pi, the API stops before database migration if either setting is blank
or matches `CHANGE_ME`, `YOUR_ADMIN_USER` or `YOUR_ADMIN_PASS`. All three examples
are reserved in both fields so swapping them does not bypass the check. Only
this check ignores case and surrounding whitespace. Login requires an exact match.

## Database
The app uses PostgreSQL everywhere.

Connection string format:
```text
Host=localhost;Port=5432;Database=swedesclantracker;Username=swedes;Password=YOUR_PASSWORD
```

For Windows development, use a separate local database such as `swedesclantracker_dev`. The Raspberry Pi production database should live on the Pi and use `localhost` from the Pi's point of view.

## Run Locally On Windows
Prerequisites:
- .NET 10 SDK
- Node.js/npm
- PostgreSQL

Create a local development database using pgAdmin or `psql`. Recommended dev database name:
```text
swedesclantracker_dev
```

Run from the repository root. Store development credentials in user secrets,
not in tracked configuration. The API migrates the configured database on
startup, so verify that both hosts point to the development database.

API:
```powershell
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=swedesclantracker_dev;Username=swedes;Password=YOUR_PASSWORD" --project SwedesClanTracker.Api
dotnet user-secrets set "TempleOsrs:ApiKey" "YOUR_KEY" --project SwedesClanTracker.Api
dotnet user-secrets set "WiseOldMan:VerificationCode" "YOUR_WOM_VERIFICATION_CODE" --project SwedesClanTracker.Api
dotnet user-secrets set "Auth:Username" "YOUR_ADMIN_USER" --project SwedesClanTracker.Api
dotnet user-secrets set "Auth:Password" "YOUR_ADMIN_PASS" --project SwedesClanTracker.Api
```

Optional Worker (for a separate, authorized sync test only):
```powershell
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=swedesclantracker_dev;Username=swedes;Password=YOUR_PASSWORD" --project SwedesClanTracker.Worker
dotnet user-secrets set "TempleOsrs:ApiKey" "YOUR_KEY" --project SwedesClanTracker.Worker
dotnet user-secrets set "WiseOldMan:VerificationCode" "YOUR_WOM_VERIFICATION_CODE" --project SwedesClanTracker.Worker
dotnet user-secrets set "DiscordBot:Enabled" "false" --project SwedesClanTracker.Worker
```

To view the console, use two terminals. Start the API first and wait for it
to listen on port 5166:
```powershell
dotnet run --project SwedesClanTracker.Api
```

Start the frontend from the second terminal:
```powershell
cd swedesclantracker-frontend
npm ci
$env:VITE_API_PROXY_TARGET = "http://127.0.0.1:5166"
npm run dev
```

The Worker is not needed to view existing data. It contacts external providers
even with Discord disabled. Confirm the roster sources, credentials and target
groups (`TempleOsrs:GroupId` and `WiseOldMan:GroupId`) before starting it.
A local database does not isolate those calls. For an authorized sync run,
start `dotnet run --project SwedesClanTracker.Worker` in a third terminal
after API startup.

### What a manual roster sync returns

The authenticated legacy `POST /api/sync/run-once` reconciles the roster and
returns e.g. `{"queued": 2}`. The field name is kept for compatibility: it
counts **planned player IDs**, not queued or completed jobs. The API does
not dispatch those IDs or fetch individual stats. The Worker builds its own
plan on a separate schedule. A failed provider lookup can still leave new
Temple discoveries saved; a failure is not a successful count of zero.

## Raspberry Pi Production
The Pi should have:
- PostgreSQL
- nginx
- .NET 10 ASP.NET Core runtime
- rsync and jq
- UFW/fail2ban/unattended-upgrades

The repo includes Pi deployment assets:
- `scripts/linux/publish-release.sh`
- `scripts/linux/create-pi-database.sh`
- `scripts/linux/install-pi-services.sh`
- `scripts/linux/deploy-to-pi.sh`
- `scripts/linux/verify-pi-stack.sh`
- `scripts/linux/run-pi-backup.sh`
- `scripts/linux/install-pi-backup-timer.sh`
- `deploy/systemd/*.service`
- `deploy/nginx/swedesclantracker.conf`
- `deploy/env/*.example`

The current rank policy is documented in [`docs/RANK_POLICY.md`](docs/RANK_POLICY.md).
The completed 2026-11-01 cutover is retained for audit and recovery in
[`tools/migrations/2026-11-01-brassican`](tools/migrations/2026-11-01-brassican/README.md),
outside the normal application solution.

The Windows Pi deployment script normally publishes the full stack,
restarts the services and runs verification. Optional `-BackendOnly` skips frontend work;
`-NoRestart` requires API and Worker to be stopped and leaves them stopped.
Discord profile/configuration changes restart Worker by default. `-NoRestart`
only stages settings. An unchanged file never triggers a restart and does **not**
prove that Worker loaded it. Inspect the file with `get-pi-discord-profile.ps1`,
then deliberately run `scripts/windows/pi/control-pi-worker.ps1 -Action restart`
when ready. Use `-WhatIf` to preview changes without remote side effects.

Frontend publishing and uploads require Node.js on the **workstation**, including
`-SkipBuild` and `-SkipPublish` paths. `-BackendOnly` skips frontend checks.
The wrappers check the Vite output before replacing release files and check
the upload directory before any SSH step. `-SkipVerify` only skips remote
verification. Run `npm run verify:bundle` in the frontend to check `dist`.
The recursive check looks for known fixture/proxy markers, not arbitrary
private URLs or secrets. The synthetic Vite regression runs from the repo
root after `npm ci` in the frontend:

```text
node --test scripts/tests/frontend-bundle-regression.mjs
```

Run the isolated Pi regressions without accessing a Pi (on Windows put Git for Windows `bash.exe` and `awk.exe` on PATH):

```powershell
pwsh -NoProfile -File scripts/windows/pi/tests/deployment-and-discord-regression.ps1
pwsh -NoProfile -File scripts/windows/pi/tests/redacted-env-regression.ps1
pwsh -NoProfile -File scripts/windows/pi/tests/remote-failure-regression.ps1
pwsh -NoProfile -File scripts/windows/pi/tests/discord-staging-regression.ps1
```

```bash
bash scripts/linux/tests/bundle-regression.sh
bash scripts/linux/tests/wrapper-regression.sh
bash scripts/linux/tests/backup-regression.sh
```

### From a Windows workstation

Run these scripts in PowerShell from the repository root. Check the target
host, SSH key and known-hosts file before making changes. For example, preview
a deployment with `pwsh -NoProfile -File scripts/windows/pi/deploy-pi-stack.ps1 -WhatIf`.

- Deploy Pi stack:
  - `scripts/windows/pi/deploy-pi-stack.ps1`
- Switch Pi worker to temporary Discord:
  - `scripts/windows/pi/discord/set-pi-discord-profile.ps1 -ProfileName temporary`
  - `scripts/windows/pi/discord/switch-pi-discord-temporary.ps1`
- Switch Pi worker to real Discord:
  - `scripts/windows/pi/discord/set-pi-discord-profile.ps1 -ProfileName real`
  - `scripts/windows/pi/discord/switch-pi-discord-real.ps1`
- Show the configured Discord profile on disk (not the running worker):
  - `scripts/windows/pi/discord/get-pi-discord-profile.ps1`
- Verify Pi burn-in health:
  - `scripts/windows/pi/verify-pi-stack.ps1`
- Check selected assignment names in the Pi API and Worker env files:
  - `scripts/windows/pi/get-pi-redacted-env.ps1` now reports only `present` or
    `missing` for a fixed list of keys per file. It checks case-insensitive
    `KEY=...` lines, including empty assignments, not effective service settings.
    Values, comments and other keys are omitted. The Pi needs `base64` and
    noninteractive sudo access to `awk`. Incomplete or unexpected responses fail
    without printing a partial report or raw errors.
- Manage Pi sudo access bootstrap for Codex/operator automation:
  - `scripts/windows/pi/set-pi-sudo-access.ps1`
- Run promotion posted-event ownership repair (dry-run by default):
  - `scripts/windows/pi/repair-pi-promotion-posted-ownership.ps1`
- Check EF SQL logging verbosity recommendation on Pi:
  - `scripts/windows/pi/check-pi-logging-profile.ps1`
- Control Pi worker quickly:
  - `scripts/windows/pi/control-pi-worker.ps1`
- Control Pi API quickly:
  - `scripts/windows/pi/control-pi-api.ps1`

The parallel Windows/SQL Server burn-in was a historical migration, not a
current deployment option. There is no automated Windows rollback in this
checkout. Do not start a second Worker against the live clan to validate it.

Optional Windows service maintenance, separate from Pi deployment:
- `scripts/windows/check-services.ps1`
- `scripts/windows/publish-release.ps1`
- `scripts/windows/install-services.ps1`
- `scripts/windows/update-services.ps1`
- `scripts/windows/uninstall-services.ps1`

For the local Windows services, preview install/update/uninstall with `-WhatIf`.
To apply changes open PowerShell **as Administrator** first; the scripts never
relaunch themselves. Use distinct literal service names. Install supplies missing
environment defaults and replaces only nonempty options you pass. Omitted settings
(including custom bindings) and existing logon accounts are preserved; specify
`-UseLocalSystem` explicitly to reset an existing account. New services default
to LocalSystem. For a custom account, use
`-UseLocalSystem:$false -ServiceCredential (Get-Credential)` within the elevated
session. Avoid secrets in shell history or process arguments. Reconfiguring
an existing service requires local CIM access. Install checks both existing
service environments before publishing and rereads each before writing.
A failed start now fails the operation. Check both services after
a failure: configuration changes are not transactional. The check script expects
two running services and an HTTP 401 or 200 response (reachability, not an auth test).

Offline command-double regression: `powershell -NoProfile -File scripts/windows/tests/service-regression.ps1`
(or `pwsh` on Windows).

Discord profile switching setup (one-time on your workstation):
```powershell
Copy-Item deploy\env\discord-profiles.example.json deploy\env\discord-profiles.json
```
`deploy/env/discord-profiles.json` is git-ignored. Token precedence: explicit
`-DiscordToken`, configured Pi `worker.env`, local `DISCORD_BOT_TOKEN`, then a
masked prompt. Blank and `CHANGE_ME` values in either fallback are skipped;
invalid explicit values fail. Avoid typing tokens into shell history or passing
them on a process command line. The upload uses a new private (0700) Pi directory
and installs `worker.env` as 0600. A failed transfer or apply still triggers cleanup.
If cleanup cannot be confirmed, check the reported path before retrying.
The scripts enable the bot. Use a nonzero channel ID and a unique positive role ID
per listed rank from the example. `RankRoleIds: {}` clears the file map; omitting
`RankRoleIds` preserves it. A stored invalid map needs an explicit replacement.
File matching requires enabled settings, a non-placeholder token, matching IDs and
an explicit matching rank map. It cannot verify the running profile, token validity,
Discord permissions or connectivity.

### Initial setup on the Pi

From the repository root on the Pi, use Bash explicitly. The scripts do not
need the executable bit. Review the nginx site and set `LAN_CIDR` to your own
network before installing services. The installer also enables the units and
can add a firewall rule.

```bash
sudo env LAN_CIDR="${LAN_CIDR:?Set your trusted LAN range}" bash scripts/linux/install-pi-services.sh
```

Create the database once. This can change the password of an existing role.
Enter the password at the prompt rather than putting it in the command line:

```bash
(
  read -r -s -p 'Database password: ' SWEDES_DB_PASSWORD || exit 1
  echo
  export SWEDES_DB_PASSWORD
  sudo --preserve-env=SWEDES_DB_PASSWORD bash scripts/linux/create-pi-database.sh
)
```

Create production env files from the examples **only on a fresh install**.
These commands overwrite existing settings:
```bash
sudo install -m 0600 deploy/env/api.env.example /etc/swedesclantracker/api.env
sudo install -m 0600 deploy/env/worker.env.example /etc/swedesclantracker/worker.env
sudo nano /etc/swedesclantracker/api.env
sudo nano /etc/swedesclantracker/worker.env
```

### From a Bash workstation

Build release artifacts with the .NET 10 SDK and Node/npm:

```bash
bash scripts/linux/publish-release.sh
```

Deploy and then verify separately from the workstation (requires SSH and
rsync). Replace both placeholders and verify the host first. Deployment
replaces the published files and restarts the services.

A fresh install protects `/etc/swedesclantracker` (root, mode 0750) and its
env files (0600). Use an authorized operator account with noninteractive
SSH and sudo for deployment. The strict verifier uses `sudo -n true` to
decide whether to run `ls` and `systemctl` with `sudo -n`; otherwise it runs
them unprivileged. On a fresh install that fallback can fail at the directory
check. Do not loosen permissions. Have an authorized operator check locally
if the required access isn't available.

```bash
PI_TARGET='user@host'
PI_KEY='/path/to/ssh/key'
bash scripts/linux/deploy-to-pi.sh "$PI_TARGET" "$PI_KEY" &&
bash scripts/linux/verify-pi-stack.sh "$PI_TARGET" "$PI_KEY"
```

Check the verifier version in your checkout. The strict version fails unless
the API, Worker and nginx are each enabled and active and the Pi's local
`/api/dashboard` probe returns HTTP 200 or 401. A 401 confirms a response,
not authenticated access. Older scripts list the env files without sudo
and only print the probe status. With those scripts, verify each unit and
the status yourself; successful script exit alone is not a health check.

### On the Pi after deployment

Check services and logs:
```bash
systemctl status swedesclantracker-api swedesclantracker-worker nginx
journalctl -u swedesclantracker-api -f
journalctl -u swedesclantracker-worker -f
```

Allow LAN-only dashboard access if it is not already configured:
```bash
sudo ufw allow from "${LAN_CIDR:?Set your trusted LAN range}" to any port 80 proto tcp
```

Do not port-forward the dashboard or API from the router.

## PostgreSQL Backup And Restore
The runner and timer use `SWEDES_DB_NAME` (default: `swedesclantracker`). For a custom
name, substitute the same name as database setup in **both** commands below.
Reinstall the timer after changing the name or updating the runner. Installation
checks the target and persists the name; each backup checks it again.

```bash
# One-off backup (also applies retention)
sudo env SWEDES_DB_NAME=swedesclantracker bash scripts/linux/run-pi-backup.sh
# Install daily backups at 03:30 local time
sudo bash scripts/linux/install-pi-backup-timer.sh swedesclantracker
```

Both Pi env files must specify the same simple local `ConnectionStrings__DefaultConnection`
as in the examples (Host=localhost or 127.0.0.1, port 5432, Database, Username,
Password). Other options, quotes, escapes, ambiguous or mismatched targets are
refused. These checks cover files, not running services or overrides. Dumps use
the local PostgreSQL socket in `/var/run/postgresql` on port 5432.

Use a dedicated root-owned directory, not writable by group or others, on a
filesystem with hard links (default `/var/backups/swedesclantracker`). The
runner publishes a timestamped dump only after `pg_dump` and an offline
`pg_restore` read-through succeed (GNU timeout: 30 minutes per step), then
prunes old dumps for that database (default retention: 7 days). Copy verified
backups off the Pi. A read-through is **not** a restore test.

Periodically restore a copy into a new disposable database, never the active one.
Use the local PostgreSQL administrator to create it with the app role as owner
(replace `swedes` if customized). Stop if creation fails, including if it already exists:
```bash
sudo -u postgres createdb -h /var/run/postgresql -p 5432 -O swedes swedesclantracker_restore &&
  pg_restore --exit-on-error -U swedes -h localhost -p 5432 -d swedesclantracker_restore /path/to/copy.dump
```

## Discord Bot
The checked-in settings keep Discord **off** and contain no destinations. Before
upgrading a Worker that relied on those defaults, explicitly configure the bot
and its destinations in the intended environment, then restart it. Token and
admin role alone no longer enable it.

- The Worker launch profile uses Development. Outside Production, configure only
  `TemporaryDiscordBot:Enabled=true`, `:Token`, a positive `:GuildId` and
  `:ChannelId` for a dedicated test bot and guild. Use an isolated development
  database too: older Discord messages can still be referenced by stored events.
  The Worker never fills in missing temporary settings from `DiscordBot`.
- Production uses `DiscordBot` as before. The Pi env template and both Pi profile
  scripts already set explicit activation and destinations when configured.
  For Windows services, set these in the Worker service environment, not just
  the installer’s token/admin arguments. Reapply them after uninstall/recreate.
- Within the selected section, environment variables (use `__` in place of `:`)
  override JSON and Development user secrets; command-line settings take
  precedence. Do not pass tokens on the command line. Without a launch profile
  or explicit environment, .NET defaults to Production. Check the environment
  and overrides before running the Worker locally.
- A positive primary channel is required. Omit or set the admin role or pet
  channel to `0` to deny admin actions or disable hiscores respectively. Production
  also accepts `GuildId=0` for channel-only posting without guild commands.
  These startup checks do not prove bot access or channel ownership.
- `RankRoleIds` is optional in either section. Use canonical clan rank names
  from [the example](deploy/env/discord-profiles.example.json), each with a
  unique positive decimal role ID. Subsets and empty maps are valid. Remove
  unused entries from all active sources: .NET merges keys across providers.
  An invalid enabled configuration leaves Discord offline with one startup
  warning and reports `Misconfigured` when tracker status is available.
  Correct it and restart the Worker. Roster sync is independent.

The worker can post actionable embeds for:
- Promotion candidates (`Approve`, `Dismiss`, `Mark Rename Suspect`)
- Temple/WiseOldMan review cards
- Rename cards, based on Wise Old Man's own record where it has one ([how renames work](docs/REVIEW_ACTIONS.md#renames)), and merge review cards
- A new `Always Included` list for the Wise Old Man plugin when a player outside the in-game clan changes name, with who has updated and who has not
- Pet hiscore updates

Important worker config:
- `DiscordBot:Enabled`
- `DiscordBot:Token`
- `DiscordBot:AdminRoleId`
- `DiscordBot:GuildId`
- `DiscordBot:ChannelId`
- `DiscordBot:PetHiscoresChannelId`
- `DiscordBot:WomListRoleId` (optional): the role of the people who sync Wise Old Man. The list card names and tags each of them, so the role itself does not have to be mentionable. With `0`, one press by an admin finishes the card. The role belongs to one server, so change it if you switch server.
- `TempleOsrs:GroupId`
- `WiseOldMan:GroupId`

Discord only needs outbound internet access from the Pi. No inbound Discord firewall ports are required.

## Notes
- Promotion candidates are created only as `PENDING`; never auto-approved.
- Pet overrides are temporary: an accepted sync clears an override once
  the stored count reaches it. See [pet counts and transfers](docs/RANK_POLICY.md#pet-counts-and-transfers-current-behavior)
  for manual edits, approval, hiscores and rename behavior.
- Player refresh scheduling:
  - Manual-front requests run first. `/update` for missing or new players uses the review queue instead.
  - Discord saves each accepted request before signaling the queue. The single tracker worker recovers OPEN requests on its next roster pass; notifications for the same player can share a fetch. Only the requests picked up for that attempt are acknowledged with its saved stats or contamination warning. Missing members finish with missing-review handling instead.
  - A request gets three unsuccessful player lookups. No stats, a provider exception or a timeout count once per completed attempt, not once per HTTP retry. After the first failure, recovery uses a review turn on a later roster pass, even across restarts. Coalesced requests keep separate budgets.
  - The third failure marks that request `FAILED`, not synced. Activity and diagnostic Discord history show the last reason. Normal roster refresh and any outstanding rename check continue independently. A new `/update` gets its own budget.
  - Queueing, shared roster failures, worker cancellation, superseded observations and rolled-back saves do not spend a lookup. Legacy OPEN requests without a recorded count start at zero regardless of age. A restart can repeat a provider read; remote calls are not exactly-once.
  - While normal syncs are waiting, give them a turn after two review attempts. Roster refills and manual interruptions do not restart that count.
  - Exception: a newly discovered name can lose rename eligibility at the next roster check. When a normal turn is due, first try this pass's remaining discoveries in order, then take the owed normal turn. A retry or repeated NEW status does not renew the exception.
  - If a discovered member temporarily has no WOM role, then returns before any accepted stats, that first observation still gets one rename check. This requires the same player and discovery evidence. It does not revisit established players or override missing reviews.
  - Otherwise each queue runs oldest queued first, without waiting for the other. The queue is process-local; sustained manual requests or new discoveries can still delay normal refreshes.
- Frontend calls backend endpoints only; no direct Temple/WiseOldMan calls from the browser.
