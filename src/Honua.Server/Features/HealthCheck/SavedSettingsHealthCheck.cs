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
    private const int MaxNamesListed = 20;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (services.GetService<NpgsqlDataSource>() is null)
        {
            return HealthCheckResult.Healthy("Settings are not saved in a database.");
        }

        var unreadable = await services.GetRequiredService<PostgresConfigurationDocuments>()
            .FindUnreadableAsync(cancellationToken).ConfigureAwait(false);
        if (unreadable.Count == 0)
        {
            return HealthCheckResult.Healthy("The saved settings can be read.");
        }

        var names = string.Join(", ", unreadable.Take(MaxNamesListed).Select(static document => $"{document.Kind}/{document.Key}"));
        if (unreadable.Count > MaxNamesListed)
        {
            names += $" and {unreadable.Count - MaxNamesListed} more";
        }

        return new HealthCheckResult(
            context.Registration.FailureStatus,
            $"Saved settings cannot be read and are not in effect: {names}. "
            + "Restore the encryption key or the database backup, or save each setting again.",
            data: new Dictionary<string, object> { [UnreadableDataKey] = names });
    }
}
