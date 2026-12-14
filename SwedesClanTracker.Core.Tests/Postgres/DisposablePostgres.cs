using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace SwedesClanTracker.Core.Tests.Postgres;

internal sealed class PostgresFactAttribute : FactAttribute
{
    internal static bool Enabled => Environment.GetEnvironmentVariable("SCT_TEST_POSTGRES") == "1";

    public PostgresFactAttribute()
    {
        if (!Enabled) Skip = "Set SCT_TEST_POSTGRES=1 for disposable local PostgreSQL tests.";
    }
}

// One generated cluster per test. Never take a connection string or load app configuration.
internal sealed class DisposablePostgres : IAsyncDisposable
{
    private static readonly string Bin = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PostgreSQL", "18", "bin");
    private readonly string instance = $"sct_{Guid.NewGuid():N}";
    private readonly string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string scratchParent;
    private readonly DirectoryInfo scratch;
    private readonly string owner = Guid.NewGuid().ToString("N");
    private readonly int port;
    private Process? server;
    private bool cleanupBlocked;
    private string Data => Path.Combine(scratch.FullName, "data");

    public DisposablePostgres()
    {
        if (!PostgresFactAttribute.Enabled) throw new InvalidOperationException("PostgreSQL tests are opt-in.");
        RequireCleanEnvironment();
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(Bin) ||
            new[] { "initdb.exe", "postgres.exe", "pg_ctl.exe" }.Any(tool => !File.Exists(Path.Combine(Bin, tool))))
            throw new InvalidOperationException("These tests require PostgreSQL 18 for Windows under Program Files.");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // Never derive a scratch path from ambient TEMP/TMP, even during cleanup.
        scratchParent = RequireLocalDirectory(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify));
        var path = Path.Combine(scratchParent, instance);
        if (Path.Exists(path)) throw new InvalidOperationException("Scratch directory already exists.");
        scratch = Directory.CreateDirectory(path);
        RequireLocalDirectory(path);
        if (scratch.EnumerateFileSystemInfos().Any()) throw new InvalidOperationException("Scratch directory is not empty.");
        using (var marker = new FileStream(OwnerFile, FileMode.CreateNew, FileAccess.Write))
            marker.Write(Convert.FromHexString(owner));
        VerifyOwnership();
    }

    private static void RequireCleanEnvironment() =>
        RejectPostgresVariables(Environment.GetEnvironmentVariables().Keys.Cast<string>());

    internal static void RejectPostgresVariables(IEnumerable<string> names)
    {
        if (names.Any(key => key.StartsWith("PG", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Clear PG* variables in the test process before opting in.");
    }

    internal static string RequireLocalDirectory(string path)
    {
        // Reject UNC, device and relative paths before querying the filesystem.
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw new InvalidOperationException("A local Windows directory is required.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(full)!;
        if (full == root || new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new InvalidOperationException("A fixed local drive is required.");

        // Check from the root down. Do not follow a junction to inspect its descendants.
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar).Prepend(""))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidOperationException("Missing directory or reparse point in scratch path.");
        }
        return full;
    }

    private string OwnerFile => Path.Combine(scratch.FullName, ".owner");

    private void VerifyOwnership()
    {
        if (RequireLocalDirectory(scratch.FullName) != Path.Combine(scratchParent, instance) ||
            (File.GetAttributes(OwnerFile) & FileAttributes.ReparsePoint) != 0 ||
            !File.ReadAllBytes(OwnerFile).AsSpan().SequenceEqual(Convert.FromHexString(owner)))
            throw new InvalidOperationException("Refusing to use an unverified PostgreSQL scratch directory.");
    }

    public async Task StartAsync()
    {
        VerifyOwnership();
        var pwfile = Path.Combine(scratch.FullName, "init-password");
        var file = new FileStream(pwfile, FileMode.CreateNew, FileAccess.Write);
        try
        {
            await using (file)
                await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(password));
            await RunAsync("initdb", "-D", Data, "--no-instructions", "--no-locale", "-E", "UTF8", "-U", instance,
                "--auth=scram-sha-256", "--pwfile", pwfile);
        }
        finally
        {
            VerifyOwnership();
            File.Delete(pwfile);
        }

        // Keep the actual server handle, not a service name or an externally supplied PID.
        RequireLocalDirectory(Data);
        server = Start("postgres", "-D", Data, "-h", "127.0.0.1", "-p", port.ToString(),
            "-c", "unix_socket_directories=", "-c", $"cluster_name={instance}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!server.HasExited)
        {
            try
            {
                if (ReadPidFile() is [var pid, _, _, var boundPort, .., "ready"] &&
                    pid == server.Id.ToString() && boundPort == port.ToString())
                    return;
            }
            catch (IOException)
            {
                // PostgreSQL may still be creating or updating postmaster.pid on Windows.
            }
            await Task.Delay(50, timeout.Token);
        }
        throw new InvalidOperationException($"Private PostgreSQL startup failed (exit {server.ExitCode}).");
    }

    private string[] ReadPidFile()
    {
        using var file = new FileStream(Path.Combine(Data, "postmaster.pid"), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd().TrimEnd().Split('\n', StringSplitOptions.TrimEntries);
    }

    public async Task<TrackerDbContext> OpenAsync()
    {
        if (server is not { HasExited: false }) throw new InvalidOperationException("Private server not running.");
        RequireCleanEnvironment();
        var cs = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = port, Database = "postgres", Username = instance, Password = password,
            Pooling = false, Timeout = 5, CommandTimeout = 15, SslMode = SslMode.Disable
        };
        var db = new TrackerDbContext(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseNpgsql(cs.ConnectionString).AddInterceptors(new VerifyConnection(this)).Options);
        try
        {
            // Pin and verify each session before allowing EF to run migrations or any writes.
            await db.Database.OpenConnectionAsync();
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    // Verify independent journal connections as well as the original decision session.
    private sealed class VerifyConnection(DisposablePostgres cluster) : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
            throw new InvalidOperationException("Use the verified async PostgreSQL connection.");

        public override async Task ConnectionOpenedAsync(
            DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            RequireCleanEnvironment();
            await using var verify = connection.CreateCommand();
            verify.CommandText = """
                SELECT current_setting('data_directory'), current_setting('cluster_name'),
                       host(inet_server_addr()), inet_server_port(), current_user, current_database()
                """;
            await using var row = await verify.ExecuteReaderAsync(cancellationToken);
            if (!await row.ReadAsync(cancellationToken) ||
                !Path.GetFullPath(row.GetString(0)).Equals(cluster.Data, StringComparison.OrdinalIgnoreCase) ||
                row.GetString(1) != cluster.instance || row.GetString(2) != "127.0.0.1" || row.GetInt32(3) != cluster.port ||
                row.GetString(4) != cluster.instance || row.GetString(5) != "postgres" || cluster.server is not { HasExited: false })
                throw new InvalidOperationException("Refusing to use an unverified PostgreSQL instance.");
        }
    }

    private Process Start(string tool, params string[] arguments)
    {
        VerifyOwnership();
        var info = new ProcessStartInfo(Path.Combine(Bin, tool + ".exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = scratch.FullName
        };
        RejectPostgresVariables(info.Environment.Keys);
        info.Environment["TEMP"] = info.Environment["TMP"] = scratch.FullName;
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        // No redirected pipes: descendants cannot keep a drain pending after their parent exits.
        // Transfer ownership immediately; there is no fallible reader setup after launch.
        return Process.Start(info) ?? throw new InvalidOperationException($"Unable to start {tool}.");
    }

    private async Task RunAsync(string tool, params string[] arguments)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var process = Start(tool, arguments);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch
        {
            // A timed-out helper may have children. Preserve its scratch even if the parent exits.
            cleanupBlocked = true;
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            throw;
        }
        if (process.ExitCode != 0) throw new InvalidOperationException($"{tool} failed (exit {process.ExitCode}).");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopOwnedServerAsync();
        }
        finally
        {
            using var owned = server;
            if (!cleanupBlocked && owned is not { HasExited: false })
            {
                VerifyOwnership();
                scratch.Delete(recursive: true);
            }
        }
    }

    private async Task StopOwnedServerAsync()
    {
        if (server is { HasExited: false } owned)
        {
            try
            {
                VerifyOwnership();
                RequireLocalDirectory(Data);
                var pid = ReadPidFile().First();
                if (pid != owned.Id.ToString()) throw new InvalidOperationException("Refusing to signal an unowned server.");
                await RunAsync("pg_ctl", "stop", "-D", Data, "-m", "fast", "-w", "-t", "10");
            }
            finally
            {
                if (!owned.HasExited && !owned.WaitForExit(2000))
                {
                    cleanupBlocked = true;
                    owned.Kill(entireProcessTree: true);
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await owned.WaitForExitAsync(timeout.Token);
            }
        }
    }
}
