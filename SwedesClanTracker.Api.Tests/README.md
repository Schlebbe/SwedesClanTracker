# HTTP contract checks

The normal API suite checks that missing, blank or example credentials stop
startup before database resolution and that custom values are preserved.
The isolated host has no default database or outbound client. The real HTTP
case is opt-in.
Use the [disposable PostgreSQL 18 prerequisites](../SwedesClanTracker.Core.Tests/Postgres/README.md)
and a non-elevated Windows PowerShell session at the repository root:

```powershell
$previous = $env:SCT_TEST_POSTGRES
try {
    $env:SCT_TEST_POSTGRES = '1'
    dotnet test SwedesClanTracker.Api.Tests -c Release --filter 'FullyQualifiedName~HttpHostContractTests'
} finally {
    $env:SCT_TEST_POSTGRES = $previous
}
```

Expect **24 passes and no skips**. Kestrel listens on an ephemeral IPv4 loopback
port. The test uses the API's actual service setup, startup migration, cookie
middleware, routes and controllers. It checks signed-out 401s, login and session,
dashboard, manual pet validation and persistence, the legacy run-once `queued`
count, filtered console roster and logout.
The count is a roster plan, not evidence that the Worker queued or ran any jobs.

The empty test host uses generated credentials, in-memory cookie keys, fake
Temple/WOM clients and no appsettings, proxy or redirects. Requests run one at
a time with separate contexts over the fixture's verified open connection. This
does not exercise service installation, live providers, Worker, TLS, a reverse
proxy, a browser or concurrent requests.

Let the test finish cleanup even on assertion failure. Hard-killing the test
process can orphan its private PostgreSQL server and scratch directory. The
fixture also preserves scratch if helper shutdown or ownership is uncertain.
