// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed class PostgresFeatureLayerCopyService(
    FeatureProviderQueryRouter router,
    IAdoNetDatabaseConnectionProvider connections,
    IMetadataV2GraphStore metadata,
    ILayerPublishingService publisher,
    IFieldMaskSource? fieldMasks = null) : IFeatureLayerCopyService
{
    private readonly string _layersTable = publisher is Features.Admin.PostgreSqlLayerPublishingService pgPublisher
        ? pgPublisher.LayersTable
        : SchemaSearchPath.QualifyTable("layers", PostgresSchemaConfiguration.DefaultMetadataSchema);
    private readonly PostgresSchemaConfiguration _schemaConfiguration = publisher is Features.Admin.PostgreSqlLayerPublishingService pgPublisher
        ? pgPublisher.SchemaConfiguration
        : new PostgresSchemaConfiguration(
            PostgresSchemaConfiguration.DefaultMetadataSchema,
            PostgresSchemaConfiguration.DefaultDataSchema,
            [PostgresSchemaConfiguration.DefaultDataSchema, "public"]);
    public async Task<FeatureLayerCopyResult> CopyAsync(int sourceLayerId, string targetLayerName,
        FeatureQuery query, string operationId, long maxBytes, CancellationToken cancellationToken)
    {
        if (JobSecurityScope.Current is { Submitter: null })
        {
            throw new UnauthorizedAccessException("Feature copy requires the submitting caller's security context.");
        }
        var snapshot = await metadata.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resource = ResolveFeatureResource(snapshot, sourceLayerId);
        var tenantId = JobSecurityScope.Current?.Submitter?.TenantId;
        var publication = snapshot.Graph.Publications.FirstOrDefault(publication =>
            publication.ResourceId == resource.Metadata.Id && snapshot.IsRoutable(publication)
            && snapshot.ResolveStorageLayerId(publication, resource) == sourceLayerId
            && snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var candidateService)
            && MetadataV2TenantVisibility.IsVisibleToTenant(publication, resource, candidateService, tenantId))
            ?? throw new UnauthorizedAccessException("Source layer is not accessible to the submitting tenant.");
        var service = snapshot.Index.ServicesById[publication.ServiceId];
        var serviceName = service.Metadata.Name;
        var prepared = await PrepareCopyTableAsync(
            new CopyTableSetup
            {
                OperationId = operationId,
                SourceLayerId = sourceLayerId,
                TenantId = tenantId,
                Snapshot = snapshot
            },
            cancellationToken).ConfigureAwait(false);
        if (prepared.Existing is { } existingCopy)
        {
            return existingCopy;
        }

        var (connectionOwner, connection, schema, table, connectionString) = prepared.Created!.Value;
        await using var _ = connectionOwner;
        var reader = await router.ResolveReaderAsync(snapshot, service, resource, publication,
            sourceLayerId, FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false);
        var source = reader as IStreamingFeatureStore
            ?? throw new InvalidOperationException("Source provider does not support streaming copy.");
        var srid = resource.Spatial?.SpatialReference?.ResolveSrid()
            ?? throw new InvalidOperationException("Source layer has no spatial reference.");
        var geometryField = resource.FindPrimaryGeometryField()?.Name ?? "geometry";
        var masked = fieldMasks is null ? [] : await fieldMasks.ResolveAsync(resource, cancellationToken).ConfigureAwait(false);
        // Keep field references valid while representing redacted values as NULL.
        // The primary key is populated from the canonical feature identity below.
        var schemaFields = resource.SchemaFields.Select(f =>
            masked.Contains(f.Name, StringComparer.OrdinalIgnoreCase) && !f.SemanticRoles.Contains("id.primary", StringComparer.OrdinalIgnoreCase)
                ? f with { Nullable = true }
                : f).ToArray();
        var fields = schemaFields.Where(f => f.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)).ToArray();
        var primary = ResolvePrimaryKeyFieldName(fields);
        var qualified = SqlIdentifier.QuoteIdentifier(schema) + "." + SqlIdentifier.QuoteIdentifier(table);
        // A source with exact fields is copied as an exact layer; its DateTime fields then use a
        // zone-less column so the exact republish keeps them DateTime rather than TimestampOffset.
        var exactCopy = fields.Any(f => f.Type is MetadataV2FieldType.Decimal or MetadataV2FieldType.TimestampOffset);
        var columnDefinitions = fields.Select(f => SqlIdentifier.QuoteIdentifier(f.Name) + " "
            + (exactCopy && f.Type == MetadataV2FieldType.DateTime ? "timestamp without time zone" : SqlType(f))
            + (f.Nullable ? "" : " NOT NULL"));
        var ddl = $"CREATE TABLE {qualified} ({string.Join(",", columnDefinitions)}, {SqlIdentifier.QuoteIdentifier(geometryField)} geometry, "
            + $"PRIMARY KEY ({SqlIdentifier.QuoteIdentifier(primary)}), CHECK (ST_SRID({SqlIdentifier.QuoteIdentifier(geometryField)}) = {srid.ToString(CultureInfo.InvariantCulture)}))";
        long count = 0;
        long bytes = 0;
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using (var create = new NpgsqlCommand(ddl + "; " + ImportTableOwnership.MarkSql(schema, table), connection, transaction))
            {
                await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            var columns = string.Join(",", fields.Select(f => SqlIdentifier.QuoteIdentifier(f.Name)));
            var projected = string.Join(",", fields.Select(f => "r." + SqlIdentifier.QuoteIdentifier(f.Name)));
            await using var insert = new NpgsqlCommand(
                $"INSERT INTO {qualified} ({columns},{SqlIdentifier.QuoteIdentifier(geometryField)}) SELECT {projected}, ST_GeomFromWKB(@geometry,@srid) "
                + $"FROM jsonb_populate_record(NULL::{qualified}, @attributes) r", connection, transaction);
            insert.Parameters.Add("geometry", NpgsqlDbType.Bytea);
            insert.Parameters.AddWithValue("srid", srid);
            insert.Parameters.Add("attributes", NpgsqlDbType.Jsonb);
            // Selection, permanent filters, RLS, field masking and geometry ordinates
            // remain owned by the canonical reader. No source table SQL is duplicated.
            var copyQuery = query with { IncludeZ = true, IncludeM = true, OutputSrid = srid };
            await foreach (var feature in UnsupportedWhereSelection.Explain(
                source.StreamFeaturesAsync(sourceLayerId, copyQuery, cancellationToken),
                copyQuery.SqlFilter is null ? query.Where : null,
                cancellationToken).ConfigureAwait(false))
            {
                var attributes = feature.Attributes.ToDictionary(kv => kv.Key,
                    kv => kv.Value is byte[] binary ? (object)("\\x" + Convert.ToHexString(binary)) : kv.Value);
                if (exactCopy) StoreUtcWallClockDateTimes(attributes, fields);

                attributes.TryAdd(primary, feature.Id);
                var json = JsonSerializer.Serialize(attributes, FeatureAttributesJsonContext.Default.DictionaryStringObject);
                bytes += Encoding.UTF8.GetByteCount(json) + (feature.Geometry?.Length ?? 0);
                if (bytes > maxBytes)
                {
                    throw new InvalidOperationException("Feature copy exceeds the configured byte limit.");
                }
                insert.Parameters["geometry"].Value = (object?)feature.Geometry ?? DBNull.Value;
                insert.Parameters["attributes"].Value = json;
                count += await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        }

        // Keep the layer retired until its original schema, tenant and policies are
        // retained. A failed metadata copy cannot expose an unrestricted intermediate.
        try
        {
            var target = await publisher.PublishLayerAsync(connectionString, new LayerPublishRequest
            {
                AllowEmptyTable = true,
                Schema = schema,
                Table = table,
                LayerName = targetLayerName,
                GeometryColumn = geometryField,
                GeometryType = ResolvePublishGeometryType(resource.Spatial?.GeometryType),
                PrimaryKey = primary,
                Fields = fields.Select(f => f.Name).ToArray(),
                Srid = srid,
                ServiceName = serviceName,
                Enabled = false,
                ExactTypes = exactCopy
            }, cancellationToken).ConfigureAwait(false);
            var current = await metadata.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var targetResource = ResolveFeatureResource(current, target.StorageLayerId);
            var annotations = resource.Metadata.Annotations.ToDictionary(kv => kv.Key, kv => kv.Value);
            annotations["gp.processId"] = "data-management.copy-features";
            annotations["gp.sourceLayerId"] = sourceLayerId.ToString(CultureInfo.InvariantCulture);
            annotations["gp.operationId"] = operationId;
            var copied = resource with
            {
                Metadata = resource.Metadata with
                {
                    Id = targetResource.Metadata.Id,
                    Name = targetLayerName,
                    Title = targetLayerName,
                    CreatedAt = targetResource.Metadata.CreatedAt,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Annotations = annotations
                },
                StorageBindingIds = targetResource.StorageBindingIds,
                PrimaryStorageBindingId = targetResource.PrimaryStorageBindingId,
                SchemaFields = schemaFields,
                Spatial = resource.Spatial! with { Bbox = targetResource.Spatial?.Bbox, StorageCrs = resource.Spatial!.SpatialReference },
                Temporal = resource.Temporal is null ? null : resource.Temporal with { Extent = null },
                Relationships = [],
                Status = targetResource.Status
            };
            await metadata.SaveAsync(current.Graph with
            {
                Resources = current.Graph.Resources.Select(r => r.Metadata.Id == copied.Metadata.Id ? copied : r).ToArray()
            }, current.Etag, cancellationToken).ConfigureAwait(false);
            await publisher.SetLayerEnabledAsync(connectionString, target.StorageLayerId, serviceName, true, cancellationToken).ConfigureAwait(false);
            return new FeatureLayerCopyResult(target.StorageLayerId, count, srid);
        }
        catch
        {
            // The target name is generated by this invocation. Reconcile even when
            // publication committed but its response was lost, using an independent
            // bounded token so caller cancellation cannot prevent compensation.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await CleanupAsync(connectionString, schema, table, cleanup.Token).ConfigureAwait(false);
            throw;
        }
    }

    private async Task CleanupAsync(string connectionString, string schema, string table, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var viewPrefix = table + "__";
        await using var lookup = new NpgsqlCommand(
            $"SELECT layer_id FROM {_layersTable} WHERE table_schema = @schema AND (table_name = @table OR starts_with(table_name, @viewPrefix))",
            connection);
        lookup.Parameters.AddWithValue("schema", schema);
        lookup.Parameters.AddWithValue("table", table);
        lookup.Parameters.AddWithValue("viewPrefix", viewPrefix);
        var layerId = await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (layerId is int id)
        {
            var current = await metadata.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var resourceIds = current.Graph.StorageBindings.Where(b => b.StorageLayerId == id)
                .Select(b => b.ResourceId).ToHashSet(StringComparer.Ordinal);
            await metadata.SaveAsync(current.Graph with
            {
                Resources = current.Graph.Resources.Where(r => !resourceIds.Contains(r.Metadata.Id)).ToArray(),
                StorageBindings = current.Graph.StorageBindings.Where(b => !resourceIds.Contains(b.ResourceId)).ToArray(),
                Publications = current.Graph.Publications.Where(p => !resourceIds.Contains(p.ResourceId)).ToArray()
            }, current.Etag, cancellationToken).ConfigureAwait(false);
        }
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var remove = new NpgsqlCommand(
            $"DELETE FROM {_layersTable} WHERE table_schema = @schema AND (table_name = @table OR starts_with(table_name, @viewPrefix))",
            connection,
            transaction);
        remove.Parameters.AddWithValue("schema", schema);
        remove.Parameters.AddWithValue("table", table);
        remove.Parameters.AddWithValue("viewPrefix", viewPrefix);
        await remove.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (await ImportTableOwnership.AssertOwnedAsync(connection, schema, table, cancellationToken).ConfigureAwait(false))
        {
            await using var drop = new NpgsqlCommand($"DROP TABLE {SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)} CASCADE", connection, transaction);
            await drop.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string? ResolvePublishGeometryType(MetadataV2GeometryType? geometryType) => geometryType switch
    {
        MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint => "Point",
        MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString => "LineString",
        MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon => "Polygon",
        _ => null
    };

    // timestamp without time zone drops an offset using the session TimeZone.
    // Store the UTC wall clock so a DateTime field keeps its instant.
    private static void StoreUtcWallClockDateTimes(
        Dictionary<string, object?> attributes,
        MetadataV2Field[] fields)
    {
        foreach (var field in fields)
        {
            if (field.Type != MetadataV2FieldType.DateTime)
            {
                continue;
            }

            var key = attributes.Keys.FirstOrDefault(name =>
                name.Equals(field.Name, StringComparison.OrdinalIgnoreCase));
            if (key is not null && attributes[key] is { } temporal)
            {
                attributes[key] = ZoneLessUtcDateTime(temporal);
            }
        }
    }

    // A zoned instant becomes UTC wall-clock text. Text with no offset is already a civil time.
    internal static object ZoneLessUtcDateTime(object value)
    {
        const string format = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fffffff";
        switch (value)
        {
            case DateTimeOffset offset:
                return offset.UtcDateTime.ToString(format, CultureInfo.InvariantCulture);
            case DateTime dateTime:
                var utc = dateTime.Kind == DateTimeKind.Local ? dateTime.ToUniversalTime() : dateTime;
                return utc.ToString(format, CultureInfo.InvariantCulture);
            case string text when HasExplicitOffset(text)
                && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed):
                return parsed.UtcDateTime.ToString(format, CultureInfo.InvariantCulture);
            default:
                return value;
        }
    }

    private static bool HasExplicitOffset(string text)
        => text.EndsWith('Z') || text.EndsWith('z')
            || (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':');

    private static string SqlType(MetadataV2Field field) => field.Type switch
    {
        MetadataV2FieldType.String => field.Length is > 0 ? $"varchar({field.Length.Value.ToString(CultureInfo.InvariantCulture)})" : "text",
        MetadataV2FieldType.Integer => "integer",
        MetadataV2FieldType.BigInteger => "bigint",
        MetadataV2FieldType.Double => "double precision",
        MetadataV2FieldType.Decimal => "numeric",
        MetadataV2FieldType.Float => "real",
        MetadataV2FieldType.Boolean => "boolean",
        MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => "timestamp with time zone",
        MetadataV2FieldType.Date => "date",
        MetadataV2FieldType.Time => "time",
        MetadataV2FieldType.Json => "jsonb",
        MetadataV2FieldType.Binary => "bytea",
        MetadataV2FieldType.Uuid => "uuid",
        _ => throw new InvalidOperationException("Source field has no supported canonical type.")
    };

    private static MetadataV2Object ResolveFeatureResource(MetadataV2GraphSnapshot snapshot, int storageLayerId)
    {
        if (snapshot.Index.ResourcesByStorageLayerId.TryGetValue(storageLayerId, out var indexed)
            && indexed.Type == MetadataV2ObjectType.FeatureDataset)
        {
            return indexed;
        }

        foreach (var binding in snapshot.Graph.StorageBindings)
        {
            if (binding.StorageLayerId == storageLayerId
                && snapshot.Index.ResourcesById.TryGetValue(binding.ResourceId, out var candidate)
                && candidate.Type == MetadataV2ObjectType.FeatureDataset)
            {
                return candidate;
            }
        }

        return indexed ?? throw new InvalidOperationException("Source layer does not exist.");
    }

    private static string ResolvePrimaryKeyFieldName(MetadataV2Field[] fields)
    {
        MetadataV2Field? match = null;
        foreach (var field in fields)
        {
            if (!field.SemanticRoles.Contains("id.primary", StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (match is not null)
            {
                throw new InvalidOperationException("Source layer declares multiple primary key fields.");
            }

            match = field;
        }

        return match?.Name ?? throw new InvalidOperationException("Source layer has no primary key field.");
    }

    private static string ResolveTableName(string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return "gp_copy_" + Guid.NewGuid().ToString("N");
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(operationId));
        return "gp_copy_" + Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    private sealed record CopyTableSetup
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required int SourceLayerId { get; init; }
        public required string OperationId { get; init; }
        public string? TenantId { get; init; }
    }

    private sealed record PreparedCopyTable(
        FeatureLayerCopyResult? Existing,
        (IAsyncDisposable Owner, NpgsqlConnection Connection, string Schema, string Table, string ConnectionString)? Created);

    private async Task<PreparedCopyTable> PrepareCopyTableAsync(
        CopyTableSetup setup,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(setup.OperationId)
            && await TryGetExistingCopyAsync(setup, cancellationToken).ConfigureAwait(false) is { } existingCopy)
        {
            return new PreparedCopyTable(existingCopy, null);
        }

        var table = ResolveTableName(setup.OperationId);
        var connectionOwner = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = connectionOwner.RequireNpgsqlConnection();
        var schema = await ResolveTargetSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        var connectionString = new NpgsqlConnectionStringBuilder(connections.GetConnectionString())
        {
            SearchPath = schema + ",public"
        }.ConnectionString;
        if (!string.IsNullOrWhiteSpace(setup.OperationId)
            && await ImportTableOwnership.ExistsAsync(connection, schema, table, cancellationToken).ConfigureAwait(false))
        {
            await CleanupAsync(connectionString, schema, table, cancellationToken).ConfigureAwait(false);
        }

        return new PreparedCopyTable(null, (connectionOwner, connection, schema, table, connectionString));
    }

    private async Task<FeatureLayerCopyResult?> TryGetExistingCopyAsync(
        CopyTableSetup request,
        CancellationToken cancellationToken)
    {
        var existingResource = FindCopiedResource(request);
        if (existingResource is null)
        {
            return null;
        }

        var publication = ResolveAuthorizedPublication(request, existingResource);
        var layerId = request.Snapshot.ResolveStorageLayerId(publication, existingResource);
        if (layerId is not { } resolvedLayerId)
        {
            return null;
        }

        var srid = existingResource.Spatial?.SpatialReference?.ResolveSrid()
            ?? throw new InvalidOperationException("Existing copied layer has no spatial reference.");
        var service = request.Snapshot.Index.ServicesById[publication.ServiceId];
        var shouldEnable = !request.Snapshot.IsRoutable(publication);
        return await ReadExistingCopyResultAsync(
            (resolvedLayerId, srid, service.Metadata.Name, shouldEnable),
            cancellationToken).ConfigureAwait(false);
    }

    private static MetadataV2Object? FindCopiedResource(CopyTableSetup request)
    {
        var sourceKey = request.SourceLayerId.ToString(CultureInfo.InvariantCulture);
        return request.Snapshot.Graph.Resources.FirstOrDefault(r =>
            r.Type == MetadataV2ObjectType.FeatureDataset
            && r.Metadata.Annotations.TryGetValue("gp.processId", out var processId)
            && string.Equals(processId, "data-management.copy-features", StringComparison.Ordinal)
            && r.Metadata.Annotations.TryGetValue("gp.operationId", out var existingOperationId)
            && string.Equals(existingOperationId, request.OperationId, StringComparison.Ordinal)
            && r.Metadata.Annotations.TryGetValue("gp.sourceLayerId", out var existingSourceId)
            && string.Equals(existingSourceId, sourceKey, StringComparison.Ordinal));
    }

    private static MetadataV2Layer ResolveAuthorizedPublication(
        CopyTableSetup request,
        MetadataV2Object existingResource)
    {
        var publication = request.Snapshot.Graph.Publications.FirstOrDefault(p =>
            p.ResourceId == existingResource.Metadata.Id && request.Snapshot.IsRoutable(p))
            ?? request.Snapshot.Graph.Publications.FirstOrDefault(p => p.ResourceId == existingResource.Metadata.Id);
        if (publication is null
            || !request.Snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service)
            || !MetadataV2TenantVisibility.IsVisibleToTenant(publication, existingResource, service, request.TenantId))
        {
            throw new UnauthorizedAccessException("Existing copied layer is not accessible to the submitting tenant.");
        }

        return publication;
    }

    private async Task<FeatureLayerCopyResult?> ReadExistingCopyResultAsync(
        (int LayerId, int Srid, string ServiceName, bool ShouldEnable) target,
        CancellationToken cancellationToken)
    {
        await using var connectionOwner = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = connectionOwner.RequireNpgsqlConnection();
        var tableLocation = await LookupLayerTableAsync(connection, target.LayerId, cancellationToken).ConfigureAwait(false);
        if (tableLocation is not { } location)
        {
            return null;
        }

        if (target.ShouldEnable)
        {
            var connectionString = new NpgsqlConnectionStringBuilder(connections.GetConnectionString())
            {
                SearchPath = location.Schema + ",public"
            }.ConnectionString;
            await publisher.SetLayerEnabledAsync(
                connectionString, target.LayerId, target.ServiceName, true, cancellationToken).ConfigureAwait(false);
        }

        var qualified = SqlIdentifier.QuoteIdentifier(location.Schema) + "." + SqlIdentifier.QuoteIdentifier(location.Table);
        await using var countCommand = new NpgsqlCommand($"SELECT COUNT(*) FROM {qualified}", connection);
        var count = Convert.ToInt64(await countCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return new FeatureLayerCopyResult(target.LayerId, count, target.Srid);
    }

    private async Task<(string Schema, string Table)?> LookupLayerTableAsync(
        NpgsqlConnection connection,
        int layerId,
        CancellationToken cancellationToken)
    {
        await using var lookup = new NpgsqlCommand(
            $"SELECT table_schema, table_name FROM {_layersTable} WHERE layer_id = @layerId", connection);
        lookup.Parameters.AddWithValue("layerId", layerId);
        await using var reader = await lookup.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetString(0), reader.GetString(1))
            : null;
    }

    private async Task<string> ResolveTargetSchemaAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var schemaCommand = new NpgsqlCommand("SELECT current_schema()", connection);
        var currentSchema = await schemaCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(currentSchema)
            || ImportTargetSchemaPolicy.IsReserved(currentSchema, _schemaConfiguration.MetadataSchemas)
            ? "public"
            : currentSchema;
    }
}
