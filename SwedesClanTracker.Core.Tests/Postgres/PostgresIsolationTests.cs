namespace SwedesClanTracker.Core.Tests.Postgres;

public class PostgresIsolationTests
{
    [Theory]
    [InlineData(@"\\server\share\scratch")]
    [InlineData(@"\\?\C:\scratch")]
    [InlineData(@"C:relative")]
    [InlineData(@"..\scratch")]
    public void Scratch_guard_rejects_non_local_or_relative_paths_before_IO(string path)
    {
        Assert.Throws<InvalidOperationException>(() => DisposablePostgres.RequireLocalDirectory(path));
    }

    [Fact]
    public void Ambient_PostgreSQL_settings_are_rejected_by_name_including_driver_only_options()
    {
        DisposablePostgres.RejectPostgresVariables(["SCT_TEST_POSTGRES", "TEMP"]);
        Assert.Throws<InvalidOperationException>(() => DisposablePostgres.RejectPostgresVariables(["PGOPTIONS"]));
        Assert.Throws<InvalidOperationException>(() => DisposablePostgres.RejectPostgresVariables(["Path", "pgpassfile"]));
    }
}
