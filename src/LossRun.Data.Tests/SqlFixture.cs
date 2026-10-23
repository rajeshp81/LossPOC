using LossRun.DbDeploy;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace LossRun.Data.Tests;

/// <summary>Runs when a Docker engine is reachable (SQL Server 2022 container); skipped otherwise.</summary>
public sealed class DockerFactAttribute : FactAttribute
{
    public DockerFactAttribute()
    {
        if (!SqlFixture.DockerAvailable)
        {
            Skip = "Needs a Docker engine (Testcontainers SQL Server 2022).";
        }
    }
}

/// <summary>One SQL Server 2022 container per test run with the changelog deployed; each test class gets its own database.</summary>
public sealed class SqlFixture : IAsyncLifetime
{
    private MsSqlContainer? _container;

    public static bool DockerAvailable => Environment.GetEnvironmentVariable("DOCKER_HOST") is { Length: > 0 }
        || (OperatingSystem.IsWindows()
            ? Directory.GetFiles(@"\\.\pipe\").Any(p => p.EndsWith("docker_engine", StringComparison.Ordinal) || p.EndsWith("dockerDesktopLinuxEngine", StringComparison.Ordinal))
            : File.Exists("/var/run/docker.sock"));

    public static string Master => FindUp("db/master.xml");

    public async Task InitializeAsync()
    {
        if (!DockerAvailable)
        {
            return;
        }

        _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await _container.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>A fresh database with the changelog deployed (or empty when <paramref name="deploy"/> is false).</summary>
    public async Task<string> DatabaseAsync(string name, bool deploy = true)
    {
        var master = new SqlConnectionStringBuilder(_container!.GetConnectionString()) { InitialCatalog = "master", TrustServerCertificate = true };
        await using (var connection = new SqlConnection(master.ConnectionString))
        {
            await connection.OpenAsync();
            // Azure SQL Database defaults (snapshot isolation is required by sp_verify_database_ledger).
            await using var create = new SqlCommand(
                $"IF DB_ID(N'{name}') IS NULL CREATE DATABASE [{name}]; ALTER DATABASE [{name}] SET ALLOW_SNAPSHOT_ISOLATION ON; ALTER DATABASE [{name}] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;",
                connection);
            await create.ExecuteNonQueryAsync();
        }

        var connectionString = new SqlConnectionStringBuilder(master.ConnectionString) { InitialCatalog = name }.ConnectionString;
        if (deploy)
        {
            await new Deployer(connectionString, Changelog.Load(Master), Changelog.Properties(Master), _ => { }).DeployAsync();
        }

        return connectionString;
    }

    private static string FindUp(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, relative)))
            {
                return Path.Combine(dir.FullName, relative);
            }
        }

        throw new FileNotFoundException(relative);
    }
}

[CollectionDefinition("sql")]
public sealed class SqlCollection : ICollectionFixture<SqlFixture>;
