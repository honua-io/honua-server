// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication.ClientCertificates;

namespace Honua.Server.Features.Infrastructure.Configuration;

internal sealed partial class ConfiguredClientCertificateTrustBootstrap(
    PostgresConfigurationDocuments documents, ClientCertificateAuthenticationOptions? options, ILogger logger)
{
    private const string ManifestKey = "CONFIGURED";
    private const int MaximumAttempts = 16;
    private static readonly ConfigurationCollection<ClientCertificateTrustProfile> _profiles =
        new("client-certificate-trust", SharedConfigurationJsonContext.Default.ClientCertificateTrustProfile);
    private static readonly ConfigurationCollection<ConfiguredTrustManifest> _manifests =
        new("client-certificate-trust-configured", SharedConfigurationJsonContext.Default.ConfiguredTrustManifest);

    public async Task<bool> ReconcileAsync(CancellationToken token)
    {
        if (options is null) { return true; }
        for (var attempt = 0; attempt < MaximumAttempts; attempt++)
        {
            var profiles = await documents.ReadAsync(_profiles, token).ConfigureAwait(false);
            var manifests = await documents.ReadAsync(_manifests, token).ConfigureAwait(false);
            if (profiles.Generation != manifests.Generation) { continue; }
            var previous = manifests.Documents.FirstOrDefault(document => document.Key == ManifestKey);
            if (options.TrustProfilesRevision <= (previous?.Value.Revision ?? 0)) { return true; }
            var everSaved = await documents.FindKeysEverSavedAsync(_profiles.Kind, token).ConfigureAwait(false);
            var next = new ConfiguredTrustManifest { Revision = options.TrustProfilesRevision };
            var changes = BuildChanges(new(profiles, everSaved), previous, next);
            if (await documents.WriteBatchAsync(profiles.Generation, changes, token).ConfigureAwait(false))
            {
                LogRecreated(next);
                return true;
            }
        }
        throw new InvalidOperationException("Concurrent trust configuration updates exceeded the retry limit.");
    }

    // The profiles that were created again from configuration and that no administrator has enabled since.
    public static async Task<IReadOnlyList<string>> FindUnconfirmedAsync(PostgresConfigurationDocuments documents, CancellationToken token)
    {
        var manifest = await documents.FindAsync(_manifests, ManifestKey, token).ConfigureAwait(false);
        if (manifest is not { Value.Recreated.Count: > 0 }) { return []; }
        var profiles = await documents.ReadAsync(_profiles, token).ConfigureAwait(false);
        return profiles.Documents.Where(profile => IsUnconfirmed(manifest.Value, profile))
            .Select(static profile => profile.Value.ProfileId).ToArray();
    }

    private static bool IsUnconfirmed(ConfiguredTrustManifest? manifest, ConfigurationDocument<ClientCertificateTrustProfile> profile)
        => !profile.Value.Enabled && manifest?.Recreated.Contains(profile.Key) == true;

    private readonly record struct SavedProfiles(
        ConfigurationSnapshot<ClientCertificateTrustProfile> Snapshot, IReadOnlySet<string> KeysEverSaved);

    private List<ConfigurationChange> BuildChanges(
        SavedProfiles saved, ConfigurationDocument<ConfiguredTrustManifest>? previous, ConfiguredTrustManifest next)
    {
        var configuredOptions = options ?? throw new InvalidOperationException("Configured trust options are unavailable.");
        var snapshot = saved.Snapshot;
        var changes = new List<ConfigurationChange>();
        foreach (var configured in configuredOptions.TrustProfiles.Select(ClientCertificateTrustProfile.FromOptions))
        {
            var key = configured.ProfileId.ToUpperInvariant();
            next.Profiles[key] = configured.PrincipalMappings.Select(mapping => mapping.MappingId.ToUpperInvariant()).ToArray();
            var current = snapshot.Documents.FirstOrDefault(document => document.Key == key);
            var formerlyConfigured = previous?.Value.Profiles.GetValueOrDefault(key) ?? [];
            // No API deletes a profile, so one that was saved and is gone was lost with its revocations.
            var lost = current is null && saved.KeysEverSaved.Contains(key);
            var initial = lost ? configured with { Enabled = false } : configured;
            var merged = current is null ? initial : PostgresClientCertificateTrustStore.ApplyConfigured(current.Value, configured, formerlyConfigured);
            if (configured.Enabled && (lost || (current is not null && IsUnconfirmed(previous?.Value, current))))
            {
                next.Recreated.Add(key);
            }

            if (!ReferenceEquals(merged, current?.Value))
            {
                changes.Add(documents.PrepareWrite(_profiles, new(key, current?.Revision ?? 0, merged)));
            }
        }
        AddRemovedProfiles(changes, snapshot, previous?.Value.Profiles.Keys.Except(next.Profiles.Keys) ?? []);
        changes.Add(documents.PrepareWrite(_manifests, new(ManifestKey, previous?.Revision ?? 0, next)));
        return changes;
    }

    private void AddRemovedProfiles(List<ConfigurationChange> changes, ConfigurationSnapshot<ClientCertificateTrustProfile> snapshot, IEnumerable<string> removed)
    {
        foreach (var key in removed)
        {
            var current = snapshot.Documents.FirstOrDefault(document => document.Key == key);
            if (current?.Value is not { Enabled: true } profile) { continue; }
            changes.Add(documents.PrepareWrite(_profiles,
                new(key, current.Revision, profile with { Enabled = false, Revision = profile.Revision + 1 })));
        }
    }

    private void LogRecreated(ConfiguredTrustManifest manifest)
    {
        foreach (var key in manifest.Recreated)
        {
            ProfileRecreated(logger, key);
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "The saved client-certificate trust profile {ProfileKey} was lost, so it was created again from configuration. "
            + "Its saved revocations are gone, and mappings that an administrator had disabled are enabled again. "
            + "It stays disabled until an administrator checks it and saves it as enabled.")]
    private static partial void ProfileRecreated(ILogger logger, string profileKey);
}
