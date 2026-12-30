// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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
    public async Task TrustSnapshot_FirstRefreshBeforeStoreRead_ReconcilesAddedConfiguredProfile()
    {
        await using var harness = await CreateHarnessAsync();
        var initialOptions = Options.Create(new ClientCertificateAuthenticationOptions
        {
            TrustProfilesRevision = 1,
            TrustProfiles = [ProfileOptions("ca-x", "anchor-x")]
        });
        using var initialTask = new PostgresClientCertificateTrustStore(harness.CreateConfigurationDocuments(), initialOptions);
        await initialTask.ListProfilesAsync();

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
        (await initialTask.GetProfileAsync("ca-y"))!.Enabled.Should().BeTrue();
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

    private static ClientCertificateTrustProfileOptions ProfileOptions(string profileId, string anchor) => new()
    {
        ProfileId = profileId,
        EnvironmentId = "production",
        DisplayName = profileId,
        CustomTrustAnchorCertificates = [anchor]
    };

    private static RegisteredTrustTask CreateRegisteredTask(
        ControlPlaneStateHarness harness,
        IOptions<ClientCertificateAuthenticationOptions>? options = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(harness.DataSource);
        services.AddSingleton(harness.CreateConfigurationDocuments());
        if (options is not null)
        {
            services.AddSingleton(options);
        }

        services.AddPostgresConfigurationStores();
        var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IClientCertificateTrustStore>();
        var refresh = provider.GetRequiredService<ConfigurationRuntimeRefresh>();
        return new RegisteredTrustTask(provider, store, refresh);
    }

    private sealed class RegisteredTrustTask(
        ServiceProvider provider,
        IClientCertificateTrustStore store,
        ConfigurationRuntimeRefresh refresh) : IAsyncDisposable
    {
        public IClientCertificateTrustStore Store => store;

        public IClientCertificateTrustSnapshot Snapshot => (IClientCertificateTrustSnapshot)store;

        public ConfigurationRuntimeRefresh Refresh => refresh;

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }
}
