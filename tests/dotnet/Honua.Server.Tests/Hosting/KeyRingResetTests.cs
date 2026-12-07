// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane.Security;
using Honua.Server.Hosting.KeyRingReset;
using Honua.Server.Hosting.MigrateOnly;
using Honua.Server.Startup;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Honua.Server.Tests.Hosting;

[Protocol(TestProtocols.Infrastructure)]
public sealed class KeyRingResetTests
{
    private const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=honua;Username=honua;Password=unused";

    [UnitTheory]
    [InlineData(null, nameof(KeyRingResetRequest.NotRequested))]
    [InlineData("", nameof(KeyRingResetRequest.NotRequested))]
    [InlineData("false", nameof(KeyRingResetRequest.NotRequested))]
    [InlineData("0", nameof(KeyRingResetRequest.NotRequested))]
    [InlineData("true", nameof(KeyRingResetRequest.Requested))]
    [InlineData(" True ", nameof(KeyRingResetRequest.Requested))]
    [InlineData("1", nameof(KeyRingResetRequest.Requested))]
    [InlineData("yes", nameof(KeyRingResetRequest.Invalid))]
    public void Resolve_ReadsSwitchOnlyWhenExplicitlySet(string? value, string expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [KeyRingResetMode.SwitchKey] = value })
            .Build();

        KeyRingResetMode.Resolve(configuration).Should().Be(Enum.Parse<KeyRingResetRequest>(expected));
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("reset-operation-key-ring")]
    public async Task RunAsync_WithoutExactConfirmation_RefusesBeforeTouchingDatabase(string? confirmValue)
    {
        var (exitCode, summary) = await RunAsync(Configuration(
            ("ConnectionStrings:DefaultConnection", UnreachableDatabase),
            (KeyRingResetMode.ConfirmKey, confirmValue)));

        exitCode.Should().Be(KeyRingResetOutcome.Refused.ExitCode);
        summary.GetProperty("status").GetString().Should().Be("refused");
        summary.GetProperty("message").GetString().Should().Contain(KeyRingResetMode.ExpectedConfirmation);
        summary.GetProperty("reentryChecklist").GetArrayLength().Should().Be(0);
    }

    [UnitTest]
    public async Task RunAsync_InsideAwsLambda_RefusesBeforeTouchingDatabase()
    {
        var (exitCode, summary) = await RunAsync(
            Configuration(
                ("ConnectionStrings:DefaultConnection", UnreachableDatabase),
                (KeyRingResetMode.ConfirmKey, KeyRingResetMode.ExpectedConfirmation)),
            new RunOptions { Environment = name => name == MigrateOnlyMode.AwsLambdaRuntimeApiKey ? "127.0.0.1:9001" : null });

        exitCode.Should().Be(KeyRingResetOutcome.Refused.ExitCode);
        summary.GetProperty("message").GetString().Should().Contain("AWS Lambda");
    }

    [UnitTest]
    public async Task RunAsync_WhenReplacementWrappingKeyFailsVerification_RefusesBeforeModifyingDatabase()
    {
        var (exitCode, summary) = await RunAsync(
            Configuration(
                ("ConnectionStrings:DefaultConnection", UnreachableDatabase),
                (KeyRingResetMode.ConfirmKey, KeyRingResetMode.ExpectedConfirmation),
                ("Operations:SecretChannel:KeyRingProvider", "AwsKms"),
                ("Operations:SecretChannel:AwsKmsKeyArn", "arn:aws:kms:us-west-2:123456789012:key/11111111-1111-4111-8111-111111111111"),
                ("Operations:SecretChannel:AwsKmsConnectionKeyArn", "arn:aws:kms:us-west-2:123456789012:key/22222222-2222-4222-8222-222222222222")),
            new RunOptions
            {
                Requirement = ManagedKeyRequirement.ManagedOnly,
                VerifyReplacementKey = (_, _) => throw new InvalidOperationException("KMS access denied.")
            });

        exitCode.Should().Be(KeyRingResetOutcome.Refused.ExitCode);
        summary.GetProperty("status").GetString().Should().Be("refused");
        summary.GetProperty("message").GetString().Should().Contain("KMS access denied.");
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task RunAsync_WithConfirmation_DiscardsProtectedRingRecordsAuditsAndListsReentryChecklist()
    {
        await using var fixture = new WebAppFixture();
        await fixture.InitializeAsync();

        var schema = $"key_ring_reset_{Guid.NewGuid():N}";
        await CreateIsolatedResetSchemaAsync(fixture.Postgres.DataSource, schema);
        try
        {
            await SeedProtectedRowsAsync(fixture.Postgres.DataSource, schema);

            var (exitCode, summary) = await RunAsync(
                Configuration(
                    ("ConnectionStrings:DefaultConnection", fixture.Postgres.ConnectionString),
                    ("Database:Schema", schema),
                    (KeyRingResetMode.ConfirmKey, KeyRingResetMode.ExpectedConfirmation),
                    (KeyRingResetMode.ActorKey, "ops-recovery-lead"),
                    (KeyRingResetMode.ReasonKey, "Lost wrapping key drill")));

            AssertResetSucceeded(exitCode, summary);
            await AssertAuditAndEmptyReferencesAsync(fixture.Postgres.DataSource, schema);
        }
        finally
        {
            await using var connection = await fixture.Postgres.GetConnectionAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static void AssertResetSucceeded(int exitCode, JsonElement summary)
    {
        exitCode.Should().Be(KeyRingResetOutcome.Completed.ExitCode);
        summary.GetProperty("status").GetString().Should().Be("completed");
        summary.GetProperty("actor").GetString().Should().Be("ops-recovery-lead");
        var discarded = summary.GetProperty("discardedRows");
        discarded.GetProperty("data_protection_keys").GetInt64().Should().Be(1);
        discarded.GetProperty("operation_secrets").GetInt64().Should().Be(1);
        discarded.GetProperty("configuration_documents").GetInt64().Should().Be(1);
        discarded.GetProperty("security_tokens").GetInt64().Should().Be(1);

        var checklist = summary.GetProperty("reentryChecklist")
            .EnumerateArray()
            .Select(static entry => entry.GetString())
            .ToArray();
        checklist.Should().Contain(item => item != null && item.Contains("OIDC", StringComparison.Ordinal));
        checklist.Should().Contain(item => item != null && item.Contains("revocations", StringComparison.OrdinalIgnoreCase));
        checklist.Should().Contain(item => item != null && item.Contains("Saved connection", StringComparison.Ordinal));
        summary.GetProperty("auditId").GetString().Should().NotBeNullOrWhiteSpace();
    }

    private static async Task AssertAuditAndEmptyReferencesAsync(NpgsqlDataSource dataSource, string schema)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using (var auditCheck = new NpgsqlCommand(
            $"SELECT action, actor, outcome FROM {schema}.audit_log WHERE action = 'key_ring.reset' ORDER BY audit_id DESC LIMIT 1",
            connection))
        await using (var reader = await auditCheck.ExecuteReaderAsync())
        {
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetString(0).Should().Be("key_ring.reset");
            reader.GetString(1).Should().Be("ops-recovery-lead");
            reader.GetString(2).Should().Be("Success");
        }

        var remaining = await ManagedSecretKeyReferences.ReadAsync(
            dataSource,
            new Honua.ControlPlane.JobStoreDatabase(dataSource, schema),
            CancellationToken.None);
        remaining.KeyIds.Should().BeEmpty();
        remaining.HasExecutionJobs.Should().BeFalse();
    }

    private static async Task CreateIsolatedResetSchemaAsync(NpgsqlDataSource dataSource, string schema)
    {
        string[] tables =
        [
            "data_protection_keys",
            "operation_secrets",
            "configuration_documents",
            "configuration_document_revisions",
            "security_tokens",
            "execution_jobs",
            "workflow_definitions",
            "workflow_runs",
            "operation_proposals",
            "audit_log"
        ];
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var createSchema = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection);
        await createSchema.ExecuteNonQueryAsync();
        foreach (var table in tables)
        {
            await using var copy = new NpgsqlCommand(
                $"CREATE TABLE {schema}.{table} (LIKE honua.{table} INCLUDING ALL)", connection);
            await copy.ExecuteNonQueryAsync();
        }
    }

    private static async Task SeedProtectedRowsAsync(NpgsqlDataSource dataSource, string schema)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO {schema}.data_protection_keys (friendly_name, element)
            VALUES ('lost-key', '<key id="11111111-1111-1111-1111-111111111111" version="1" />');
            INSERT INTO {schema}.operation_secrets
                (reference_id, operation_instance_id, operation_id, principal_id, tenant_id, name, protected_value, expires_at)
            VALUES
                ('opsecret-lost-1', 'inst-1', 'op-1', 'principal-1', '', 'token', 'CfDJ8-lost-ciphertext', now() + interval '1 hour');
            INSERT INTO {schema}.configuration_documents (kind, key, payload, revision)
            VALUES ('oidc-provider', 'default', E'\\x09f0c9f011111111111111111111111111111111', 1)
            ON CONFLICT (kind, key) DO UPDATE SET payload = EXCLUDED.payload;
            INSERT INTO {schema}.security_tokens (kind, token_hash, payload, expires_at)
            VALUES ('PortalSession', decode(repeat('ab', 32), 'hex'), E'\\x09f0c9f011111111111111111111111111111111', now() + interval '1 hour')
            ON CONFLICT (kind, token_hash) DO UPDATE SET payload = EXCLUDED.payload;
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private static IConfiguration Configuration(params (string Key, string? Value)[] entries)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [KeyRingResetMode.SwitchKey] = "true",
            ["DataSource:Provider"] = "postgis"
        };
        foreach (var (key, value) in entries)
        {
            values[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private sealed class RunOptions
    {
        public Func<string, string?>? Environment { get; init; }

        public ManagedKeyRequirement Requirement { get; init; } = ManagedKeyRequirement.AllowEphemeral;

        public Func<ManagedKeyProviderSettings, CancellationToken, Task>? VerifyReplacementKey { get; init; }
    }

    private static async Task<(int ExitCode, JsonElement Summary)> RunAsync(
        IConfiguration configuration,
        RunOptions? options = null)
    {
        var effective = options ?? new RunOptions();
        using var output = new StringWriter();
        var context = new KeyRingResetCommand.Context(configuration)
        {
            GetEnvironmentVariable = effective.Environment ?? (_ => null),
            KeyRequirement = effective.Requirement,
            VerifyReplacementKeyAsync = effective.VerifyReplacementKey
        };
        var exitCode = await KeyRingResetCommand.RunAsync(context, output);
        using var document = JsonDocument.Parse(output.ToString());
        return (exitCode, document.RootElement.Clone());
    }
}
