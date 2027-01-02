// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.HealthCheck;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class ConfigurationDocumentRevisionTests
{
    [IntegrationTheory]
    [InlineData("key = key")]
    [InlineData("payload = payload")]
    [InlineData("revision = revision + 1")]
    public async Task FindAsync_AfterAnUpdateThatLeavesThePayloadAlone_ReadsTheSameRevision(string assignment)
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var policy = await new PostgresRateLimitPolicyStore(documents).CreatePolicyAsync(Policy(10));
        var before = (await documents.FindAsync(RateCollection(), Key(policy), default))!;

        await harness.ExecuteAsync($"UPDATE {harness.Table("configuration_documents")} SET {assignment}");

        (await documents.FindAsync(RateCollection(), Key(policy), default)).Should().BeEquivalentTo(before);
    }

    [IntegrationTest]
    public async Task FindAsync_PayloadCannotBeDecrypted_NamesTheDocumentAndADeletedPolicyCanBeSavedAgain()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var store = new PostgresRateLimitPolicyStore(documents);
        var policy = await store.CreatePolicyAsync(Policy(10));
        var key = Key(policy);
        await harness.ExecuteAsync($"UPDATE {harness.Table("configuration_documents")} SET payload = '\\x00'");

        var unreadable = await Assert.ThrowsAsync<CryptographicException>(() => documents.FindAsync(RateCollection(), key, default));

        unreadable.Message.Should().Contain($"{RateKind}/{key} at revision 2").And.Contain("delete the setting and save it again");
        (await store.DeletePolicyAsync(policy.PolicyId)).Should().BeTrue();
        (await documents.WriteAsync(RateCollection(), new(key, 0, policy), default)).Should().BeTrue();
        (await documents.FindAsync(RateCollection(), key, default))!.Value.RequestsPerWindow.Should().Be(10);
    }

    [IntegrationTest]
    public async Task RefreshAsync_OneUnreadableIdentityProvider_KeepsTheOthersUntilItIsDeleted()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateOidcStore();
        await store.CreateProviderAsync(IdentityProvider("Readable"));
        var broken = await store.CreateProviderAsync(IdentityProvider("Broken"));
        await harness.ExecuteAsync(
            $"UPDATE {harness.Table("configuration_documents")} SET payload = '\\x00' WHERE key = @key",
            new NpgsqlParameter("key", broken.ProviderId.ToString("D")));
        var registry = new OidcRuntimeProviderRegistry();
        using var refresh = new ConfigurationRuntimeRefresh(harness.CreateConfigurationDocuments(), registry);

        await refresh.RefreshAsync(default);

        var catalog = OidcProviderCatalog.Read(new OidcAuthenticationOptions(), registry);
        catalog.Providers.Should().ContainSingle().Which.DisplayName.Should().Be("Readable");
        catalog.UnreadableCount.Should().Be(1, "the lost provider still counts as configured");
        await Assert.ThrowsAsync<CryptographicException>(() => store.ListProvidersAsync());
        (await store.DeleteProviderAsync(broken.ProviderId)).Should().BeTrue();
        (await store.ListProvidersAsync()).Should().ContainSingle();
        await refresh.RefreshAsync(default);
        OidcProviderCatalog.Read(new OidcAuthenticationOptions(), registry).UnreadableCount.Should().Be(0);
    }

    [IntegrationTest]
    public async Task ManagedKeyRingStartup_DamagedPayloadHeader_IsReportedUntilTheDocumentedRepair()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var policies = new PostgresRateLimitPolicyStore(documents);
        await policies.CreatePolicyAsync(Policy(10, name: "Readable"));
        var broken = await policies.CreatePolicyAsync(Policy(20, name: "Broken"));
        await harness.ExecuteAsync(
            $"UPDATE {harness.Table("configuration_documents")} SET payload = '\\x00' WHERE key = @key",
            new NpgsqlParameter("key", Key(broken)));
        var damaged = await ManagedSecretKeyReferences.ReadAsync(harness.DataSource, harness.Database, default);
        damaged.DamagedSettings.Should().Contain(new DamagedSetting(SavedSettingCopy.Current, RateKind, Key(broken)));

        foreach (var table in new[] { "configuration_documents", "configuration_document_revisions" })
        {
            await harness.ExecuteAsync($"""
                DELETE FROM {harness.Table(table)}
                WHERE length(payload) < 20 OR substring(payload from 1 for 4) <> '\x09f0c9f0'
                """);
        }

        var repaired = await ManagedSecretKeyReferences.ReadAsync(harness.DataSource, harness.Database, default);
        repaired.KeyIds.Should().NotBeEmpty();
        repaired.DamagedSettings.Should().BeEmpty();
        (await policies.ListPoliciesAsync()).Should().ContainSingle().Which.Name.Should().Be("Readable");
    }

    [IntegrationTest]
    public async Task SavedSettingsHealthCheck_UnreadablePolicy_IsDegradedAndNamesItUntilItIsDeleted()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateRateStore();
        await store.CreatePolicyAsync(Policy(10, name: "Readable"));
        var broken = await store.CreatePolicyAsync(Policy(20, name: "Broken"));
        await harness.ExecuteAsync(
            $"UPDATE {harness.Table("configuration_documents")} SET payload = '\\x00' WHERE key = @key",
            new NpgsqlParameter("key", Key(broken)));

        var degraded = await CheckSavedSettingsAsync(harness);
        await store.DeletePolicyAsync(broken.PolicyId);
        var repaired = await CheckSavedSettingsAsync(harness);

        degraded.Status.Should().Be(HealthStatus.Degraded);
        degraded.Data[SavedSettingsHealthCheck.UnreadableDataKey].Should().Be($"{RateKind}/{Key(broken)}");
        repaired.Status.Should().Be(HealthStatus.Healthy);
    }

    [IntegrationTest]
    public async Task SavedSettingsHealthCheck_ReportsAnyKindAndShortensALongList()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.ExecuteAsync($"""
            INSERT INTO {harness.Table("configuration_documents")} (kind, key, payload, revision)
            SELECT 'embed-key', 'key-' || lpad(number::text, 2, '0'), '\x00', 1 FROM generate_series(1, 21) AS number
            """);

        var degraded = await CheckSavedSettingsAsync(harness);

        degraded.Data[SavedSettingsHealthCheck.UnreadableDataKey].Should().BeOfType<string>()
            .Which.Should().StartWith("embed-key/key-01, ").And.EndWith("embed-key/key-20 and 1 more");
    }

    [IntegrationTest]
    public async Task Save_OverAnUnreadableSetting_ReplacesIt()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        using var refresh = new ConfigurationRuntimeRefresh(documents, new OidcRuntimeProviderRegistry());
        var cors = new PostgresRuntimeCorsSettingsStore(documents, refresh);
        var authority = new PostgresAgentAuthorityStore(documents);
        var origins = new RuntimeCorsSettings { AllowedOrigins = ["https://example.com"], AllowCredentials = false, PreflightMaxAgeMinutes = 0 };
        var ceiling = new AgentAuthorityCeiling
        {
            TenantId = "tenant",
            PrincipalId = "agent",
            AllowedOperationIds = ["service.publish"],
            MaximumBlastRadius = OperationBlastRadiusClass.ServiceScope,
            MaximumSideEffect = OperationSideEffectClass.CreatesMetadata
        };
        await cors.SaveAsync(origins);
        await authority.SetAsync(ceiling);
        await harness.ExecuteAsync($"UPDATE {harness.Table("configuration_documents")} SET payload = '\\x00'");

        await cors.SaveAsync(origins);
        await authority.SetAsync(ceiling);

        (await cors.GetAsync())!.AllowedOrigins.Should().Equal("https://example.com");
        (await authority.GetAsync("tenant", "agent")).Should().BeEquivalentTo(ceiling);
    }

    private static async Task<HealthCheckResult> CheckSavedSettingsAsync(ControlPlaneStateHarness harness)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(harness.DataSource)
            .AddSingleton(harness.CreateConfigurationDocuments())
            .BuildServiceProvider();
        var check = new SavedSettingsHealthCheck(services);
        var registration = new HealthCheckRegistration(SavedSettingsHealthCheck.CheckName, check, HealthStatus.Degraded, null);
        return await check.CheckHealthAsync(new HealthCheckContext { Registration = registration });
    }

    private static OidcProviderConfiguration IdentityProvider(string name) => new()
    {
        Name = name,
        ProviderType = "Generic",
        Authority = "https://127.0.0.1",
        ClientId = "client",
        Enabled = true
    };
}
