// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    // Without a service name the layer is changed in the one service that publishes it.
    private async Task<string?> ResolveServiceToEnableAsync(
        NpgsqlTransaction transaction,
        (int LayerId, string? ServiceName) target,
        CancellationToken cancellationToken)
    {
        var service = string.IsNullOrWhiteSpace(target.ServiceName)
            ? await FindOnlyPublishingServiceAsync(transaction, target.LayerId, cancellationToken).ConfigureAwait(false)
            : NormalizeServiceName(target.ServiceName);
        if (service is not null)
        {
            await ValidateTenantAccessAsync(service, null, null, cancellationToken).ConfigureAwait(false);
        }

        return service;
    }

    private async Task<string?> FindOnlyPublishingServiceAsync(
        NpgsqlTransaction transaction,
        int layerId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT DISTINCT service_name
            FROM {ServiceLayersTable}
            WHERE layer_id = @layerId
            ORDER BY service_name;
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@layerId", layerId);
        var services = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                services.Add(reader.GetString(0));
            }
        }

        return services.Count switch
        {
            0 => null,
            1 => services[0],
            _ => throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                $"Layer {layerId} is published in more than one service; pass serviceName to choose one.",
                layerId),
        };
    }
}
