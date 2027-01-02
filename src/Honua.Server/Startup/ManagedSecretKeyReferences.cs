// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.Guardrails.Domain;
using Npgsql;

namespace Honua.Server.Startup;

internal enum SavedSettingCopy
{
    Current,
    History
}

internal readonly record struct DamagedSetting(SavedSettingCopy Copy, string Kind, string Key);

internal sealed class ManagedSecretKeyReferences(NpgsqlDataSource dataSource)
{
    private const int HeaderLength = 20;

    private static readonly (SavedSettingCopy Copy, string Table)[] _settingTables =
    [
        (SavedSettingCopy.Current, "configuration_documents"),
        (SavedSettingCopy.History, "configuration_document_revisions")
    ];

    public HashSet<Guid> KeyIds { get; } = [];
    public HashSet<DamagedSetting> DamagedSettings { get; } = [];
    public bool HasExecutionJobs { get; private set; }

    public static async Task<ManagedSecretKeyReferences> ReadAsync(
        NpgsqlDataSource dataSource, JobStoreDatabase database, CancellationToken token)
    {
        var result = new ManagedSecretKeyReferences(dataSource);
        foreach (var (copy, table) in _settingTables)
        {
            await result.ReadRowsAsync($"""
                SELECT DISTINCT kind, key, substring(payload from 1 for {HeaderLength})
                FROM {database.Table(table)}
                WHERE payload IS NOT NULL
                """, row => result.AddSetting(new(copy, row.GetString(0), row.GetString(1)), row.GetFieldValue<byte[]>(2)),
                token).ConfigureAwait(false);
        }

        foreach (var sql in HeaderQueries(database))
        {
            await result.ReadRowsAsync(sql, row =>
            {
                var header = row.GetFieldType(0) == typeof(string)
                    ? Convert.FromBase64String(row.GetString(0))
                    : row.GetFieldValue<byte[]>(0);
                result.AddHeader(header);
            }, token).ConfigureAwait(false);
        }

        var proposals = database.Table("operation_proposals");
        await result.ReadRowsAsync($"""
            SELECT record ->> 'executionPayload' FROM {proposals}
            WHERE kind = '{nameof(OperationClass.Geoprocess)}' AND record ->> 'executionPayload' IS NOT NULL
            """, row => result.ReadProposal(row.GetString(0)), token).ConfigureAwait(false);
        await result.ReadRowsAsync($"SELECT EXISTS (SELECT 1 FROM {database.Table(ExecutionJobRow.TableName)})",
            row => result.HasExecutionJobs = row.GetBoolean(0), token).ConfigureAwait(false);
        return result;
    }

    private static IEnumerable<string> HeaderQueries(JobStoreDatabase database)
    {
        yield return $"""
            SELECT DISTINCT substring(payload from 1 for {HeaderLength})
            FROM {database.Table("security_tokens")}
            WHERE payload IS NOT NULL
            """;

        yield return $"""
            SELECT DISTINCT translate(left(protected_value, 28), '-_', '+/')
            FROM {database.Table("operation_secrets")}
            """;

        yield return $$"""
            SELECT DISTINCT translate(substr(protected_value, 5, 28), '-_', '+/')
            FROM {{database.Table(ExecutionJobRow.TableName)}}
            CROSS JOIN LATERAL (VALUES
                (record #>> '{audit,submitterSecurityContextSeal}'),
                (record #>> '{audit,customCodeOwnerScopeSeal}'),
                (record #>> ARRAY['spec', 'parameters', '{{ExecutionJobSecretParameters.JobToken}}']),
                (record #>> ARRAY['spec', 'parameters', '{{ExecutionJobSecretParameters.RedemptionCode}}'])
            ) AS protected(protected_value)
            WHERE protected_value LIKE 'dp1:%'
            """;
        foreach (var select in new[]
        {
            $"SELECT record ->> 'authorSecurityContextSeal' AS seal FROM {database.Table("workflow_definitions")}",
            $"SELECT record #>> '{{audit,submitterSecurityContextSeal}}' AS seal FROM {database.Table("workflow_runs")}"
        })
        {
            yield return $"""
                SELECT DISTINCT translate(substr(seal, 5, 28), '-_', '+/')
                FROM ({select}) AS authority
                WHERE seal LIKE 'dp1:%'
                """;
        }
    }

    private void ReadProposal(string payload)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            // Proposal execution payloads may also contain opaque text.
            return;
        }

        using (document)
        {
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("submitterSecurityContextSeal", out var member) &&
                member.ValueKind == JsonValueKind.String && member.GetString() is { } seal &&
                seal.StartsWith("dp1:", StringComparison.Ordinal))
            {
                var header = seal.Substring(4, Math.Min(seal.Length - 4, 28));
                AddHeader(Convert.FromBase64String(header.Replace('-', '+').Replace('_', '/')));
            }
        }
    }

    // A damaged header names no key, so it says nothing about whether the key ring is the right one.
    private void AddSetting(DamagedSetting candidate, byte[] header)
    {
        if (!TryAddHeader(header))
        {
            DamagedSettings.Add(candidate);
        }
    }

    private void AddHeader(byte[] header)
    {
        if (!TryAddHeader(header))
        {
            throw new InvalidOperationException("A protected record has an invalid data protection header.");
        }
    }

    private bool TryAddHeader(byte[] header)
    {
        // ASP.NET Core Data Protection prefixes each payload with a magic header and its key id.
        ReadOnlySpan<byte> magic = [0x09, 0xf0, 0xc9, 0xf0];
        if (header.Length < HeaderLength || !header.AsSpan().StartsWith(magic))
        {
            return false;
        }

        KeyIds.Add(new Guid(header.AsSpan(magic.Length, 16)));
        return true;
    }

    private async Task ReadRowsAsync(string sql, Action<NpgsqlDataReader> read, CancellationToken token)
    {
        try
        {
            await using var command = dataSource.CreateCommand(sql);
            await using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                read(rows);
            }
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
        {
            // Preflight also runs before a fresh database has any migrations.
        }
    }
}
