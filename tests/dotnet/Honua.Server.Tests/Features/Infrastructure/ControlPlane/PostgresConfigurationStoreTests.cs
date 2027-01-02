// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.Server.Tests.Infrastructure.Authentication;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Identity.Domain;

using Honua.Core.Features.RateLimiting.Domain;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresConfigurationStoreTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    [IntegrationTest]
    public async Task CreateProviderIfBelowLimitAsync_ConcurrentTasks_AdmitsOnlyOneProvider()
    {
        await using var harness = await CreateHarnessAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            CreateOidcStore(harness).CreateProviderIfBelowLimitAsync(Provider(true), 1)));

        results.Count(result => result is not null).Should().Be(1);
        (await CreateOidcStore(harness).ListProvidersAsync()).Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task ListProvidersAsync_UnreadableProvider_RefusesPartialConfigurationAndPreservesRow()
    {
        await using var harness = await CreateHarnessAsync();
        var foreign = new PostgresOidcProviderStore(harness.CreateConfigurationDocuments(
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        await foreign.CreateProviderAsync(Provider(true));
        var store = CreateOidcStore(harness);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => store.ListProvidersAsync());
        (await foreign.ListProvidersAsync()).Should().ContainSingle();

        await Assert.ThrowsAnyAsync<CryptographicException>(() => store.CreateProviderIfBelowLimitAsync(Provider(true), 1));
        (await harness.ScalarAsync<long>($"SELECT count(*) FROM {harness.Table("configuration_documents")} WHERE kind = 'oidc-provider'"))
            .Should().Be(1);
    }

    [IntegrationTest]
    public async Task CreateProviderIfBelowLimitAsync_HigherLimit_AdmitsAdditionalProvider()
    {
        await using var harness = await CreateHarnessAsync();
        var store = CreateOidcStore(harness);
        await store.CreateProviderAsync(Provider(true));

        (await store.CreateProviderIfBelowLimitAsync(Provider(true), 2)).Should().NotBeNull();
        (await store.CreateProviderIfBelowLimitAsync(Provider(true), 2)).Should().BeNull();
        (await store.ListProvidersAsync()).Should().HaveCount(2);
    }

    [IntegrationTest]
    public async Task UpdateProviderAsync_OnTaskA_DisablesProviderOnTaskB()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = CreateOidcStore(harness);
        var taskB = CreateOidcStore(harness);
        var provider = Provider(enabled: true);
        await taskA.CreateProviderAsync(provider);
        (await taskB.GetProviderAsync(provider.ProviderId))!.Enabled.Should().BeTrue();

        await taskA.UpdateProviderAsync(provider.ProviderId, _ => Provider(enabled: false, provider.ProviderId));

        (await taskB.GetProviderAsync(provider.ProviderId))!.Enabled.Should().BeFalse();
        (await CreateOidcStore(harness).GetProviderAsync(provider.ProviderId))!.ClientSecret.Should().Be("private-client-secret");
    }

    [IntegrationTest]
    public async Task AddRevocationAsync_OnTaskA_IsVisibleOnTaskBAndSurvivesProfileUpdate()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = CreateTrustStore(harness);
        var taskB = CreateTrustStore(harness);
        var profile = new ClientCertificateTrustProfile
        {
            ProfileId = "production",
            EnvironmentId = "production",
            DisplayName = "Production"
        };
        await taskA.UpsertProfileAsync(profile);
        (await taskB.GetProfileAsync("PRODUCTION"))!.Revocations.Should().BeEmpty();
        var revocation = new ClientCertificateRevocationEntry
        {
            RevocationId = "compromised-key",
            Reason = "Rotated",
            Actor = "operator",
            FingerprintSha256 = "abc"
        };

        await taskA.AddRevocationAsync(profile.ProfileId, revocation);
        await taskB.UpsertProfileAsync(profile with { DisplayName = "Renamed" });

        (await taskB.GetProfileAsync(profile.ProfileId))!.Revocations.Should().ContainSingle().Which.Should().Be(revocation);
        (await CreateTrustStore(harness).GetProfileAsync(profile.ProfileId))!.Revision.Should().Be(3);
    }

    [IntegrationTest]
    public async Task AddRevocationAsync_OnTaskA_RejectsCertificateOnTaskB()
    {
        await using var harness = await CreateHarnessAsync();
        using var certificate = ClientCertificateValidationTests.CreateCertificate("CN=Shared client", "spiffe://honua/production/admin");
        var taskA = CreateTrustStore(harness);
        await taskA.UpsertProfileAsync(ClientCertificateTrustProfile.FromOptions(new ClientCertificateTrustProfileOptions
        {
            ProfileId = "production",
            EnvironmentId = "production",
            DisplayName = "Production",
            AcceptedIssuerSubjects = [certificate.Issuer],
            AllowedSanTypes = [ClientCertificateIdentityType.SanUri],
            PrincipalMappings = [new()
            {
                MappingId = "admin", MatchType = ClientCertificateIdentityType.SanUri,
                MatchValue = "spiffe://honua/production/admin", PrincipalId = "admin", DisplayName = "Administrator",
                EnvironmentScopes = ["production"], Roles = ["admin"]
            }]
        }));
        var monitor = new ClientCertificateValidationTests.TestOptionsMonitor<ClientCertificateAuthenticationOptions>(new()
        {
            Mode = ClientCertificateAuthenticationMode.Optional,
            EnvironmentId = "production"
        });
        var taskB = new ClientCertificateValidator(monitor, CreateTrustStore(harness));
        (await taskB.ValidateAsync(certificate)).Succeeded.Should().BeTrue();

        await taskA.AddRevocationAsync("production", new()
        {
            RevocationId = "rotated",
            Actor = "operator",
            Reason = "Rotated",
            FingerprintSha256 = Convert.ToHexString(SHA256.HashData(certificate.RawData))
        });
        var result = await taskB.ValidateAsync(certificate);

        result.Succeeded.Should().BeFalse();
        result.ErrorCode.Should().Be(ClientCertificateValidationErrorCode.CertificateRevoked);
    }

    [IntegrationTest]
    public async Task UpdatePolicyAsync_OnTaskA_ChangesResolutionOnTaskB()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = CreateRateStore(harness);
        var taskB = CreateRateStore(harness);
        var policy = Policy(100);
        await taskA.CreatePolicyAsync(policy);
        var request = new RateLimitRequestDescriptor { TenantId = "tenant-a" };
        RateLimitPolicyResolver.Resolve(await taskB.ListPoliciesAsync(), request)!.RequestsPerWindow.Should().Be(100);

        await taskA.UpdatePolicyAsync(policy.PolicyId, _ => Policy(1, policy.PolicyId));

        RateLimitPolicyResolver.Resolve(await taskB.ListPoliciesAsync(), request)!.RequestsPerWindow.Should().Be(1);
        (await CreateRateStore(harness).GetPolicyAsync(policy.PolicyId))!.RequestsPerWindow.Should().Be(1);
    }

    [IntegrationTest]
    public async Task RefreshAsync_OnTaskB_AppliesTaskAIdentityChangesBeforeAuthentication()
    {
        await using var harness = await CreateHarnessAsync();
        var registry = new OidcRuntimeProviderRegistry();
        var refresh = new ConfigurationRuntimeRefresh(harness.CreateConfigurationDocuments(), registry);
        var provider = Provider(true);
        await harness.CreateOidcStore().CreateProviderAsync(provider);
        await refresh.RefreshAsync(CancellationToken.None);
        registry.Current.Should().ContainSingle().Which.Enabled.Should().BeTrue();

        await harness.CreateOidcStore().UpdateProviderAsync(provider.ProviderId, _ => Provider(false, provider.ProviderId));
        await refresh.RefreshAsync(CancellationToken.None);

        registry.Current.Should().ContainSingle().Which.Enabled.Should().BeFalse();
    }

    [IntegrationTest]
    public async Task ConcurrentRevocations_FromDifferentTasks_PreserveEveryMutation()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.CreateTrustStore().UpsertProfileAsync(new ClientCertificateTrustProfile
        {
            ProfileId = "concurrent",
            EnvironmentId = "production",
            DisplayName = "Concurrent"
        });
        await Task.WhenAll(Enumerable.Range(0, 8).Select(index => harness.CreateTrustStore().AddRevocationAsync("concurrent", new()
        {
            RevocationId = $"key-{index}",
            Reason = "Rotated",
            Actor = "operator",
            FingerprintSha256 = $"fingerprint-{index}"
        })));
        (await harness.CreateTrustStore().GetProfileAsync("concurrent"))!.Revocations.Should().HaveCount(8);
    }

    [IntegrationTest]
    public async Task UpdateProviderAsync_ConcurrentPartialUpdates_PreserveBothChanges()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = CreateOidcStore(harness);
        var taskB = CreateOidcStore(harness);
        var provider = await taskA.CreateProviderAsync(Provider(true));

        await RunCompetingUpdatesAsync<OidcProviderConfiguration>(
            update => taskA.UpdateProviderAsync(provider.ProviderId, update),
            update => taskB.UpdateProviderAsync(provider.ProviderId, update),
            (current => Provider(current.Enabled, current.ProviderId, "Renamed"),
                current => Provider(false, current.ProviderId, current.Name)));

        var result = await taskB.GetProviderAsync(provider.ProviderId);
        result!.Name.Should().Be("Renamed");
        result.Enabled.Should().BeFalse();
    }

    [IntegrationTest]
    public async Task UpdatePolicyAsync_ConcurrentPartialUpdates_PreserveBothChanges()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = CreateRateStore(harness);
        var taskB = CreateRateStore(harness);
        var policy = await taskA.CreatePolicyAsync(Policy(100));

        await RunCompetingUpdatesAsync<RateLimitPolicy>(
            update => taskA.UpdatePolicyAsync(policy.PolicyId, update),
            update => taskB.UpdatePolicyAsync(policy.PolicyId, update),
            (current => Policy(current.RequestsPerWindow, current.PolicyId, "Renamed"),
                current => Policy(1, current.PolicyId, current.Name)));

        var result = await taskB.GetPolicyAsync(policy.PolicyId);
        result!.Name.Should().Be("Renamed");
        result.RequestsPerWindow.Should().Be(1);
    }

    private static async Task RunCompetingUpdatesAsync<T>(Func<Func<T, T>, Task<T?>> updateA,
        Func<Func<T, T>, Task<T?>> updateB, (Func<T, T> First, Func<T, T> Second) mutations) where T : class
    {
        using var firstReads = new Barrier(2);
        var readsA = 0;
        var readsB = 0;
        await Task.WhenAll(Task.Run(() => updateA(current =>
        {
            if (Interlocked.Increment(ref readsA) == 1)
            {
                firstReads.SignalAndWait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            }
            return mutations.First(current);
        })), Task.Run(() => updateB(current =>
        {
            if (Interlocked.Increment(ref readsB) == 1)
            {
                firstReads.SignalAndWait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            }
            return mutations.Second(current);
        })));
        Math.Max(readsA, readsB).Should().BeGreaterThan(1, "one task must reapply its update after the forced conflict");
    }

    [IntegrationTest]
    public async Task ConfigurationWrites_AdvanceOneGeneration_AndProtectClientSecrets()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var initial = await documents.GetGenerationAsync(CancellationToken.None);
        var provider = Provider(true);
        await harness.CreateOidcStore().CreateProviderAsync(provider);
        (await documents.GetGenerationAsync(CancellationToken.None)).Should().Be(initial + 1);
        await harness.CreateRateStore().CreatePolicyAsync(Policy(10));
        (await documents.GetGenerationAsync(CancellationToken.None)).Should().Be(initial + 2);
        var payload = await harness.ScalarAsync<byte[]>($"SELECT payload FROM {harness.Table("configuration_documents")} WHERE kind = 'oidc-provider'");
        System.Text.Encoding.UTF8.GetString(payload!).Should().NotContain(provider.ClientSecret!);
    }

    [IntegrationTest]
    public async Task RolledBackMutation_DoesNotAdvanceGenerationOrPersistPolicy()
    {
        await using var harness = await CreateHarnessAsync();
        var initial = await harness.CreateConfigurationDocuments().GetGenerationAsync(CancellationToken.None);
        await using var connection = await harness.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand($"INSERT INTO {harness.Table("configuration_documents")} (kind, key, payload) VALUES ('test', 'rollback', @payload)", connection, transaction))
        {
            command.Parameters.AddWithValue("payload", new byte[] { 1, 2, 3 });
            await command.ExecuteNonQueryAsync();
        }
        await transaction.RollbackAsync();
        (await harness.CreateConfigurationDocuments().GetGenerationAsync(CancellationToken.None)).Should().Be(initial);
        (await harness.ScalarAsync<long>($"SELECT count(*) FROM {harness.Table("configuration_documents")}")).Should().Be(0);
    }

    [IntegrationTest]
    public async Task ReadAsync_WithDocumentFromAnotherKeyRing_RefusesPartialConfiguration()
    {
        await using var harness = await CreateHarnessAsync();
        var readable = Policy(10);
        await CreateRateStore(harness).CreatePolicyAsync(readable);
        var foreign = new PostgresRateLimitPolicyStore(harness.CreateConfigurationDocuments(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        await foreign.CreatePolicyAsync(Policy(20, name: "Foreign"));

        await Assert.ThrowsAnyAsync<CryptographicException>(() => CreateRateStore(harness).ListPoliciesAsync());
    }

    [IntegrationTest]
    public async Task ReadIdentityProvidersAsync_BackgroundOnlyReplica_RefreshesPersistedProviders()
    {
        await using var harness = await CreateHarnessAsync();
        var registry = new OidcRuntimeProviderRegistry();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(harness.DataSource);
        services.AddSingleton(harness.CreateConfigurationDocuments());
        services.AddSingleton(registry);
        services.AddSingleton<IOidcRuntimeProviderSource>(registry);
        services.AddSingleton<ConfigurationRuntimeRefresh>();
        services.Configure<OidcAuthenticationOptions>(options => options.Enabled = true);
        services.AddOpsSelfChecks(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        var source = provider.GetRequiredService<IOpsSelfCheckSource>();
        var configured = new OidcProviderConfiguration
        {
            Name = "Background provider",
            ProviderType = "Generic",
            Authority = "https://127.0.0.1",
            ClientId = "background-client",
            Enabled = true
        };
        var store = CreateOidcStore(harness);
        await store.CreateProviderAsync(configured);

        var findings = await source.ReadIdentityProvidersAsync(default);

        Assert.Equal(configured.ProviderId, Assert.Single(findings).ProviderId);
        Assert.False(findings[0].IsReachable);
        await store.UpdateProviderAsync(configured.ProviderId, _ => Provider(false, configured.ProviderId));
        Assert.Empty(await source.ReadIdentityProvidersAsync(default));
    }

    [IntegrationTest]
    public async Task RuntimeServerSettings_SavedOnTaskA_ApplyOnTaskBAfterItsNextPoll()
    {
        await using var harness = await CreateHarnessAsync();
        var documentsA = harness.CreateConfigurationDocuments();
        using var refreshA = new ConfigurationRuntimeRefresh(documentsA, new OidcRuntimeProviderRegistry());
        var taskA = new PostgresRuntimeServerSettingsStore(documentsA, refreshA);
        var documentsB = harness.CreateConfigurationDocuments();
        using var refreshB = new ConfigurationRuntimeRefresh(documentsB, new OidcRuntimeProviderRegistry());
        var taskB = new PostgresRuntimeServerSettingsStore(documentsB, refreshB);
        (await taskB.GetAsync()).Should().BeNull();
        var generationBefore = await refreshB.RefreshAsync(CancellationToken.None);

        await taskA.UpdateAsync(_ => new RuntimeServerSettings
        {
            PublicCatalogEnabled = false,
            DefaultMaxRecordCount = 250,
            BasemapToken = "provider-token-value",
        });
        var generationAfter = await refreshB.RefreshAsync(CancellationToken.None);
        var seen = await taskB.GetAsync();

        generationAfter.Should().BeGreaterThan(generationBefore);
        seen!.PublicCatalogEnabled.Should().BeFalse();
        seen.DefaultMaxRecordCount.Should().Be(250);
        taskB.Current.Should().Be(seen);
        var payload = await harness.ScalarAsync<byte[]>(
            $"SELECT payload FROM {harness.Table("configuration_documents")} WHERE kind = 'runtime-server-settings'");
        System.Text.Encoding.UTF8.GetString(payload!).Should().NotContain("provider-token-value");
    }

    [IntegrationTest]
    public async Task RuntimeServerSettings_UnreadableDocument_ClosesTheCatalogAndIsReplacedByTheNextSave()
    {
        await using var harness = await CreateHarnessAsync();
        var foreignDocuments = harness.CreateConfigurationDocuments(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        using var foreignRefresh = new ConfigurationRuntimeRefresh(foreignDocuments, new OidcRuntimeProviderRegistry());
        await new PostgresRuntimeServerSettingsStore(foreignDocuments, foreignRefresh)
            .UpdateAsync(_ => new RuntimeServerSettings { DefaultMaxRecordCount = 10 });
        var documents = harness.CreateConfigurationDocuments();
        using var refresh = new ConfigurationRuntimeRefresh(documents, new OidcRuntimeProviderRegistry());
        var logger = new Honua.Server.Tests.Infrastructure.MockLogger<PostgresRuntimeServerSettingsStore>();
        var store = new PostgresRuntimeServerSettingsStore(documents, refresh, logger);

        var unreadable = await store.GetAsync();
        var cachedAfterRead = store.Current;
        var saved = await store.UpdateAsync(previous => new RuntimeServerSettings
        {
            PublicCatalogEnabled = previous!.PublicCatalogEnabled,
            DefaultMaxRecordCount = 300,
        });
        var reread = await store.GetAsync();

        unreadable!.IsUnreadable.Should().BeTrue();
        unreadable.PublicCatalogEnabled.Should().BeFalse();
        cachedAfterRead.Should().BeSameAs(RuntimeServerSettings.Unreadable);
        logger.LogCalls.Should().Contain(call =>
            call.LogLevel == Microsoft.Extensions.Logging.LogLevel.Warning
            && call.Message.Contains("could not be decrypted or parsed", StringComparison.Ordinal));
        saved.PublicCatalogEnabled.Should().BeFalse("a save that leaves the catalog out must not open it");
        reread!.IsUnreadable.Should().BeFalse();
        reread.DefaultMaxRecordCount.Should().Be(300);
        await using var deletions = harness.DataSource.CreateCommand(
            $"SELECT count(*) FROM {harness.Table("configuration_document_revisions")} WHERE change = 'deleted'");
        (await deletions.ExecuteScalarAsync()).Should().Be(0L, "the save is one write");
    }

    [IntegrationTest]
    public async Task RuntimeServerSettings_InterruptedSaveOverAnUnreadableDocument_KeepsTheDocument()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        using var refresh = new ConfigurationRuntimeRefresh(documents, new OidcRuntimeProviderRegistry());
        await new PostgresRuntimeServerSettingsStore(documents, refresh)
            .UpdateAsync(_ => new RuntimeServerSettings { DefaultMaxRecordCount = 10 });
        await using var damage = harness.DataSource.CreateCommand(
            $"UPDATE {harness.Table("configuration_documents")} SET payload = '\\x00'");
        await damage.ExecuteNonQueryAsync();
        using var request = new CancellationTokenSource();

        var save = () => new PostgresRuntimeServerSettingsStore(documents, refresh).UpdateAsync(previous =>
        {
            request.Cancel();
            return previous! with { DefaultMaxRecordCount = 300, IsUnreadable = false };
        }, request.Token);

        await save.Should().ThrowAsync<OperationCanceledException>();
        (await new PostgresRuntimeServerSettingsStore(documents, refresh).GetAsync()).Should().BeSameAs(RuntimeServerSettings.Unreadable);
    }

    [IntegrationTest]
    public async Task RuntimeCorsSettings_UnreadableDocument_LogsWarningAndRefusesAll()
    {
        await using var harness = await CreateHarnessAsync();
        var foreignDocuments = harness.CreateConfigurationDocuments(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        using var foreignRefresh = new ConfigurationRuntimeRefresh(foreignDocuments, new OidcRuntimeProviderRegistry());
        await new PostgresRuntimeCorsSettingsStore(foreignDocuments, foreignRefresh)
            .SaveAsync(new RuntimeCorsSettings
            {
                AllowedOrigins = ["https://example.com"],
                AllowCredentials = false,
                PreflightMaxAgeMinutes = 0,
            });
        var documents = harness.CreateConfigurationDocuments();
        using var refresh = new ConfigurationRuntimeRefresh(documents, new OidcRuntimeProviderRegistry());
        var logger = new Honua.Server.Tests.Infrastructure.MockLogger<PostgresRuntimeCorsSettingsStore>();
        var store = new PostgresRuntimeCorsSettingsStore(documents, refresh, logger);

        var unreadable = await store.GetAsync();

        unreadable!.AllowedOrigins.Should().BeEmpty();
        logger.LogCalls.Should().Contain(call =>
            call.LogLevel == Microsoft.Extensions.Logging.LogLevel.Warning
            && call.Message.Contains("CORS settings could not be decrypted or parsed", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task RuntimeCorsSettings_UnreadableDocument_IsReadAgainOnlyAfterTheConfigurationChanges()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        using var refresh = new ConfigurationRuntimeRefresh(documents, new OidcRuntimeProviderRegistry());
        await new PostgresRuntimeCorsSettingsStore(documents, refresh).SaveAsync(new RuntimeCorsSettings
        {
            AllowedOrigins = ["https://example.com"],
            AllowCredentials = false,
            PreflightMaxAgeMinutes = 0
        });
        await harness.ExecuteAsync($"UPDATE {harness.Table("configuration_documents")} SET payload = '\\x00'");
        await refresh.RefreshAsync(default);
        var logger = new Honua.Server.Tests.Infrastructure.MockLogger<PostgresRuntimeCorsSettingsStore>();
        var store = new PostgresRuntimeCorsSettingsStore(documents, refresh, logger);

        (await store.GetAsync())!.AllowedOrigins.Should().BeEmpty();
        (await store.GetAsync())!.AllowedOrigins.Should().BeEmpty();
        logger.LogCalls.Should().ContainSingle();

        await new PostgresRateLimitPolicyStore(documents).CreatePolicyAsync(Policy(10));
        (await store.GetAsync())!.AllowedOrigins.Should().BeEmpty();
        logger.LogCalls.Should().HaveCount(2);
    }

    [IntegrationTest]
    public async Task ListReadablePoliciesAsync_OneUnreadablePolicy_KeepsTheOthersAndReadsItOnceForEachChange()
    {
        await using var harness = await CreateHarnessAsync();
        var readable = await CreateRateStore(harness).CreatePolicyAsync(Policy(10));
        var foreign = new PostgresRateLimitPolicyStore(harness.CreateConfigurationDocuments(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        await foreign.CreatePolicyAsync(Policy(20, name: "Foreign"));
        var logger = new Honua.Server.Tests.Infrastructure.MockLogger<PostgresConfigurationDocuments>();
        var store = new PostgresRateLimitPolicyStore(harness.CreateConfigurationDocuments(logger));

        (await store.ListReadablePoliciesAsync()).Should().ContainSingle().Which.PolicyId.Should().Be(readable.PolicyId);
        (await store.ListReadablePoliciesAsync()).Should().ContainSingle();
        logger.LogCalls.Should().ContainSingle();

        await CreateRateStore(harness).CreatePolicyAsync(Policy(30, name: "Later"));
        (await store.ListReadablePoliciesAsync()).Should().HaveCount(2);
        logger.LogCalls.Should().HaveCount(2);
    }

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(PostgresConfigurationStoreTests));

    private static PostgresOidcProviderStore CreateOidcStore(ControlPlaneStateHarness harness) => harness.CreateOidcStore();
    private static PostgresRateLimitPolicyStore CreateRateStore(ControlPlaneStateHarness harness) => harness.CreateRateStore();
    private static PostgresClientCertificateTrustStore CreateTrustStore(ControlPlaneStateHarness harness)
        => harness.CreateTrustStore();

    private static OidcProviderConfiguration Provider(bool enabled, Guid? id = null, string name = "Example") => new()
    {
        ProviderId = id ?? Guid.NewGuid(),
        Name = name,
        ProviderType = "Generic",
        Authority = "https://identity.example.com",
        ClientId = "example",
        ClientSecret = "private-client-secret",
        Enabled = enabled
    };

    private static RateLimitPolicy Policy(int limit, Guid? id = null, string name = "Tenant") => new()
    {
        PolicyId = id ?? Guid.NewGuid(),
        Name = name,
        Scope = RateLimitScopes.Tenant,
        Key = "tenant-a",
        RequestsPerWindow = limit,
        WindowDuration = TimeSpan.FromMinutes(1)
    };
}
