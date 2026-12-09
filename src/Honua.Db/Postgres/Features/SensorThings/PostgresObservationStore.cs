// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.SensorThings;

internal sealed partial class PostgresObservationStore : ISensorThingsEntityStore
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly IDatabaseSchemaGuard _schemaGuard;
    private readonly string _sensingMigration;
    private readonly ISchemaContext? _schemaContext;
    private readonly string? _configuredSchema;
    private readonly IConfiguration? _configuration;
    private readonly ITenantContext? _tenantContext;

    public PostgresObservationStore(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        IDatabaseSchemaGuard schemaGuard,
        PostgresCoreSchemaMigrationManifest migrations,
        string? schemaName = null,
        ISchemaContext? schemaContext = null,
        IConfiguration? configuration = null,
        ITenantContext? tenantContext = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _schemaGuard = schemaGuard ?? throw new ArgumentNullException(nameof(schemaGuard));
        ArgumentNullException.ThrowIfNull(migrations);
        _sensingMigration = migrations.SensorThingsSensingMigration
            ?? throw new ArgumentException("The sensing migration identity must be supplied by application composition.", nameof(migrations));
        _configuredSchema = schemaName;
        _schemaContext = schemaContext;
        _configuration = configuration;
        _tenantContext = tenantContext;
    }

    private Task VerifySchemaFloorAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
        _schemaGuard.VerifyRequirementAsync(
            connection,
            DatabaseSchemaRequirement.SensorThings,
            cancellationToken);

    private static void AddFilterParameters(NpgsqlCommand command, IReadOnlyList<object?> parameters)
    {
        for (var i = 0; i < parameters.Count; i++)
        {
            var name = "p" + i.ToString(CultureInfo.InvariantCulture);
            switch (parameters[i])
            {
                case null:
                    command.Parameters.AddWithValue(name, DBNull.Value);
                    break;
                case long integer:
                    command.Parameters.AddWithValue(name, NpgsqlDbType.Bigint, integer);
                    break;
                case double number:
                    command.Parameters.AddWithValue(name, NpgsqlDbType.Double, number);
                    break;
                case string text:
                    command.Parameters.AddWithValue(name, NpgsqlDbType.Text, text);
                    break;
                case DateTimeOffset instant:
                    command.Parameters.AddWithValue(name, NpgsqlDbType.TimestampTz, instant);
                    break;
                default:
                    command.Parameters.AddWithValue(name, parameters[i]!);
                    break;
            }
        }
    }

    private static async Task<bool> ExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string table,
        long id,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT 1 FROM {table} WHERE id = @id", connection, transaction);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Bigint, id);
        return await ExecuteCatalogScalarAsync(command, cancellationToken).ConfigureAwait(false) is not null;
    }

    private static Task<NpgsqlDataReader> ExecuteCatalogReaderAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        // codeql[cs/sql-injection]: schema identifiers are allow-listed
        // (\A[A-Za-z_][A-Za-z0-9_]{0,62}\z) and quoted by NpgsqlCommandBuilder before
        // interpolation. X-Honua-Test-Schema is rejected by that same pattern before it
        // is stored. Table and sequence names are compile-time catalog identifiers.
        // $filter and $orderby values are bound as parameters.
        return command.ExecuteReaderAsync(cancellationToken);
    }

    private static Task<object?> ExecuteCatalogScalarAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        // codeql[cs/sql-injection]: see ExecuteCatalogReaderAsync. The command text is
        // the same allow-listed identifier shape; values stay in parameters.
        return command.ExecuteScalarAsync(cancellationToken);
    }

    private static Task<int> ExecuteCatalogNonQueryAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        // codeql[cs/sql-injection]: see ExecuteCatalogReaderAsync. The command text is
        // the same allow-listed identifier shape; values stay in parameters.
        return command.ExecuteNonQueryAsync(cancellationToken);
    }
}
