// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace Honua.Db.Oracle.Features.FeatureStore.Services;

internal sealed class OracleFeatureDataAccess
{
    internal const int MaxWkbBlobBytes = 64 * 1024 * 1024;
    private static readonly ActivitySource _activitySource = new("Honua.Oracle.FeatureStore");

    private readonly IOracleConnectionFactory _connectionFactory;
    private readonly IOptions<OracleOptions> _options;
    private readonly ILogger<OracleFeatureDataAccess> _logger;

    public OracleFeatureDataAccess(
        IOracleConnectionFactory connectionFactory,
        IOptions<OracleOptions> options,
        ILogger<OracleFeatureDataAccess> logger)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<ImmutableArray<Feature>> ExecuteSelectAsync(
        OracleLayerMapping mapping,
        ParameterizedQuery query,
        IReadOnlyList<string> attributeColumns,
        DataConnection? dataConnection,
        CancellationToken cancellationToken)
        => ExecuteSelectAsync(mapping, query, attributeColumns, new OracleConnectionTarget(dataConnection), cancellationToken);

    public async Task<ImmutableArray<Feature>> ExecuteSelectAsync(
        OracleLayerMapping mapping,
        ParameterizedQuery query,
        IReadOnlyList<string> attributeColumns,
        OracleConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
    {
        using var activity = _activitySource.StartActivity("oracle.feature.select");
        activity?.SetTag("db.system", "oracle");
        activity?.SetTag("db.operation", "select");
        activity?.SetTag("layer.id", mapping.LayerId);

        try
        {
            await using var connection = await _connectionFactory.OpenAsync(connectionTarget, cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(connection, query);

            var features = ImmutableArray.CreateBuilder<Feature>();
            await using var reader = await ExecuteReaderAsync(command, cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Do not fabricate a 0 object id for a NULL primary key: that silently collapses
                // distinct rows onto OBJECTID 0 and breaks identity-based protocol operations.
                // Fail loud instead, matching the MySQL/Postgres providers (which read the key
                // directly and surface a NULL as an error).
                var id = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
                var wkb = reader.IsDBNull(1) ? null : ReadWkb(reader, 1);

                var attrs = ImmutableDictionary<string, object?>.Empty.ToBuilder();
                for (var i = 2; i < reader.FieldCount; i++)
                {
                    // Map each attribute by its ACTUAL reader column name. The builder filters the
                    // SELECT list by OutFields, so the reader can return fewer (and differently
                    // ordered) columns than the full attributeColumns list; positional mapping
                    // against that list would mislabel values.
                    var name = reader.GetName(i);
                    attrs[name] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }

                features.Add(Feature.Create(id, wkb, attrs.ToImmutable()));
            }

            return features.ToImmutable();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            OracleFeatureLog.QueryFailed(_logger, "select", mapping.LayerId, ex);
            throw WrapException(mapping.LayerId, "select", ex);
        }
    }

    public Task<long> ExecuteCountAsync(
        OracleLayerMapping mapping,
        ParameterizedQuery query,
        DataConnection? dataConnection,
        CancellationToken cancellationToken)
        => ExecuteCountAsync(mapping, query, new OracleConnectionTarget(dataConnection), cancellationToken);

    public async Task<long> ExecuteCountAsync(
        OracleLayerMapping mapping,
        ParameterizedQuery query,
        OracleConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
    {
        using var activity = _activitySource.StartActivity("oracle.feature.count");
        activity?.SetTag("db.system", "oracle");
        activity?.SetTag("db.operation", "count");
        activity?.SetTag("layer.id", mapping.LayerId);

        try
        {
            await using var connection = await _connectionFactory.OpenAsync(connectionTarget, cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(connection, query);

            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (result is null || result is DBNull)
            {
                return 0L;
            }

            return Convert.ToInt64(result, CultureInfo.InvariantCulture);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            OracleFeatureLog.QueryFailed(_logger, "count", mapping.LayerId, ex);
            throw WrapException(mapping.LayerId, "count", ex);
        }
    }

    public Task<FeatureExtent?> ExecuteExtentAsync(
        OracleLayerMapping mapping,
        ParameterizedQuery query,
        DataConnection? dataConnection,
        CancellationToken cancellationToken)
        => ExecuteExtentAsync(mapping, query, new OracleConnectionTarget(dataConnection), cancellationToken);

    public async Task<FeatureExtent?> ExecuteExtentAsync(
        OracleLayerMapping mapping,
        ParameterizedQuery query,
        OracleConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
    {
        using var activity = _activitySource.StartActivity("oracle.feature.extent");
        activity?.SetTag("db.system", "oracle");
        activity?.SetTag("db.operation", "extent");
        activity?.SetTag("layer.id", mapping.LayerId);

        try
        {
            await using var connection = await _connectionFactory.OpenAsync(connectionTarget, cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(connection, query);

            await using var reader = await ExecuteReaderAsync(command, cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3))
            {
                return null;
            }

            var minX = Convert.ToDouble(reader.GetValue(0), CultureInfo.InvariantCulture);
            var minY = Convert.ToDouble(reader.GetValue(1), CultureInfo.InvariantCulture);
            var maxX = Convert.ToDouble(reader.GetValue(2), CultureInfo.InvariantCulture);
            var maxY = Convert.ToDouble(reader.GetValue(3), CultureInfo.InvariantCulture);
            if (!double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY))
            {
                return null;
            }

            return FeatureExtent.Create(minX, minY, maxX, maxY, mapping.Srid ?? 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            OracleFeatureLog.QueryFailed(_logger, "extent", mapping.LayerId, ex);
            throw WrapException(mapping.LayerId, "extent", ex);
        }
    }

    public Task<ImmutableArray<long>> ExecuteObjectIdsAsync(
        OracleLayerMapping mapping,
        ParameterizedQuery query,
        DataConnection? dataConnection,
        CancellationToken cancellationToken)
        => ExecuteObjectIdsAsync(mapping, query, new OracleConnectionTarget(dataConnection), cancellationToken);

    public async Task<ImmutableArray<long>> ExecuteObjectIdsAsync(
        OracleLayerMapping mapping,
        ParameterizedQuery query,
        OracleConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
    {
        using var activity = _activitySource.StartActivity("oracle.feature.objectids");
        activity?.SetTag("db.system", "oracle");
        activity?.SetTag("db.operation", "objectids");
        activity?.SetTag("layer.id", mapping.LayerId);

        try
        {
            await using var connection = await _connectionFactory.OpenAsync(connectionTarget, cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(connection, query);

            var ids = ImmutableArray.CreateBuilder<long>();
            await using var reader = await ExecuteReaderAsync(command, cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0))
                {
                    ids.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture));
                }
            }

            return ids.ToImmutable();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            OracleFeatureLog.QueryFailed(_logger, "objectids", mapping.LayerId, ex);
            throw WrapException(mapping.LayerId, "objectids", ex);
        }
    }

    internal static Exception WrapException(int layerId, string operationType, Exception ex)
        => IsTimeoutException(ex)
            ? new TimeoutException(
                $"Oracle {operationType} query timed out for layer {layerId}.", ex)
            : new InvalidOperationException(
                $"Oracle {operationType} query failed for layer {layerId}.", ex);

    private static bool IsTimeoutException(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException or OracleException { Number: 1013 })
            {
                return true;
            }
        }

        return false;
    }

    // An unconstrained NUMBER can hold up to 40 significant digits, more than System.Decimal.
    // Without suppression the driver throws on such a value and fails the whole page; with it
    // the value is rounded to the nearest decimal.
    private static async Task<OracleDataReader> ExecuteReaderAsync(OracleCommand command, CancellationToken cancellationToken)
    {
        var reader = (OracleDataReader)await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        reader.SuppressGetDecimalInvalidCastException = true;
        return reader;
    }

    private OracleCommand CreateCommand(OracleConnection connection, ParameterizedQuery query)
    {
        var command = connection.CreateCommand();
        // BindByName is required for the colon-prefixed :p<N> placeholders the builder emits;
        // ODP.NET binds positionally by default, which would silently mis-order parameters.
        command.BindByName = true;
        command.CommandText = query.Sql;
        command.CommandTimeout = _options.Value.CommandTimeoutSeconds;

        for (var i = 0; i < query.WhereParameters.Count; i++)
        {
            var name = "p" + i.ToString(CultureInfo.InvariantCulture);
            var value = query.WhereParameters[i] ?? DBNull.Value;
            command.Parameters.Add(new OracleParameter(name, value));
        }

        OracleFeatureLog.QueryPrepared(_logger, query.WhereParameters.Count);
        return command;
    }

    private static byte[]? ReadWkb(OracleDataReader reader, int ordinal)
    {
        // SDO_UTIL.TO_WKBGEOMETRY returns a BLOB; ODP.NET surfaces it as OracleBlob when the
        // default LOB fetch size is in effect. Materialize the bytes eagerly so the caller
        // (which formats into protocol responses) does not need to know about the LOB stream.
        var raw = reader.GetValue(ordinal);
        return DecodeWkbValue(raw, ordinal);
    }

    internal static byte[]? DecodeWkbValue(object raw, int ordinal)
        => raw switch
        {
            byte[] bytes => bytes,
            OracleBlob blob => ReadBlob(blob),
            DBNull => null,
            _ => throw new InvalidOperationException(
                $"Unexpected WKB value type at ordinal {ordinal}: {raw.GetType().FullName}. " +
                $"Expected byte[] or OracleBlob. This may indicate an SDO_UTIL.TO_WKBGEOMETRY " +
                $"conversion failure on the server or a driver upgrade regression.")
        };

    private static byte[] ReadBlob(OracleBlob blob)
    {
        using (blob)
        {
            return ReadBoundedBytes(blob.Read, blob.Length, MaxWkbBlobBytes);
        }
    }

    internal static byte[] ReadBoundedBytes(Func<byte[], int, int, int> read, long length, int maxBytes)
    {
        if (length < 0 || length > maxBytes)
        {
            throw new InvalidOperationException(
                $"Oracle WKB BLOB size {length} exceeds the {maxBytes}-byte limit.");
        }

        if (length == 0)
        {
            return [];
        }

        var buffer = new byte[length];
        var offset = 0;
        while (offset < buffer.Length)
        {
            var count = read(buffer, offset, buffer.Length - offset);
            if (count <= 0)
            {
                break;
            }

            offset += count;
        }

        if (offset == buffer.Length)
        {
            return buffer;
        }

        var trimmed = new byte[offset];
        Array.Copy(buffer, trimmed, offset);
        return trimmed;
    }
}
