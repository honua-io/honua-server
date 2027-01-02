// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class PostgresConfiguredTrustStoreTests
{
    [IntegrationTest]
    public async Task TrustSnapshot_UpsertAndDisableOnSameStore_UpdatesSnapshotImmediately()
    {
        await using var harness = await CreateHarnessAsync();
        await using var task = CreateRegisteredTask(harness);

        var added = new ClientCertificateTrustProfile
        {
            ProfileId = "runtime-ca",
            EnvironmentId = "production",
            DisplayName = "Runtime CA",
            CustomTrustAnchorCertificates = ["anchor-runtime"]
        };
        await task.Store.UpsertProfileAsync(added);

        task.Snapshot.GetCurrentProfiles("production")
            .Should().ContainSingle(profile => profile.ProfileId == "runtime-ca")
            .Which.Should().Match<ClientCertificateTrustProfile>(profile =>
                profile.Enabled && profile.CustomTrustAnchorCertificates.SequenceEqual(new[] { "anchor-runtime" }));

        await task.Store.DisableProfileAsync("runtime-ca");

        task.Snapshot.GetCurrentProfiles("production")
            .Should().ContainSingle(profile => profile.ProfileId == "runtime-ca")
            .Which.Enabled.Should().BeFalse();
    }

    [IntegrationTest]
    public async Task TrustSnapshot_MutationOnSecondTask_ReachesFirstTaskAfterRefreshAsync()
    {
        await using var harness = await CreateHarnessAsync();
        await using var taskA = CreateRegisteredTask(harness);
        await using var taskB = CreateRegisteredTask(harness);

        await taskB.Refresh.RefreshAsync(CancellationToken.None);
        taskB.Snapshot.GetCurrentProfiles("production").Should().BeEmpty();

        await taskA.Store.UpsertProfileAsync(new ClientCertificateTrustProfile
        {
            ProfileId = "partner-ca",
            EnvironmentId = "production",
            DisplayName = "Partner CA",
            CustomTrustAnchorCertificates = ["anchor-partner"]
        });

        await taskB.Refresh.RefreshAsync(CancellationToken.None);
        taskB.Snapshot.GetCurrentProfiles("production")
            .Should().ContainSingle(profile => profile.ProfileId == "partner-ca")
            .Which.Should().Match<ClientCertificateTrustProfile>(profile =>
                profile.Enabled && profile.CustomTrustAnchorCertificates.SequenceEqual(new[] { "anchor-partner" }));

        await taskA.Store.DisableProfileAsync("partner-ca");

        await taskB.Refresh.RefreshAsync(CancellationToken.None);
        taskB.Snapshot.GetCurrentProfiles("production")
            .Should().ContainSingle(profile => profile.ProfileId == "partner-ca")
            .Which.Enabled.Should().BeFalse();
    }

    [IntegrationTest]
    public async Task TrustSnapshot_FirstRefreshBeforeStoreRead_ProjectsAddedConfiguredProfileWithoutWriting()
    {
        await using var harness = await CreateHarnessAsync();
        var initialOptions = Options.Create(new ClientCertificateAuthenticationOptions
        {
            TrustProfilesRevision = 1,
            TrustProfiles = [ProfileOptions("ca-x", "anchor-x")]
        });
        using var initialTask = new PostgresClientCertificateTrustStore(harness.CreateConfigurationDocuments(), initialOptions);
        await initialTask.ListProfilesAsync();
        var generationBefore = await harness.CreateConfigurationDocuments().GetGenerationAsync(CancellationToken.None);

        var restartedOptions = Options.Create(new ClientCertificateAuthenticationOptions
        {
            TrustProfilesRevision = 2,
            TrustProfiles = [ProfileOptions("ca-x", "anchor-x"), ProfileOptions("ca-y", "anchor-y")]
        });
        await using var restarted = CreateRegisteredTask(harness, restartedOptions);

        await restarted.Refresh.RefreshAsync(CancellationToken.None);

        var snapshotProfiles = restarted.Snapshot.GetCurrentProfiles("production");
        snapshotProfiles.Select(profile => profile.ProfileId).Should().Equal("ca-x", "ca-y");
        snapshotProfiles.Single(profile => profile.ProfileId == "ca-y").Should().Match<ClientCertificateTrustProfile>(profile =>
            profile.Enabled && profile.CustomTrustAnchorCertificates.SequenceEqual(new[] { "anchor-y" }));
        (await harness.CreateConfigurationDocuments().GetGenerationAsync(CancellationToken.None)).Should().Be(generationBefore);

        await restarted.Store.ListProfilesAsync();
        (await initialTask.GetProfileAsync("ca-y"))!.Enabled.Should().BeTrue();
    }

    [IntegrationTest]
    public async Task TrustSnapshot_FirstRefreshAfterSavedProfileWasLost_KeepsTheProfileDisabled()
    {
        await using var harness = await CreateHarnessAsync();
        var options = TrustOptions(mappingEnabled: true);
        using var initialTask = new PostgresClientCertificateTrustStore(harness.CreateConfigurationDocuments(), options);
        await initialTask.ListProfilesAsync();
        await harness.ExecuteAsync($"DELETE FROM {harness.Table("configuration_documents")}");
        await using var restarted = CreateRegisteredTask(harness, options);

        await restarted.Refresh.RefreshAsync(CancellationToken.None);

        var projected = restarted.Snapshot.GetCurrentProfiles().Should().ContainSingle().Subject;
        projected.ProfileId.Should().Be("partner");
        projected.Enabled.Should().BeFalse();
        projected.AwaitsConfirmation.Should().BeTrue();
    }

    [IntegrationTest]
    public async Task TrustSnapshot_RefreshWithDefaultAndConfiguredOptions_LeavesConfigurationDocumentsEmpty()
    {
        await using var harness = await CreateHarnessAsync();
        var generationBefore = await harness.CreateConfigurationDocuments().GetGenerationAsync(CancellationToken.None);
        await using var defaultTask = CreateRegisteredTask(harness, Options.Create(new ClientCertificateAuthenticationOptions()));

        await defaultTask.Refresh.RefreshAsync(CancellationToken.None);

        (await harness.ScalarAsync<long>($"SELECT count(*) FROM {harness.Table("configuration_documents")}")).Should().Be(0);
        (await harness.CreateConfigurationDocuments().GetGenerationAsync(CancellationToken.None)).Should().Be(generationBefore);

        var configuredOptions = Options.Create(new ClientCertificateAuthenticationOptions
        {
            TrustProfilesRevision = 1,
            TrustProfiles = [ProfileOptions("ca-dev", "anchor-dev")]
        });
        await using var configuredTask = CreateRegisteredTask(harness, configuredOptions);

        await configuredTask.Refresh.RefreshAsync(CancellationToken.None);

        (await harness.ScalarAsync<long>($"SELECT count(*) FROM {harness.Table("configuration_documents")}")).Should().Be(0);
        configuredTask.Snapshot.GetCurrentProfiles("production")
            .Should().ContainSingle(profile => profile.ProfileId == "ca-dev")
            .Which.CustomTrustAnchorCertificates.Should().Equal("anchor-dev");
    }

    [IntegrationTest]
    public async Task TrustSnapshot_UnreadableStoredProfileOnFirstRefresh_PreservesConfiguredSnapshot()
    {
        await using var harness = await CreateHarnessAsync();
        var configured = Options.Create(new ClientCertificateAuthenticationOptions
        {
            TrustProfilesRevision = 1,
            TrustProfiles = [ProfileOptions("ca-x", "anchor-x")]
        });
        using var foreign = new PostgresClientCertificateTrustStore(
            harness.CreateConfigurationDocuments(new EphemeralDataProtectionProvider()),
            configured);
        await foreign.ListProfilesAsync();

        await using var restarted = CreateRegisteredTask(harness, configured);

        await restarted.Refresh.RefreshAsync(CancellationToken.None);

        restarted.Snapshot.GetCurrentProfiles("production")
            .Should().ContainSingle(profile => profile.ProfileId == "ca-x")
            .Which.CustomTrustAnchorCertificates.Should().Equal("anchor-x");
        await Assert.ThrowsAnyAsync<CryptographicException>(() => restarted.Store.ListProfilesAsync());
    }

    [IntegrationTest]
    public async Task TrustSnapshot_InvalidJsonStoredProfile_DoesNotFailRefreshAndPreservesSnapshot()
    {
        await using var harness = await CreateHarnessAsync();
        var keyRing = new EphemeralDataProtectionProvider();
        var configured = Options.Create(new ClientCertificateAuthenticationOptions
        {
            TrustProfilesRevision = 1,
            TrustProfiles = [ProfileOptions("ca-x", "anchor-x")]
        });
        var corruptPayload = keyRing
            .CreateProtector("Honua.ConfigurationDocuments", "client-certificate-trust", "BROKEN-JSON", "1")
            .Protect(Encoding.UTF8.GetBytes("{not-valid-json"));
        await harness.ExecuteAsync(
            $"INSERT INTO {harness.Table("configuration_documents")} (kind, key, payload, revision) VALUES ('client-certificate-trust', 'BROKEN-JSON', @payload, 1)",
            new NpgsqlParameter("payload", corruptPayload));

        await using var restarted = CreateRegisteredTask(harness, configured, harness.CreateConfigurationDocuments(keyRing));

        var observed = await restarted.Refresh.RefreshAsync(CancellationToken.None);

        restarted.Refresh.ObservedGeneration.Should().Be(observed);
        restarted.Snapshot.GetCurrentProfiles("production")
            .Should().ContainSingle(profile => profile.ProfileId == "ca-x")
            .Which.CustomTrustAnchorCertificates.Should().Equal("anchor-x");
        await Assert.ThrowsAsync<JsonException>(() => restarted.Store.ListProfilesAsync());
    }

    [IntegrationTest]
    public async Task TrustSnapshot_KeyRestoredWithoutDatabaseWrite_RecoversAfterRetryInterval()
    {
        await using var harness = await CreateHarnessAsync();
        var realKeyRing = new EphemeralDataProtectionProvider();
        using var writer = new PostgresClientCertificateTrustStore(harness.CreateConfigurationDocuments(realKeyRing));
        await writer.UpsertProfileAsync(ClientCertificateTrustProfile.FromOptions(ProfileOptions("stored-ca", "anchor-stored")));
        var switchable = new SwitchableDataProtectionProvider(realKeyRing) { UsePrimary = false };
        var configured = Options.Create(new ClientCertificateAuthenticationOptions
        {
            TrustProfilesRevision = 1,
            TrustProfiles = [ProfileOptions("ca-fallback", "anchor-fallback")]
        });
        await using var task = CreateRegisteredTask(harness, configured, harness.CreateConfigurationDocuments(switchable));

        var firstGeneration = await task.Refresh.RefreshAsync(CancellationToken.None);
        task.Refresh.ObservedGeneration.Should().Be(firstGeneration);
        task.SnapshotProfileIds.Should().Equal("ca-fallback");

        switchable.UsePrimary = true;
        await task.Refresh.RefreshAsync(CancellationToken.None);
        task.SnapshotProfileIds.Should().Equal(["ca-fallback"], "polls inside the retry interval must not read the trust documents again");

        task.Clock.Advance(ConfigurationRuntimeRefresh.TrustRetryInterval);
        var secondGeneration = await task.Refresh.RefreshAsync(CancellationToken.None);
        secondGeneration.Should().Be(firstGeneration);
        task.SnapshotProfileIds.Should().Equal("ca-fallback", "stored-ca");
    }

    [IntegrationTest]
    public async Task RefreshAsync_TrustRefreshThrowsUnexpectedError_DoesNotBlockReloadAndRetriesAfterInterval()
    {
        await using var harness = await CreateHarnessAsync();
        using var refresh = new ConfigurationRuntimeRefresh(harness.CreateConfigurationDocuments(), new OidcRuntimeProviderRegistry());
        var clock = new ManualTimeProvider();
        var attempts = 0;
        refresh.RegisterClientCertificateTrustRefresh(token =>
        {
            token.ThrowIfCancellationRequested();
            attempts++;
            return attempts == 1
                ? Task.FromException<bool>(new InvalidOperationException("transient trust refresh failure"))
                : Task.FromResult(true);
        }, retryClock: clock);

        var firstGeneration = await refresh.RefreshAsync(CancellationToken.None);
        refresh.ObservedGeneration.Should().Be(firstGeneration);
        attempts.Should().Be(1);

        clock.Advance(ConfigurationRuntimeRefresh.TrustRetryInterval - TimeSpan.FromSeconds(1));
        _ = await refresh.RefreshAsync(CancellationToken.None);
        attempts.Should().Be(1);

        clock.Advance(TimeSpan.FromSeconds(1));
        var secondGeneration = await refresh.RefreshAsync(CancellationToken.None);
        secondGeneration.Should().Be(firstGeneration);
        attempts.Should().Be(2);

        _ = await refresh.RefreshAsync(CancellationToken.None);
        attempts.Should().Be(2);
    }

    [IntegrationTest]
    public async Task RefreshAsync_CallerCancelsDuringTrustRefresh_PropagatesCancellation()
    {
        await using var harness = await CreateHarnessAsync();
        using var cancelled = new CancellationTokenSource();
        using var refresh = new ConfigurationRuntimeRefresh(harness.CreateConfigurationDocuments(), new OidcRuntimeProviderRegistry());
        refresh.RegisterClientCertificateTrustRefresh(token =>
        {
            cancelled.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh.RefreshAsync(cancelled.Token));
    }

    private static ClientCertificateTrustProfileOptions ProfileOptions(string profileId, string anchor) => new()
    {
        ProfileId = profileId,
        EnvironmentId = "production",
        DisplayName = profileId,
        CustomTrustAnchorCertificates = [anchor]
    };

    private static RegisteredTrustTask CreateRegisteredTask(
        ControlPlaneStateHarness harness,
        IOptions<ClientCertificateAuthenticationOptions>? options = null,
        PostgresConfigurationDocuments? documents = null)
    {
        var clock = new ManualTimeProvider();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(harness.DataSource);
        services.AddSingleton(documents ?? harness.CreateConfigurationDocuments());
        if (options is not null)
        {
            services.AddSingleton(options);
        }

        services.AddPostgresConfigurationStores();
        return new RegisteredTrustTask(services.BuildServiceProvider(), clock);
    }

    private sealed class SwitchableDataProtectionProvider(IDataProtectionProvider primary) : IDataProtectionProvider
    {
        private readonly IDataProtectionProvider _fallback = new EphemeralDataProtectionProvider();

        public bool UsePrimary { get; set; } = true;

        public IDataProtector CreateProtector(string purpose)
            => (UsePrimary ? primary : _fallback).CreateProtector(purpose);
    }

    private sealed class RegisteredTrustTask(
        ServiceProvider provider,
        ManualTimeProvider clock) : IAsyncDisposable
    {
        public IClientCertificateTrustStore Store => provider.GetRequiredService<IClientCertificateTrustStore>();

        public IClientCertificateTrustSnapshot Snapshot => (IClientCertificateTrustSnapshot)Store;

        public IEnumerable<string> SnapshotProfileIds => Snapshot.GetCurrentProfiles("production").Select(profile => profile.ProfileId);

        public ConfigurationRuntimeRefresh Refresh => provider.GetRequiredService<ConfigurationRuntimeRefresh>();

        public ManualTimeProvider Clock => clock;

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }
}
