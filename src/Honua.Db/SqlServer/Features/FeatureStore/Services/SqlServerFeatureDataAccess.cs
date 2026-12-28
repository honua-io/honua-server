// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Security.Domain;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Db.SqlServer.Features.FeatureStore.Services;

internal sealed class SqlServerFeatureDataAccess
{
    private static readonly ActivitySource _activitySource = new("Honua.SqlServer.FeatureStore");

    private readonly ISqlServerConnectionFactory _connectionFactory;
    private readonly IOptions<SqlServerOptions> _options;
    private readonly ILogger<SqlServerFeatureDataAccess> _logger;

    public SqlServerFeatureDataAccess(
        ISqlServerConnectionFactory connectionFactory,
        IOptions<SqlServerOptions> options,
        ILogger<SqlServerFeatureDataAccess> logger)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal Func<bool> HasPrivateSecretsEndpoint { get; init; } = DefaultHasPrivateSecretsEndpoint;
    internal bool EditingEnabled => _options.Value.EnableTransactionalEditing && HasPrivateSecretsEndpoint();
    internal int CommandTimeout => _options.Value.CommandTimeoutSeconds;

    private static bool DefaultHasPrivateSecretsEndpoint()
        => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HONUA_AWS_SECRETS_VPCE_DNS"));

    internal Task<SqlConnection> OpenConnectionAsync(DataConnection connection, CancellationToken cancellationToken)
        => _connectionFactory.OpenForEditingAsync(connection, cancellationToken);

    public Task<ImmutableArray<Feature>> ExecuteSelectAsync(
        SqlServerLayerMapping mapping,
        ParameterizedQuery query,
        IReadOnlyList<string> attributeColumns,
        DataConnection? dataConnection,
        CancellationToken cancellationToken)
        => ExecuteSelectAsync(mapping, query, attributeColumns, new SqlServerConnectionTarget(dataConnection), cancellationToken);

    public async Task<ImmutableArray<Feature>> ExecuteSelectAsync(
        SqlServerLayerMapping mapping,
        ParameterizedQuery query,
        IReadOnlyList<string> attributeColumns,
        SqlServerConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
    {
        using var activity = _activitySource.StartActivity("sqlserver.feature.select");
        activity?.SetTag("layer.id", mapping.LayerId);

        try
        {
            await using var connection = await _connectionFactory.OpenAsync(connectionTarget, cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(connection, query);

            var features = ImmutableArray.CreateBuilder<Feature>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.IsDBNull(0))
                {
                    // objectid is a stable, non-null key contract. A NULL key would silently collapse
                    // distinct rows, so fail loud (mirrors MySQL/Postgres which read it with GetInt64).
                    throw new InvalidOperationException(
                        $"SQL Server select for layer {mapping.LayerId} returned a NULL object id (column '{mapping.PrimaryKeyColumn}'); object id must be a non-null key.");
                }

                var id = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
                byte[]? wkb = reader.IsDBNull(1) ? null : (byte[])reader.GetValue(1);

                var attrs = ImmutableDictionary<string, object?>.Empty.ToBuilder();
                for (var i = 2; i < reader.FieldCount; i++)
                {
                    // Map each attribute by its ACTUAL reader column name. The query builder may emit
                    // only the OutFields subset, so positional indexing against the full attributeColumns
                    // list would mislabel values (mirrors MySqlFeatureDataAccess.ReadAttributes).
                    var name = reader.GetName(i);
                    attrs[name] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }

                features.Add(Feature.Create(id, wkb, attrs.ToImmutable()));
            }

            activity?.SetStatus(ActivityStatusCode.Ok);
            return features.ToImmutable();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            SqlServerFeatureLog.QueryFailed(_logger, "select", mapping.LayerId);
            throw WrapException(mapping.LayerId, "select", ex);
        }
    }

    public Task<long> ExecuteCountAsync(
        SqlServerLayerMapping mapping,
        ParameterizedQuery query,
        DataConnection? dataConnection,
        CancellationToken cancellationToken)
        => ExecuteCountAsync(mapping, query, new SqlServerConnectionTarget(dataConnection), cancellationToken);

    public Task<long> ExecuteCountAsync(
        SqlServerLayerMapping mapping,
        ParameterizedQuery query,
        SqlServerConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
        => ExecuteOperationAsync(
            new SqlServerOperationContext { Operation = "count", Mapping = mapping, Query = query, ConnectionTarget = connectionTarget },
            RelationalFeatureStoreHelpers.ReadCountAsync,
            cancellationToken);

    public Task<FeatureExtent?> ExecuteExtentAsync(
        SqlServerLayerMapping mapping,
        ParameterizedQuery query,
        DataConnection? dataConnection,
        CancellationToken cancellationToken)
        => ExecuteExtentAsync(mapping, query, new SqlServerConnectionTarget(dataConnection), cancellationToken);

    public Task<FeatureExtent?> ExecuteExtentAsync(
        SqlServerLayerMapping mapping,
        ParameterizedQuery query,
        SqlServerConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
        => ExecuteOperationAsync(
            new SqlServerOperationContext { Operation = "extent", Mapping = mapping, Query = query, ConnectionTarget = connectionTarget },
            (cmd, ct) => RelationalFeatureStoreHelpers.ReadExtentAsync(cmd, mapping.Srid ?? 0, ct),
            cancellationToken);

    public Task<ImmutableArray<long>> ExecuteObjectIdsAsync(
        SqlServerLayerMapping mapping,
        ParameterizedQuery query,
        DataConnection? dataConnection,
        CancellationToken cancellationToken)
        => ExecuteObjectIdsAsync(mapping, query, new SqlServerConnectionTarget(dataConnection), cancellationToken);

    public Task<ImmutableArray<long>> ExecuteObjectIdsAsync(
        SqlServerLayerMapping mapping,
        ParameterizedQuery query,
        SqlServerConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
        => ExecuteOperationAsync(
            new SqlServerOperationContext { Operation = "objectids", Mapping = mapping, Query = query, ConnectionTarget = connectionTarget },
            RelationalFeatureStoreHelpers.ReadObjectIdsAsync,
            cancellationToken);

    private sealed class SqlServerOperationContext
    {
        public required string Operation { get; init; }
        public required SqlServerLayerMapping Mapping { get; init; }
        public required ParameterizedQuery Query { get; init; }
        public SqlServerConnectionTarget ConnectionTarget { get; init; }
    }

    private Task<TResult> ExecuteOperationAsync<TResult>(
        SqlServerOperationContext context,
        Func<SqlCommand, CancellationToken, Task<TResult>> execute,
        CancellationToken cancellationToken)
        => RelationalFeatureStoreHelpers.ExecuteQueryOperationAsync(
            new QueryOperationRequest<SqlConnection, SqlCommand, TResult>
            {
                ActivitySource = _activitySource,
                ActivityName = $"sqlserver.feature.{context.Operation}",
                LayerId = context.Mapping.LayerId,
                OpenConnection = ct => _connectionFactory.OpenAsync(context.ConnectionTarget, ct),
                CreateCommand = conn => CreateCommand(conn, context.Query),
                Execute = execute,
                LogFailure = _ => SqlServerFeatureLog.QueryFailed(_logger, context.Operation, context.Mapping.LayerId),
                WrapException = ex => WrapException(context.Mapping.LayerId, context.Operation, ex),
            },
            cancellationToken);

    internal const int CommandTimeoutErrorNumber = -2;

    internal static bool IsTimeoutErrorNumber(int errorNumber)
        => errorNumber == CommandTimeoutErrorNumber;

    internal static bool IsTimeoutException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException || HasTimeoutSqlError(current as SqlException))
            {
                return true;
            }
        }

        return false;
    }

    internal static Exception WrapException(int layerId, string operationType, Exception ex)
        => IsTimeoutException(ex)
            ? new TimeoutException(
                $"SQL Server {operationType} query timed out for layer {layerId}.", ex)
            : new InvalidOperationException(
                $"SQL Server {operationType} query failed for layer {layerId}.", ex);

    internal SqlCommand CreateCommand(SqlConnection connection, ParameterizedQuery query)
    {
        var command = connection.CreateCommand();
        command.CommandText = query.Sql;
        command.CommandTimeout = _options.Value.CommandTimeoutSeconds;

        for (var i = 0; i < query.WhereParameters.Count; i++)
        {
            var name = "@p" + i.ToString(CultureInfo.InvariantCulture);
            BindParameter(command, name, query.WhereParameters[i]);
        }

        SqlServerFeatureLog.QueryPrepared(_logger, query.WhereParameters.Count);
        return command;
    }

    private static bool HasTimeoutSqlError(SqlException? sqlException)
    {
        if (sqlException is null)
        {
            return false;
        }

        if (IsTimeoutErrorNumber(sqlException.Number))
        {
            return true;
        }

        for (var i = 0; i < sqlException.Errors.Count; i++)
        {
            if (IsTimeoutErrorNumber(sqlException.Errors[i].Number))
            {
                return true;
            }
        }

        return false;
    }

    private static void BindParameter(SqlCommand command, string name, object? rawValue)
    {
        if (rawValue is byte[] bytes)
        {
            command.Parameters.Add(name, SqlDbType.VarBinary, -1).Value = bytes;
            return;
        }

        if (rawValue is null && IsBinaryParameterPosition(command.CommandText, name))
        {
            command.Parameters.Add(name, SqlDbType.VarBinary, -1).Value = DBNull.Value;
            return;
        }

        command.Parameters.AddWithValue(name, rawValue ?? DBNull.Value);
    }

    private static bool IsBinaryParameterPosition(string sql, string parameterName)
    {
        var marker = "STGeomFromWKB(" + parameterName;
        var index = sql.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            var afterIndex = index + marker.Length;
            if (afterIndex < sql.Length && sql[afterIndex] is ',' or ')' or ' ' or '\t' or '\r' or '\n')
            {
                return true;
            }

            index = sql.IndexOf(marker, index + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
