// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Server.Features.Infrastructure.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Honua.Server.Features.HealthCheck;

// The server keeps answering without a setting it cannot read, so this degrades the roll-up and never fails readiness.
internal sealed class SavedSettingsHealthCheck(IServiceProvider services) : IHealthCheck
{
    public const string CheckName = "saved-settings";
    public const string UnreadableDataKey = "unreadable";
    public const string UnconfirmedTrustProfilesDataKey = "unconfirmedTrustProfiles";
    private const int MaxNamesListed = 20;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (services.GetService<NpgsqlDataSource>() is null)
        {
            return HealthCheckResult.Healthy("Settings are not saved in a database.");
        }

        var documents = services.GetRequiredService<PostgresConfigurationDocuments>();
        var unreadable = await documents.FindUnreadableAsync(cancellationToken).ConfigureAwait(false);
        if (unreadable.Count > 0)
        {
            return DescribeUnreadable(context, unreadable);
        }

        var unconfirmed = await ConfiguredClientCertificateTrustBootstrap.FindUnconfirmedAsync(documents, cancellationToken).ConfigureAwait(false);
        return unconfirmed.Count > 0
            ? DescribeUnconfirmed(context, unconfirmed)
            : HealthCheckResult.Healthy("The saved settings can be read.");
    }

    private static HealthCheckResult DescribeUnconfirmed(HealthCheckContext context, IReadOnlyList<string> profileIds)
    {
        var names = Shorten(profileIds);
        return new HealthCheckResult(
            context.Registration.FailureStatus,
            $"Client-certificate trust profiles were lost and created again from configuration: {names}. "
            + "Their saved revocations are gone, and mappings that an administrator had disabled are enabled again. "
            + "The profiles stay disabled until an administrator checks them and saves them as enabled.",
            data: new Dictionary<string, object> { [UnconfirmedTrustProfilesDataKey] = names });
    }

    private static HealthCheckResult DescribeUnreadable(HealthCheckContext context, IReadOnlyList<ConfigurationDocumentKey> unreadable)
    {
        var names = Shorten(unreadable.Select(static document => $"{document.Kind}/{document.Key}").ToArray());
        return new HealthCheckResult(
            context.Registration.FailureStatus,
            $"Saved settings cannot be read and are not in effect: {names}. "
            + "Restore the encryption key or the database backup, or save each setting again.",
            data: new Dictionary<string, object> { [UnreadableDataKey] = names });
    }

    private static string Shorten(IReadOnlyList<string> names)
    {
        var listed = string.Join(", ", names.Take(MaxNamesListed));
        return names.Count > MaxNamesListed ? $"{listed} and {names.Count - MaxNamesListed} more" : listed;
    }
}
