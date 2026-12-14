# Disposable PostgreSQL regressions

The standard suite skips these tests. To opt in, install PostgreSQL 18 in
`%ProgramFiles%\PostgreSQL\18\bin` on Windows. Use a normal, non-elevated
PowerShell session at the repository root. No running service is required.
Opt-in requires a fixed local, non-junction Windows Local AppData directory
and no ambient `PG*` variables. If needed, use a dedicated test session without
those variables; do not change machine or user settings.

```powershell
$previous = $env:SCT_TEST_POSTGRES
try {
    $env:SCT_TEST_POSTGRES = '1'
    dotnet test SwedesClanTracker.Core.Tests -c Release --filter 'FullyQualifiedName~PostgresRegressionTests|FullyQualifiedName~Postgres_discovery|FullyQualifiedName~Postgres_merge'
} finally {
    $env:SCT_TEST_POSTGRES = $previous
}
```

Expect **no skips**. These tests cover migration of a legacy promotion,
competing approvals issuing only one fake WOM write, discovery rollback and
recovery, and retrying a merge after local rollback without repeating a
successful fake WOM deletion. Opting in without the required tools fails.

Each test creates a SCRAM-protected cluster under its own Local AppData
subdirectory, bound only to `127.0.0.1` on an ephemeral port. No external
connection string, app settings or real providers are used. Sessions are checked against the generated server
identity and data directory before writes. The fixture stops its own process and
removes its own directory on normal disposal. If a helper times out or ownership
cannot be verified, the fixture preserves the directory. Let the test host
finish cleanup; forcibly killing it can leave an orphaned process or directory.
