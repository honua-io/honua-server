// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Honua.ControlPlane;

internal sealed partial class PostgresOperationProposalStore
{
    public async Task<IReadOnlyList<OperationProposal>> ListEndedAsync(EndedProposalQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {SelectColumns} FROM {_proposals}
            WHERE NOT active AND record->>'status' = @status AND (@kind::text IS NULL OR kind = @kind)
                AND (@requested_by::text IS NULL OR lower(record->>'requestedBy') = lower(@requested_by))
                AND (@any_owner OR record->>'tenantId' = @tenant_id
                    OR (@includes_unowned AND btrim(COALESCE(record->>'tenantId', '')) = ''))
            ORDER BY updated_at DESC
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("status", NpgsqlDbType.Text, ((int)query.Status).ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, query.Limit);
        AddKind(command, query.Kind);
        AddText(command, "requested_by", query.RequestedBy);
        AddText(command, "tenant_id", query.Owner?.TenantId);
        command.Parameters.AddWithValue("any_owner", NpgsqlDbType.Boolean, query.Owner is null);
        command.Parameters.AddWithValue("includes_unowned", NpgsqlDbType.Boolean, query.Owner?.IncludesUnowned ?? false);
        return await ListAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static void AddKind(NpgsqlCommand command, OperationClass? kind)
        => AddText(command, "kind", kind?.ToString());

    private static void AddText(NpgsqlCommand command, string name, string? value)
        => command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = value ?? (object)DBNull.Value });

    private Task<List<OperationProposal>> ListAsync(NpgsqlCommand command, CancellationToken cancellationToken)
        => _database.ExecuteAsync(
            async (connection, _, token) =>
            {
                command.Connection = connection;
                var proposals = new List<OperationProposal>();
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    proposals.Add(Read(reader));
                }

                return proposals;
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);
}
