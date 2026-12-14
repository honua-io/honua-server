// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane.Security;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Hosting;
using Honua.Server.Tests.Hosting;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.ProductionMode;

// An installed server runs in Production, where a host with a database refuses to start until its
// key ring has a provider, and boots once one is configured.
[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.ContractTesting)]
public sealed class ProductionModeStartupTests
{
    private const string KeyRingProviderRefusal =
        "'Operations:SecretChannel:KeyRingProvider' must select AwsKms or VaultTransit.";

    private static readonly string[] InheritedKeysToRemove =
    [
        "HONUA_SKIP_MIGRATIONS",
        "HONUA_MIGRATE_ONLY",
        "HONUA_REGISTER_TEST_INFRASTRUCTURE",
        "HONUA_TEST_SCHEMA_HEADERS",
        "HONUA_DB_DEGRADED_START",
        "HONUA_DEV_AUTH",
        "HONUA_DEV_AUTH_ALLOW_BYPASS",
        "AWS_LAMBDA_FUNCTION_NAME",
        "Licensing__DevGrantEdition",
        "Operations__SecretChannel__KeyRingProvider",
    ];

    [IntegrationTest]
    public async Task Production_WithoutKeyRingProvider_RefusesToStart()
    {
        var start = RefusedBootRun.ProductionServer(
            "Host=127.0.0.1;Port=5432;Database=honua;Username=honua;Password=unused", InheritedKeysToRemove);
        start.Environment["HONUA_ADMIN_PASSWORD"] = WebAppFixture.ProductionAdminPassword;

        var run = await RefusedBootRun.RunAsync(start, TimeSpan.FromMinutes(4));

        run.Exited.Should().BeTrue("a refused boot must exit instead of serving. Output tail:{0}{1}", Environment.NewLine, run.Tail);
        run.ExitCode.Should().Be(StartupRefusal.ExitCode, run.Tail);
        run.Output.Should().Contain(KeyRingProviderRefusal);
        run.Output.Should().NotContain("Now listening on:");
    }

    [IntegrationTest]
    public async Task Production_WithTestKeyCustody_BootsOnThePersistedKeyRing()
    {
        var fixture = new WebAppFixture().UseProductionMode();
        try
        {
            await fixture.InitializeAsync();
            var services = fixture.Services;

            services.GetRequiredService<IHostEnvironment>().EnvironmentName.Should().Be(Environments.Production);
            services.GetRequiredService<IDataProtectionProvider>().Should().NotBeOfType<EphemeralDataProtectionProvider>();
            services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository
                .Should().BeOfType<PostgresDataProtectionKeyRepository>();
            var protector = services.GetRequiredService<IDataProtectionProvider>().CreateProtector(nameof(ProductionModeStartupTests));
            protector.Unprotect(protector.Protect("round trip")).Should().Be("round trip");
            (await CountKeyRingRowsAsync(fixture)).Should().BePositive("the key ring is stored in the system database");

            using var scope = services.CreateScope();
            var scoped = scope.ServiceProvider;
            scoped.GetRequiredService<IAuditLog>().GetType().Name.Should().Be("RequestTrackingAuditLog");
            scoped.GetRequiredService<ISqlFilterTranslator>().GetType().Name.Should().Be("PostgresSqlFilterTranslator");
            scoped.GetRequiredService<IAdminApiKeyStore>().Should().BeOfType<PostgresAdminApiKeyStore>();
            scoped.GetRequiredService<IMetadataV2GraphProvider>().GetType().Assembly.GetName().Name.Should().NotBe("Honua.TestKit");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<long> CountKeyRingRowsAsync(WebAppFixture fixture)
    {
        await using var command = fixture.Postgres.DataSource.CreateCommand("SELECT count(*) FROM honua.data_protection_keys");
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
