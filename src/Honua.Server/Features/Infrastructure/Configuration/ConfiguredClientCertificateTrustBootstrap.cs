// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication.ClientCertificates;

namespace Honua.Server.Features.Infrastructure.Configuration;

internal sealed partial class ConfiguredClientCertificateTrustBootstrap(
    PostgresConfigurationDocuments documents, ClientCertificateAuthenticationOptions? options)
{
    private const string ManifestKey = "CONFIGURED";
    internal const int MaximumAttempts = 16;
    internal static readonly ConfigurationCollection<ClientCertificateTrustProfile> Profiles =
        new("client-certificate-trust", SharedConfigurationJsonContext.Default.ClientCertificateTrustProfile);
    internal static readonly ConfigurationCollection<ConfiguredTrustManifest> Manifests =
        new("client-certificate-trust-configured", SharedConfigurationJsonContext.Default.ConfiguredTrustManifest);

    public async Task<bool> ReconcileAsync(CancellationToken token)
    {
        if (options is null) { return true; }
        for (var attempt = 0; attempt < MaximumAttempts; attempt++)
        {
            var profiles = await documents.ReadAsync(Profiles, token).ConfigureAwait(false);
            var manifests = await documents.ReadAsync(Manifests, token).ConfigureAwait(false);
            if (profiles.Generation != manifests.Generation) { continue; }
            var previous = manifests.Documents.FirstOrDefault(document => document.Key == ManifestKey);
            if (options.TrustProfilesRevision <= (previous?.Value.Revision ?? 0)) { return true; }
            var saved = new SavedProfiles(profiles, await FindLostAsync(profiles, token).ConfigureAwait(false));
            var changes = BuildChanges(saved, previous);
            if (await documents.WriteBatchAsync(profiles.Generation, changes, token).ConfigureAwait(false))
            {
                LogRecreated(saved.LostKeys);
                return true;
            }
        }
        throw new InvalidOperationException("Concurrent trust configuration updates exceeded the retry limit.");
    }

    public async Task<IReadOnlyList<ClientCertificateTrustProfile>> ProjectEffectiveProfilesAsync(
        ConfigurationSnapshot<ClientCertificateTrustProfile> profiles,
        ConfigurationSnapshot<ConfiguredTrustManifest> manifests,
        CancellationToken token)
    {
        var effective = profiles.Documents.ToDictionary(
            static document => document.Key,
            static document => document.Value,
            StringComparer.Ordinal);
        if (options is null)
        {
            return effective.Values.ToArray();
        }

        var previous = manifests.Documents.FirstOrDefault(static document => document.Key == ManifestKey);
        if (options.TrustProfilesRevision <= (previous?.Value.Revision ?? 0))
        {
            return effective.Values.ToArray();
        }

        var lostKeys = await FindLostAsync(profiles, token).ConfigureAwait(false);
        var configuredKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var configured in options.TrustProfiles.Select(ClientCertificateTrustProfile.FromOptions))
        {
            var key = configured.ProfileId.ToUpperInvariant();
            configuredKeys.Add(key);
            var formerlyConfigured = previous?.Value.Profiles.GetValueOrDefault(key) ?? [];
            effective[key] = effective.TryGetValue(key, out var current)
                ? PostgresClientCertificateTrustStore.ApplyConfigured(current, configured, formerlyConfigured)
                : CreateProfile(configured, lostKeys);
        }

        DisableRemovedProfiles(effective, previous?.Value.Profiles.Keys.Except(configuredKeys) ?? []);
        return effective.Values.ToArray();
    }

    // A profile that is absent from the configuration needs no administrator.
    public static async Task<IReadOnlyList<string>> FindUnconfirmedAsync(PostgresConfigurationDocuments documents, CancellationToken token)
    {
        var manifest = await documents.FindAsync(Manifests, ManifestKey, token).ConfigureAwait(false);
        if (manifest is null) { return []; }
        var profiles = await documents.ReadAsync(Profiles, token).ConfigureAwait(false);
        return profiles.Documents
            .Where(profile => profile.Value.AwaitsConfirmation && manifest.Value.Profiles.ContainsKey(profile.Key))
            .Select(static profile => profile.Value.ProfileId).ToArray();
    }

    private readonly record struct SavedProfiles(
        ConfigurationSnapshot<ClientCertificateTrustProfile> Snapshot, IReadOnlySet<string> LostKeys);

    // No API deletes a profile, so a configured one that was saved and is gone was lost with its revocations.
    private async Task<IReadOnlySet<string>> FindLostAsync(ConfigurationSnapshot<ClientCertificateTrustProfile> profiles, CancellationToken token)
    {
        var lost = options!.TrustProfiles.Select(static profile => profile.ProfileId.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        lost.IntersectWith(await documents.FindKeysEverSavedAsync(Profiles.Kind, token).ConfigureAwait(false));
        lost.ExceptWith(profiles.Documents.Select(static document => document.Key));
        return lost;
    }

    private List<ConfigurationChange> BuildChanges(
        SavedProfiles saved, ConfigurationDocument<ConfiguredTrustManifest>? previous)
    {
        var configuredOptions = options ?? throw new InvalidOperationException("Configured trust options are unavailable.");
        var next = new ConfiguredTrustManifest { Revision = configuredOptions.TrustProfilesRevision };
        var snapshot = saved.Snapshot;
        var changes = new List<ConfigurationChange>();
        foreach (var configured in configuredOptions.TrustProfiles.Select(ClientCertificateTrustProfile.FromOptions))
        {
            var key = configured.ProfileId.ToUpperInvariant();
            next.Profiles[key] = configured.PrincipalMappings.Select(mapping => mapping.MappingId.ToUpperInvariant()).ToArray();
            var current = snapshot.Documents.FirstOrDefault(document => document.Key == key);
            var formerlyConfigured = previous?.Value.Profiles.GetValueOrDefault(key) ?? [];
            var merged = current is null
                ? CreateProfile(configured, saved.LostKeys)
                : PostgresClientCertificateTrustStore.ApplyConfigured(current.Value, configured, formerlyConfigured);
            if (!ReferenceEquals(merged, current?.Value))
            {
                changes.Add(documents.PrepareWrite(Profiles, new(key, current?.Revision ?? 0, merged)));
            }
        }
        AddRemovedProfiles(changes, snapshot, previous?.Value.Profiles.Keys.Except(next.Profiles.Keys) ?? []);
        changes.Add(documents.PrepareWrite(Manifests, new(ManifestKey, previous?.Revision ?? 0, next)));
        return changes;
    }

    private static ClientCertificateTrustProfile CreateProfile(ClientCertificateTrustProfile configured, IReadOnlySet<string> lostKeys)
        => lostKeys.Contains(configured.ProfileId.ToUpperInvariant())
            ? configured with { Enabled = false, AwaitsConfirmation = true }
            : configured;

    private static void DisableRemovedProfiles(
        Dictionary<string, ClientCertificateTrustProfile> effective,
        IEnumerable<string> removed)
    {
        foreach (var key in removed)
        {
            if (effective.TryGetValue(key, out var current) && current.Enabled)
            {
                effective[key] = current with { Enabled = false, Revision = current.Revision + 1 };
            }
        }
    }

    private void AddRemovedProfiles(List<ConfigurationChange> changes, ConfigurationSnapshot<ClientCertificateTrustProfile> snapshot, IEnumerable<string> removed)
    {
        foreach (var key in removed)
        {
            var current = snapshot.Documents.FirstOrDefault(document => document.Key == key);
            if (current?.Value is not { Enabled: true } profile) { continue; }
            changes.Add(documents.PrepareWrite(Profiles,
                new(key, current.Revision, profile with { Enabled = false, Revision = profile.Revision + 1 })));
        }
    }

    private void LogRecreated(IReadOnlySet<string> profileKeys)
    {
        foreach (var key in profileKeys)
        {
            ProfileRecreated(documents.Logger, key);
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "The saved client-certificate trust profile {ProfileKey} was lost, so it was created again from configuration. "
            + "Its saved revocations are gone, and mappings that an administrator had disabled are enabled again. "
            + "It stays disabled until an administrator checks it and saves it as enabled.")]
    private static partial void ProfileRecreated(ILogger logger, string profileKey);
}
