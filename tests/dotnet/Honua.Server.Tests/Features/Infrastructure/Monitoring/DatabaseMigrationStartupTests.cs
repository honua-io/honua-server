// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class DatabaseMigrationStartupTests
{
    [Theory]
    [Trait("Tier", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public void Startup_WithNewerUnqualifiedSchema_RefusesWithTypedError(bool skipMigrations)
    {
        using var baseFactory = new TestWebApplicationFactory();
        var refusal = new DatabaseSchemaCompatibilityException(["Honua.Server.Migrations.999_Contract.sql"]);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HONUA_SKIP_MIGRATIONS"] = skipMigrations.ToString(),
                ["Database:StartupResilience:DegradedStartEnabled"] = "true"
            }));
            builder.ConfigureTestServices(services =>
            {
                var runner = Substitute.For<IDatabaseMigrationRunner>();
                runner.RunMigrationsAsync(Arg.Any<string>(), Arg.Any<System.Reflection.Assembly>(), Arg.Any<CancellationToken>())
                    .Returns(DatabaseMigrationResult.Failed(refusal, refusal.Message));
                var guard = Substitute.For<IDatabaseSchemaGuard>();
                guard.VerifyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromException(refusal));
                services.RemoveAll<IDatabaseMigrationRunner>();
                services.RemoveAll<IDatabaseSchemaGuard>();
                services.AddSingleton(runner);
                services.AddSingleton(guard);
            });
        });

        var start = () => factory.CreateClient();
        start.Should().Throw<DatabaseSchemaCompatibilityException>()
            .Which.UnknownMigrations.Should().Equal("Honua.Server.Migrations.999_Contract.sql");
    }

    private const string TestEncryptionMasterKey =
        "test-master-key-that-is-at-least-32-characters-long-for-security";
    private const string TestEncryptionSalt =
        "dGVzdC1zYWx0LWZvci1lbmNyeXB0aW9uLXRlc3RpbmctcHVycG9zZXM=";

    [Fact]
    public async Task Startup_WithConnectionStringButNoMigrationRunner_SkipsMigrationsInsteadOfCrashing()
    {
        await using var baseFactory = new TestWebApplicationFactory();

        // Reproduce the published-container scenario on top of the standard test host: a
        // connection string is present (the base factory configures one) and migrations are
        // NOT skipped by configuration, but no provider registered an IDatabaseMigrationRunner.
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            // Added last, so this wins over the base HONUA_SKIP_MIGRATIONS=true: we want the
            // runner-resolution path to execute rather than short-circuit on the skip guard.
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["HONUA_SKIP_MIGRATIONS"] = "false"
                }));

            // Drop the base factory's stub runner so the active "provider" registers none,
            // exactly as the Test-environment server image does.
            builder.ConfigureTestServices(services => services.RemoveAll<IDatabaseMigrationRunner>());
        });

        // Creating the first client builds the host and runs startup migrations.
        // Without an IDatabaseMigrationRunner, startup skips migrations and remains ready.
        using var client = factory.CreateClient();

        var migrationState = factory.Services.GetRequiredService<MigrationState>();
        migrationState.Status.Should().Be(MigrationLifecycleStatus.Skipped);
        migrationState.IsReady.Should().BeTrue();
        migrationState.StatusMessage.Should().Contain("migration runner");
    }

    [Fact]
    public void Startup_WithPostgresProductionCompositionButSchemaGuardAbsent_FailsClosed()
    {
        using var baseFactory = new TestWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            // Opt the Test environment into the same provider composition used by production.
            // UseSetting is required because Program reads these values before ordinary app-
            // configuration callbacks run.
            builder.UseSetting("HONUA_REGISTER_TEST_INFRASTRUCTURE", "true");
            builder.UseSetting("DataSource:Provider", "postgres");
            builder.UseSetting("HONUA_SKIP_MIGRATIONS", "true");
            builder.UseSetting("Security:ConnectionEncryption:MasterKey", TestEncryptionMasterKey);
            builder.UseSetting("Security:ConnectionEncryption:Salt", TestEncryptionSalt);

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDatabaseSchemaGuard>();
                services.RemoveAll<PostgresCoreSchemaGuard>();
            });
        });

        // Host construction must fail before preflight/database access. If this succeeds, a
        // production registration can once again instantiate core stores without the guard.
        var act = () => factory.CreateClient();

        act.Should()
            .Throw<InvalidOperationException>()
            .Where(exception => exception.ToString().Contains(
                nameof(IDatabaseSchemaGuard),
                StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Tier", "Integration")]
    public void Startup_PublicPlaneWithSkipMigrationsFalse_StillSkipsMigrationsAndRunsSchemaGuard()
    {
        using var baseFactory = new TestWebApplicationFactory();
        var guard = Substitute.For<IDatabaseSchemaGuard>();
        guard.VerifyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var runner = Substitute.For<IDatabaseMigrationRunner>();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Server:SurfacePlane", "Public");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HONUA_SKIP_MIGRATIONS"] = "false"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDatabaseMigrationRunner>();
                services.RemoveAll<IDatabaseSchemaGuard>();
                services.AddSingleton(runner);
                services.AddSingleton(guard);
            });
        });

        using var client = factory.CreateClient();

        var migrationState = factory.Services.GetRequiredService<MigrationState>();
        migrationState.Status.Should().Be(MigrationLifecycleStatus.Skipped);
        guard.Received(1).VerifyAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        runner.DidNotReceive().RunMigrationsAsync(
            Arg.Any<string>(),
            Arg.Any<System.Reflection.Assembly>(),
            Arg.Any<CancellationToken>());
    }
}
