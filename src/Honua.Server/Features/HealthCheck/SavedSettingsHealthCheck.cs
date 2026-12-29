// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Server.Features.Infrastructure.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Honua.Server.Features.HealthCheck;

// The server keeps answering without a setting it cannot decrypt, so this degrades the roll-up and never fails readiness.
internal sealed class SavedSettingsHealthCheck(IServiceProvider services) : IHealthCheck
{
    public const string CheckName = "saved-settings";
    public const string UnreadableDataKey = "unreadable";

    private static readonly string[] _kinds =
    [
        "agent-authority-ceiling",
        "client-certificate-trust",
        "client-certificate-trust-configured",
        "oidc-provider",
        "rate-limit-policy",
        "runtime-cors",
        "runtime-server-settings",
    ];

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (services.GetService<NpgsqlDataSource>() is null)
        {
            return HealthCheckResult.Healthy("Settings are not saved in a database.");
        }

        var unreadable = await services.GetRequiredService<PostgresConfigurationDocuments>()
            .FindUnreadableAsync(_kinds, cancellationToken).ConfigureAwait(false);
        if (unreadable.Count == 0)
        {
            return HealthCheckResult.Healthy("The saved settings can be read.");
        }

        var names = unreadable.Select(static document => $"{document.Kind}/{document.Key}").ToArray();
        return new HealthCheckResult(
            context.Registration.FailureStatus,
            $"Saved settings cannot be decrypted and are not in effect: {string.Join(", ", names)}. "
            + "Restore the encryption key or the database backup, or save each setting again.",
            data: new Dictionary<string, object> { [UnreadableDataKey] = names });
    }
}
