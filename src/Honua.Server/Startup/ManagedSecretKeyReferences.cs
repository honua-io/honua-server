// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Guardrails.Domain;
using Npgsql;

namespace Honua.Server.Startup;

internal sealed class ManagedSecretKeyReferences
{
    public HashSet<Guid> KeyIds { get; } = [];
    public bool HasExecutionJobs { get; private set; }

    public static async Task<ManagedSecretKeyReferences> ReadAsync(
        NpgsqlDataSource dataSource, JobStoreDatabase database, CancellationToken token)
    {
        var result = new ManagedSecretKeyReferences();
        foreach (var table in new[] { "configuration_documents", "configuration_document_revisions", "security_tokens" })
        {
            await result.ReadHeadersAsync(dataSource, $"""
                SELECT DISTINCT substring(payload from 1 for 20)
                FROM {database.Table(table)}
                WHERE payload IS NOT NULL
                """, token).ConfigureAwait(false);
        }

        await result.ReadHeadersAsync(dataSource, $"""
            SELECT DISTINCT translate(left(protected_value, 28), '-_', '+/')
            FROM {database.Table("operation_secrets")}
            """, token).ConfigureAwait(false);

        await result.ReadHeadersAsync(dataSource, $$"""
            SELECT DISTINCT translate(substr(protected_value, 5, 28), '-_', '+/')
            FROM {{database.Table(ExecutionJobRow.TableName)}}
            CROSS JOIN LATERAL (VALUES
                (record #>> '{audit,submitterSecurityContextSeal}'),
                (record #>> ARRAY['spec', 'parameters', '{{ExecutionJobSecretParameters.JobToken}}']),
                (record #>> ARRAY['spec', 'parameters', '{{ExecutionJobSecretParameters.RedemptionCode}}'])
            ) AS protected(protected_value)
            WHERE protected_value LIKE 'dp1:%'
            """, token).ConfigureAwait(false);
        var definitions = database.Table("workflow_definitions");
        var runs = database.Table("workflow_runs");
        var proposals = database.Table("operation_proposals");
        foreach (var select in new[]
        {
            $"SELECT record ->> 'authorSecurityContextSeal' AS seal FROM {definitions}",
            $"SELECT record #>> '{{audit,submitterSecurityContextSeal}}' AS seal FROM {runs}",
            $"""
                SELECT CASE WHEN pg_input_is_valid(record ->> 'executionPayload', 'json') THEN
                    (record ->> 'executionPayload')::json ->> 'submitterSecurityContextSeal'
                END AS seal FROM {proposals} WHERE kind = '{nameof(OperationClass.Geoprocess)}'
                """,
        })
        {
            await result.ReadHeadersAsync(dataSource, $"""
                SELECT DISTINCT translate(substr(seal, 5, 28), '-_', '+/')
                FROM ({select}) AS authority
                WHERE seal LIKE 'dp1:%'
                """, token).ConfigureAwait(false);
        }

        await using var jobs = dataSource.CreateCommand($"SELECT EXISTS (SELECT 1 FROM {database.Table(ExecutionJobRow.TableName)})");
        try
        {
            result.HasExecutionJobs = (bool)(await jobs.ExecuteScalarAsync(token).ConfigureAwait(false))!;
        }
        catch (PostgresException error) when (MissingTable(error))
        {
            // Preflight also runs before a fresh database has any migrations.
        }

        return result;
    }

    private async Task ReadHeadersAsync(NpgsqlDataSource dataSource, string sql, CancellationToken token)
    {
        try
        {
            await using var command = dataSource.CreateCommand(sql);
            await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var headerIsText = rows.GetFieldType(0) == typeof(string);
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                var header = headerIsText
                    ? Convert.FromBase64String(rows.GetString(0))
                    : rows.GetFieldValue<byte[]>(0);
                // ASP.NET Core Data Protection prefixes each payload with a magic header and its key id.
                ReadOnlySpan<byte> magic = [0x09, 0xf0, 0xc9, 0xf0];
                if (header.Length < 20 || !header.AsSpan().StartsWith(magic))
                {
                    throw new InvalidOperationException("A protected record has an invalid data protection header.");
                }

                KeyIds.Add(new Guid(header.AsSpan(4, 16)));
            }
        }
        catch (PostgresException error) when (MissingTable(error))
        {
            // Preflight also runs before a fresh database has any migrations.
        }
    }

    private static bool MissingTable(PostgresException error)
        => error.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName;
}
