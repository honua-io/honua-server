// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Server.Hosting;
using Honua.Server.Startup;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Honua.Server.Tests.Hosting;

[Protocol(TestProtocols.Infrastructure)]
public sealed class GatedBootExitTests
{
    private const string PostgisImage = PostgresFixture.DefaultImage;
    private const string TestRunIdEnv = "HONUA_TEST_RUN_ID";

    private const string SeededJournalScript = "Honua.Server.Migrations.002_CreateAttachmentsTable.sql";

    private static readonly string UpgradeFloorScript = ServerCoreSchemaMigrations.Manifest.UpgradeFloor!.Migration;

    private const string PendingContractScript = "038_DropV1MetadataGraphTables";

    private static readonly string[] InheritedKeysToRemove =
    [
        "HONUA_APPROVE_CONTRACT_MIGRATIONS",
        "HONUA_SKIP_MIGRATIONS",
        "Operations__SecretChannel__KeyRingProvider",
        "Database__MigrationSafety__ContractApplyPolicy",
        "Database__MigrationSafety__Enforce",
        "HONUA_REGISTER_TEST_INFRASTRUCTURE",
        "HONUA_TEST_SCHEMA_HEADERS",
        "HONUA_DB_DEGRADED_START"
    ];

    private static readonly string[] RequiredRuntimeFiles =
    [
        "Honua.Server.dll",
        "Honua.Server.runtimeconfig.json",
        "Honua.Server.deps.json",
        "appsettings.json"
    ];

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task RefusedContractMigration_ExitsWithRefusalCodeAndWritesNoCrashDump()
    {
        var serverAssembly = LocateServerAssembly(AppContext.BaseDirectory);

        await using var container = new PostgreSqlBuilder()
            .WithImage(PostgisImage)
            .WithDatabase("honua_gated_boot")
            .WithUsername("postgres")
            .WithPassword("gated_boot_password")
            .WithLabel("honua.test.owner", "honua-server")
            .WithLabel("honua.test.run_id", Environment.GetEnvironmentVariable(TestRunIdEnv) ?? "manual")
            .Build();

        await container.StartAsync();

        var connectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Timeout = 60,
            CommandTimeout = 120
        }.ConnectionString;

        await SeedExistingDatabaseAsync(connectionString);

        await using var kms = await TestAwsKmsContainer.StartForHostAsync();
        var (run, dumpsCreated) = await RunWithTempDumpDirectoryAsync(serverAssembly, connectionString, kms);
        AssertRefused(run, dumpsCreated);
        await AssertMigrationJournalUnchangedAsync(connectionString);
    }

    private static async Task<(RefusedBootRun Run, string[] DumpsCreated)> RunWithTempDumpDirectoryAsync(
        string serverAssembly,
        string connectionString,
        TestAwsKmsContainer kms)
    {
        var serverDirectory = Path.GetDirectoryName(serverAssembly)!;
        var dumpDirectory = Path.Join(Path.GetTempPath(), "honua-gated-boot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dumpDirectory);
        try
        {
            var dumpPath = Path.Join(dumpDirectory, "gated-boot.dmp");
            var dumpsBefore = SnapshotCrashDumps(serverDirectory, dumpDirectory);
            var start = CreateProcessStart(serverAssembly, connectionString, dumpPath);
            RefusedBootRun.ConfigureManagedKeys(start, kms);
            var run = await RefusedBootRun.RunAsync(start, TimeSpan.FromMinutes(4));
            var dumpsCreated = SnapshotCrashDumps(serverDirectory, dumpDirectory)
                .Where(path => !dumpsBefore.Contains(path))
                .ToArray();
            return (run, dumpsCreated);
        }
        finally
        {
            if (Directory.Exists(dumpDirectory))
            {
                Directory.Delete(dumpDirectory, recursive: true);
            }
        }
    }

    private static ProcessStartInfo CreateProcessStart(string serverAssembly, string connectionString, string dumpPath)
    {
        var start = new ProcessStartInfo
        {
            FileName = "bash",
            WorkingDirectory = Path.GetDirectoryName(serverAssembly)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("ulimit -c unlimited; exec \"$@\"");
        start.ArgumentList.Add("bash");
        start.ArgumentList.Add("dotnet");
        start.ArgumentList.Add(serverAssembly);

        // The approval token and the skip switch stay unset. Inherited values would bypass the gate.
        foreach (var key in InheritedKeysToRemove)
        {
            start.Environment.Remove(key);
        }

        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment["ConnectionStrings__DefaultConnection"] = connectionString;
        start.Environment["DataSource__Provider"] = "postgis";
        start.Environment["HONUA_ADMIN_PASSWORD"] = "GatedBoot-Refusal-1a";
        RefusedBootRun.UseLastingLocalStorage(start);
        start.Environment["DOTNET_DbgEnableMiniDump"] = "1";
        start.Environment["DOTNET_DbgMiniDumpName"] = dumpPath;
        start.Environment["COMPlus_DbgEnableMiniDump"] = "1";
        start.Environment["COMPlus_DbgMiniDumpName"] = dumpPath;

        return start;
    }

    private static void AssertRefused(RefusedBootRun run, string[] dumpsCreated)
    {
        run.Exited.Should().BeTrue(
            "a refused boot must exit instead of serving. Output tail:{0}{1}",
            Environment.NewLine,
            run.Tail);
        run.ExitCode.Should().Be(
            GatedBootShutdown.RefusalExitCode,
            "the gate refusal must exit {0}, not abort or signal (observed {1}; dumps: {2}). Output tail:{3}{4}",
            GatedBootShutdown.RefusalExitCode,
            run.ExitCode,
            dumpsCreated.Length == 0 ? "none" : string.Join(", ", dumpsCreated),
            Environment.NewLine,
            run.Tail);
        run.Output.Should().Contain(GatedBootShutdown.ContractGateRefusalPrefix);
        run.Output.Should().Contain(PendingContractScript);
        run.Output.Should().NotContain("Now listening on:", "a refused boot must never start serving");
        run.Output.Should().NotContain("Unhandled exception", "the gate refusal must be handled by the entry point");
        dumpsCreated.Should().BeEmpty(
            "refused boot must not write a crash dump. Output tail:{0}{1}",
            Environment.NewLine,
            run.Tail);
    }

    private static async Task SeedExistingDatabaseAsync(string connectionString)
    {
        await using var migration = typeof(Program).Assembly.GetManifestResourceStream(SeededJournalScript)
            ?? throw new InvalidOperationException($"The fixture migration {SeededJournalScript} was not embedded.");
        using var migrationReader = new StreamReader(migration);
        var attachmentDdl = await migrationReader.ReadToEndAsync();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"""
            CREATE EXTENSION IF NOT EXISTS postgis;
            CREATE SCHEMA IF NOT EXISTS honua;
            {attachmentDdl}
            CREATE TABLE public.schema_versions (
                schemaversionsid serial NOT NULL,
                scriptname character varying(255) NOT NULL,
                applied timestamp without time zone NOT NULL,
                CONSTRAINT schemaversions_pk PRIMARY KEY (schemaversionsid)
            );
            INSERT INTO public.schema_versions (scriptname, applied)
            VALUES (@script, NOW()), (@upgradeFloor, NOW());
            """,
            connection);
        command.Parameters.AddWithValue("script", SeededJournalScript);
        command.Parameters.AddWithValue("upgradeFloor", UpgradeFloorScript);
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertMigrationJournalUnchangedAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT scriptname FROM public.schema_versions ORDER BY schemaversionsid;",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        var scripts = new List<string>();
        while (await reader.ReadAsync())
        {
            scripts.Add(reader.GetString(0));
        }

        scripts.Should().Equal([SeededJournalScript, UpgradeFloorScript],
            because: "a refused migration batch must leave the existing database journal unchanged");
    }

    [UnitTheory]
    [InlineData("Honua.Server.dll")]
    [InlineData("Honua.Server.runtimeconfig.json")]
    [InlineData("Honua.Server.deps.json")]
    [InlineData("appsettings.json")]
    public void LocateServerAssembly_IncompleteRuntime_DiagnosesMissingFile(string missingFile)
    {
        var runtimeDirectory = Path.Join(Path.GetTempPath(), "honua-boot-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runtimeDirectory);
        try
        {
            foreach (var file in RequiredRuntimeFiles.Where(file => file != missingFile))
            {
                File.WriteAllText(Path.Join(runtimeDirectory, file), "{}");
            }

            Action locate = () => LocateServerAssembly(runtimeDirectory);
            locate.Should().Throw<InvalidOperationException>()
                .WithMessage($"Incomplete server runtime in test output '{runtimeDirectory}': missing '{missingFile}'.");
        }
        finally
        {
            Directory.Delete(runtimeDirectory, recursive: true);
        }
    }

    private static string LocateServerAssembly(string runtimeDirectory)
    {
        // The cached test payload contains the complete server runtime; source bin is not restored.
        foreach (var file in RequiredRuntimeFiles)
        {
            if (!File.Exists(Path.Join(runtimeDirectory, file)))
            {
                throw new InvalidOperationException(
                    $"Incomplete server runtime in test output '{runtimeDirectory}': missing '{file}'.");
            }
        }

        return Path.Join(runtimeDirectory, "Honua.Server.dll");
    }

    private static HashSet<string> SnapshotCrashDumps(params string[] directories)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            foreach (var path in Directory.EnumerateFiles(directory))
            {
                var name = Path.GetFileName(path);
                if (name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("core", StringComparison.Ordinal))
                {
                    found.Add(path);
                }
            }
        }

        return found;
    }
}
