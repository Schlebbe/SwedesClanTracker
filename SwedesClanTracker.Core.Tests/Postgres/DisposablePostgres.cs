using System.Diagnostics;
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
    private readonly DirectoryInfo scratch;
    private readonly int port;
    private Process? server;
    private string Data => Path.Combine(scratch.FullName, "data");

    public DisposablePostgres()
    {
        if (!PostgresFactAttribute.Enabled) throw new InvalidOperationException("PostgreSQL tests are opt-in.");
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(Bin) ||
            new[] { "initdb.exe", "postgres.exe", "pg_ctl.exe" }.Any(tool => !File.Exists(Path.Combine(Bin, tool))))
            throw new InvalidOperationException("These tests require PostgreSQL 18 for Windows under Program Files.");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        scratch = Directory.CreateTempSubdirectory(instance);
    }

    public async Task StartAsync()
    {
        var pwfile = Path.Combine(scratch.FullName, "init-password");
        try
        {
            await File.WriteAllTextAsync(pwfile, password);
            await RunAsync("initdb", "-D", Data, "--no-locale", "-E", "UTF8", "-U", instance,
                "--auth=scram-sha-256", "--pwfile", pwfile);
        }
        finally
        {
            File.Delete(pwfile);
        }

        // Keep the actual server handle, not a service name or an externally supplied PID.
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
        var cs = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = port, Database = "postgres", Username = instance, Password = password,
            Pooling = false, Timeout = 5, CommandTimeout = 15, SslMode = SslMode.Disable
        };
        var db = new TrackerDbContext(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseNpgsql(cs.ConnectionString).Options);
        try
        {
            // Pin and verify each session before allowing EF to run migrations or any writes.
            await db.Database.OpenConnectionAsync();
            await using var verify = db.Database.GetDbConnection().CreateCommand();
            verify.CommandText = """
                SELECT current_setting('data_directory'), current_setting('cluster_name'),
                       host(inet_server_addr()), inet_server_port(), current_user, current_database()
                """;
            await using var row = await verify.ExecuteReaderAsync();
            if (!await row.ReadAsync() ||
                !Path.GetFullPath(row.GetString(0)).Equals(Data, StringComparison.OrdinalIgnoreCase) ||
                row.GetString(1) != instance || row.GetString(2) != "127.0.0.1" || row.GetInt32(3) != port ||
                row.GetString(4) != instance || row.GetString(5) != "postgres" || server.HasExited)
                throw new InvalidOperationException("Refusing to use an unverified PostgreSQL instance.");
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private Process Start(string tool, params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Bin, tool + ".exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = scratch.FullName, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("PG", StringComparison.OrdinalIgnoreCase)).ToList())
            info.Environment.Remove(key);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        var process = Process.Start(info) ?? throw new InvalidOperationException($"Unable to start {tool}.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private async Task RunAsync(string tool, params string[] arguments)
    {
        using var process = Start(tool, arguments);
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
        }
        catch (TimeoutException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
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
            scratch.Refresh();
            if (owned is { HasExited: false } ||
                scratch.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
                !scratch.Name.StartsWith(instance, StringComparison.Ordinal) || scratch.LinkTarget != null)
                throw new InvalidOperationException("Refusing to remove an unverified or active directory.");
            scratch.Delete(recursive: true);
        }
    }

    private async Task StopOwnedServerAsync()
    {
        if (server is { HasExited: false } owned)
        {
            try
            {
                var pid = ReadPidFile().First();
                if (pid != owned.Id.ToString()) throw new InvalidOperationException("Refusing to signal an unowned server.");
                await RunAsync("pg_ctl", "stop", "-D", Data, "-m", "fast", "-w", "-t", "10");
            }
            finally
            {
                if (!owned.HasExited && !owned.WaitForExit(2000)) owned.Kill(entireProcessTree: true);
                await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }
}
