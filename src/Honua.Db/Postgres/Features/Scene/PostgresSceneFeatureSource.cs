// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Scene;

internal sealed partial class PostgresSceneFeatureSource : ISceneFeatureSource
{
    private const int PageSize = 1_000;

    private readonly IPrimaryDatabaseConnectionProvider _connectionProvider;
    private readonly ILogger<PostgresSceneFeatureSource> _logger;
    private readonly IFilterExpressionService? _filterExpressionService;
    private string _featuresTable = DatabaseSchema.GetFeaturesTableName();
    private string? _documentStoreKeyField;

    public PostgresSceneFeatureSource(
        IPrimaryDatabaseConnectionProvider connectionProvider,
        ILogger<PostgresSceneFeatureSource> logger,
        IFilterExpressionService? filterExpressionService = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _filterExpressionService = filterExpressionService;
    }

    internal string? SchemaName
    {
        init => _featuresTable = DatabaseSchema.GetFeaturesTableName(value);
    }

    public async IAsyncEnumerable<SceneFeature> StreamAsync(
        SceneSourceLayer layer,
        IReadOnlyList<string> includeAttributes,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(includeAttributes);
        var resource = layer.Resource;
        var documentStoreKeyField = layer.StorageBinding.FindDocumentStoreKeyField(resource)?.Name;
        _documentStoreKeyField = documentStoreKeyField;

        var attributeFields = ResolveAttributeFields(resource, includeAttributes);
        if (IsSourceBacked(layer))
        {
            await foreach (var feature in StreamSourceTableAsync(layer, attributeFields, cancellationToken).ConfigureAwait(false))
            {
                yield return feature;
            }

            yield break;
        }

        // Server-managed layers share the `features` table (objectid PK,
        // layer_id discriminator, geometry, attributes JSONB), so we read
        // attributes from the JSONB column rather than as physical columns,
        // and we constrain the stream to the requested layer.
        var qualifiedTable = _featuresTable;

        // Preserve dimensionality for the "no Z and no extrusion" warning.
        // The WKB reader respects hasZ, and the GLB writer treats null vertex.Height as 0.
        var selectColumns = new StringBuilder();
        selectColumns.Append(DatabaseSchema.ObjectIdColumn).Append(" AS pk, ");
        selectColumns.Append("ST_AsBinary(")
            .Append(BuildPublishedGeometrySql(resource.ReadSrid(), DatumAreaFromResource(resource)))
            .Append(") AS geom_wkb");
        for (var i = 0; i < attributeFields.Count; i++)
        {
            selectColumns.Append(", ").Append(DatabaseSchema.AttributesColumn)
                .Append(" ->> @attr_").Append(i.ToString(CultureInfo.InvariantCulture))
                .Append(" AS \"a_").Append(i.ToString(CultureInfo.InvariantCulture)).Append('"');
        }

        var boundPermanentFilter = ResolveCombinedPermanentFilter(layer);
        var sql = $"""
            SELECT {selectColumns}
            FROM {qualifiedTable}
            WHERE {DatabaseSchema.LayerIdColumn} = @layer_id
              AND {DatabaseSchema.ObjectIdColumn} > @last_key
              {(boundPermanentFilter is null ? string.Empty : "AND (" + boundPermanentFilter.Sql + ")")}
            ORDER BY {DatabaseSchema.ObjectIdColumn} ASC
            LIMIT {PageSize}
            """;

        var lastKey = long.MinValue;
        var hasMore = true;

        var batchTemplate = CreateManagedBatchQuery(
            new ManagedBatchSeed(sql, layer.StorageLayerId, attributeFields),
            (boundPermanentFilter, documentStoreKeyField));

        while (hasMore)
        {
            // Throw on cancellation between batches so a cancelled
            // generation does not silently complete with partial data.
            // The previous loop condition `!cancellationToken.IsCancellationRequested`
            // exited normally on cancellation, which let the executor
            // treat a partial feature list as complete.
            cancellationToken.ThrowIfCancellationRequested();

            var batch = await ReadBatchAsync(batchTemplate with { LastKey = lastKey }, cancellationToken).ConfigureAwait(false);
            if (batch.RawRowCount == 0)
            {
                break;
            }

            foreach (var feature in batch.Features)
            {
                yield return feature;
            }

            (lastKey, hasMore) = AdvancePagination(batch, PageSize);
        }
    }

    internal static (long NextLastKey, bool HasMore) AdvancePagination(SceneBatch batch, int pageSize)
        => (batch.LastObjectId, batch.RawRowCount == pageSize);

    internal SqlFragment? ResolveCombinedPermanentFilter(SceneSourceLayer layer)
        => PublishedFilters(layer)
            .Select(filter => ResolveScenePermanentFilter(layer.Resource with { PermanentFilter = filter }))
            .Aggregate((SqlFragment?)null, SqlFragmentHelpers.CombineSqlFilters);

    private static IEnumerable<MetadataV2PermanentFilter> PublishedFilters(SceneSourceLayer layer)
        => layer is { Snapshot: { } snapshot, PublishedLayer: { } published }
            ? LayerReadSecurityTarget.ForLayer(snapshot, layer.Resource, published).PermanentFilters()
            : new LayerReadSecurityTarget(layer.Resource, layer.PublishedLayer).PermanentFilters();

    internal SqlFragment? ResolveScenePermanentFilter(MetadataV2Object resource)
    {
        if (string.IsNullOrWhiteSpace(resource.PermanentFilter?.Expression))
        {
            return null;
        }

        // Parser and translator failures quote the saved filter. Replace them
        // before scene generation logs the exception.
        SqlFragment? fragment;
        try
        {
            fragment = LayerReadSecurityResolver.ResolvePermanentFilter(resource, _filterExpressionService);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            throw SceneFilterFailure(resource);
        }

        return fragment ?? throw SceneFilterFailure(resource);
    }

    private static InvalidOperationException SceneFilterFailure(MetadataV2Object resource)
        => new($"Saved permanent filter for resource '{resource.Metadata.Id}' could not be applied to scene publishing.");

    internal readonly record struct SceneBatch(List<SceneFeature> Features, int RawRowCount, long LastObjectId);

    private readonly record struct ManagedBatchSeed(
        string Sql,
        int LayerId,
        List<MetadataV2Field> AttributeFields);

    private static ManagedBatchQuery CreateManagedBatchQuery(
        ManagedBatchSeed seed,
        (SqlFragment? PermanentFilter, string? DocumentStoreKeyField) context)
        => new()
        {
            Sql = seed.Sql,
            LayerId = seed.LayerId,
            LastKey = long.MinValue,
            AttributeFields = seed.AttributeFields,
            PermanentFilter = context.PermanentFilter,
            DocumentStoreKeyField = context.DocumentStoreKeyField
        };

    private readonly record struct ManagedBatchQuery
    {
        public required string Sql { get; init; }
        public required int LayerId { get; init; }
        public required long LastKey { get; init; }
        public required List<MetadataV2Field> AttributeFields { get; init; }
        public SqlFragment? PermanentFilter { get; init; }
        public string? DocumentStoreKeyField { get; init; }
    }

    private async Task<SceneBatch> ReadBatchAsync(
        ManagedBatchQuery query,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = query.Sql;
        command.Parameters.Add(new NpgsqlParameter("@layer_id", query.LayerId));
        command.Parameters.Add(new NpgsqlParameter("@last_key", query.LastKey));
        AddFragmentParameters(command, query.PermanentFilter);
        // Pass attribute field names as JSON-path parameters so the SQL itself
        // never interpolates field names (defense in depth — fields come from
        // the trusted catalog, but parameter binding keeps the contract
        // explicit and avoids surprises if a field name ever escapes the
        // existing catalog validation).
        for (var i = 0; i < query.AttributeFields.Count; i++)
        {
            command.Parameters.Add(new NpgsqlParameter(
                $"@attr_{i.ToString(CultureInfo.InvariantCulture)}",
                query.AttributeFields[i].Name));
        }

        NpgsqlDataReader reader;
        try
        {
            reader = (NpgsqlDataReader)await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (DatumGridException.IsMissingGrid(ex))
        {
            throw DatumGridException.MissingGrid(ex);
        }

        await using (reader)
        {
            return await ReadBatchRowsAsync(reader, query.LastKey, query.AttributeFields, query.DocumentStoreKeyField, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task<SceneBatch> ReadBatchRowsAsync(
        System.Data.Common.DbDataReader reader,
        long initialLastKey,
        IReadOnlyList<MetadataV2Field> attributeFields,
        string? documentStoreKeyField,
        CancellationToken cancellationToken)
    {
        var results = new List<SceneFeature>(PageSize);
        var rawRowCount = 0;
        var lastObjectId = initialLastKey;

        while (await ReadSceneRowAsync(reader, cancellationToken).ConfigureAwait(false))
        {
            var pk = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
            rawRowCount++;
            lastObjectId = pk;
            byte[]? wkb = reader.IsDBNull(1) ? null : (byte[])reader.GetValue(1);
            if (wkb is null)
            {
                continue;
            }

            var geometry = WkbGeometryReader.Parse(wkb);
            if (geometry is null)
            {
                continue;
            }

            var attributes = new Dictionary<string, object?>(attributeFields.Count, StringComparer.Ordinal);
            for (var i = 0; i < attributeFields.Count; i++)
            {
                var fieldName = attributeFields[i].Name;

                // attributes ->> @field returns TEXT; the GLB writer's
                // ToInt32/ToInt64/ToFloat coercions parse string values
                // back to the declared SCHEMA/COMPONENT type, so handing
                // raw JSON text through is enough to round-trip integer,
                // float, and string columns from the JSONB store.
                var raw = reader.IsDBNull(2 + i) ? null : reader.GetValue(2 + i);

                attributes[fieldName] = ResolveAttributeValue(fieldName, raw, pk, documentStoreKeyField);
            }

            results.Add(new SceneFeature
            {
                Id = pk,
                Geometry = geometry,
                Attributes = attributes
            });
        }

        return new SceneBatch(results, rawRowCount, lastObjectId);
    }

    private static void AddFragmentParameters(System.Data.Common.DbCommand command, SqlFragment? fragment)
    {
        if (fragment is null)
        {
            return;
        }

        for (var i = 0; i < fragment.Parameters.Count; i++)
        {
            command.Parameters.Add(new NpgsqlParameter(
                "@p" + i.ToString(CultureInfo.InvariantCulture),
                fragment.Parameters[i] ?? DBNull.Value));
        }
    }

    private static async Task<bool> ReadSceneRowAsync(
        System.Data.Common.DbDataReader reader,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (DatumGridException.IsMissingGrid(ex))
        {
            throw DatumGridException.MissingGrid(ex);
        }
    }

    internal static DatumAreaEnvelope? DatumAreaFromResource(MetadataV2Object resource)
        => resource.Spatial?.Bbox is { } bbox
            ? new DatumAreaEnvelope(bbox.West, bbox.South, bbox.East, bbox.North)
            : null;

    internal static string BuildPublishedGeometrySql(int? layerSrid, DatumAreaEnvelope? area = null)
    {
        var column = DatabaseSchema.GeometryColumn;
        if (layerSrid is not int from || from == 4326)
        {
            return $"ST_Transform({column}, 4326)";
        }

        return DatumTransformSql.BuildTransformExpression(
            column,
            4326,
            DatumOutputSelection.Resolve(DatumCatalog.Shared, from, 4326, area),
            from);
    }

    private static List<MetadataV2Field> ResolveAttributeFields(
        MetadataV2Object resource,
        IReadOnlyList<string> includeAttributes)
    {
        var candidates = resource.SchemaFields.Where(static field => field.IsSceneAttribute()).ToList();

        if (includeAttributes.Count == 0)
        {
            return candidates;
        }

        var allow = new HashSet<string>(includeAttributes, StringComparer.OrdinalIgnoreCase);
        return candidates.Where(f => allow.Contains(f.Name)).ToList();
    }

    // A document store keeps its public id as the row key, and an object id the
    // attributes do not carry is the row key too, so identify resolves the picked row.
    private static object? ResolveAttributeValue(string fieldName, object? raw, long rowKey, string? documentStoreKeyField)
        => fieldName == documentStoreKeyField || (raw is null && IsObjectIdAlias(fieldName)) ? rowKey : raw;

    private static bool IsObjectIdAlias(string name)
        => string.Equals(name, "objectid", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "object_id", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "id", StringComparison.OrdinalIgnoreCase);
}

internal static class WkbGeometryReader
{
    public static SceneFeatureGeometry? Parse(byte[] wkb)
    {
        if (wkb.Length < 5)
        {
            return null;
        }

        var cursor = new WkbCursor(wkb);
        return ReadGeometry(ref cursor);
    }

    private static SceneFeatureGeometry? ReadGeometry(ref WkbCursor cursor)
    {
        var byteOrder = cursor.ReadByte();
        var type = cursor.ReadUInt32(byteOrder);

        // Two encodings carry higher-dimension geometry:
        //  * EWKB (PostGIS) stores Z/M/SRID as high bits of the type word:
        //      0x80000000 = Z, 0x40000000 = M, 0x20000000 = SRID prefix.
        //    `ST_AsBinary` strips the SRID prefix; Z and M may still ride
        //    along on layers declared with those dimensions.
        //  * ISO SQL/MM (OGC) uses the higher type ranges:
        //      1xxx = XYZ, 2xxx = XYM, 3xxx = XYZM.
        var hasZ = (type & 0x80000000u) != 0;
        var hasM = (type & 0x40000000u) != 0;
        var hasSrid = (type & 0x20000000u) != 0;
        if (hasSrid)
        {
            cursor.ReadUInt32(byteOrder);
        }
        var baseType = type & 0xFFFFu;
        if (baseType >= 1000u && baseType < 4000u)
        {
            switch (baseType / 1000u)
            {
                case 1u: hasZ = true; break;
                case 2u: hasM = true; break;
                case 3u: hasZ = true; hasM = true; break;
            }
            baseType %= 1000u;
        }

        return baseType switch
        {
            1 => ReadPoint(ref cursor, byteOrder, hasZ, hasM),
            2 => ReadLineString(ref cursor, byteOrder, hasZ, hasM),
            3 => ReadPolygon(ref cursor, byteOrder, hasZ, hasM),
            4 => ReadMultiPoint(ref cursor, byteOrder),
            5 => ReadMultiLineString(ref cursor, byteOrder),
            6 => ReadMultiPolygon(ref cursor, byteOrder),
            // Anything outside Point/Line/Polygon (and their Multis) is a
            // type the v1 generator does not support: GeometryCollection,
            // CircularString, CompoundCurve, CurvePolygon, Triangle, TIN,
            // PolyhedralSurface, etc. The thrown type must be the project's
            // canonical Honua.Core.Exceptions.ValidationException — that is
            // what SceneTilesPublishExecutor's catch block recognises and
            // maps to SCENE_UNSUPPORTED_GEOMETRY_TYPE / 400. Throwing the
            // System.ComponentModel.DataAnnotations type instead falls
            // through to the catch-all and surfaces as 503.
            _ => throw new ValidationException(
                $"{SceneGenerationErrorCodes.UnsupportedGeometryType}: WKB geometry type {baseType} is not supported by the v1 3D Tiles generator.")
        };
    }

    private static SceneFeatureGeometry ReadPoint(ref WkbCursor cursor, byte byteOrder, bool hasZ, bool hasM)
    {
        var x = cursor.ReadDouble(byteOrder);
        var y = cursor.ReadDouble(byteOrder);
        double? z = hasZ ? cursor.ReadDouble(byteOrder) : null;
        // M is irrelevant to 3D Tiles output but must still be consumed so
        // any following geometry's first ordinate does not slide into the
        // unread M bytes.
        if (hasM)
        {
            cursor.ReadDouble(byteOrder);
        }
        return new SceneFeatureGeometry
        {
            Kind = SceneGeometryKind.Point,
            Vertices = new[] { new SceneVertex(x, y, z) }
        };
    }

    private static SceneFeatureGeometry ReadLineString(ref WkbCursor cursor, byte byteOrder, bool hasZ, bool hasM)
    {
        var count = cursor.ReadUInt32(byteOrder);
        var vertices = new SceneVertex[count];
        for (var i = 0; i < count; i++)
        {
            var x = cursor.ReadDouble(byteOrder);
            var y = cursor.ReadDouble(byteOrder);
            double? z = hasZ ? cursor.ReadDouble(byteOrder) : null;
            if (hasM)
            {
                cursor.ReadDouble(byteOrder);
            }
            vertices[i] = new SceneVertex(x, y, z);
        }
        return new SceneFeatureGeometry
        {
            Kind = SceneGeometryKind.LineString,
            Vertices = vertices
        };
    }

    private static SceneFeatureGeometry ReadPolygon(ref WkbCursor cursor, byte byteOrder, bool hasZ, bool hasM)
    {
        var ringCount = cursor.ReadUInt32(byteOrder);
        SceneVertex[] outer = [];
        for (var r = 0; r < ringCount; r++)
        {
            var pointCount = cursor.ReadUInt32(byteOrder);
            var ring = new SceneVertex[pointCount];
            for (var i = 0; i < pointCount; i++)
            {
                var x = cursor.ReadDouble(byteOrder);
                var y = cursor.ReadDouble(byteOrder);
                double? z = hasZ ? cursor.ReadDouble(byteOrder) : null;
                if (hasM)
                {
                    cursor.ReadDouble(byteOrder);
                }
                ring[i] = new SceneVertex(x, y, z);
            }
            if (r == 0)
            {
                outer = ring;
            }
        }

        return new SceneFeatureGeometry
        {
            Kind = SceneGeometryKind.Polygon,
            Vertices = outer,
            InteriorRingCount = ringCount > 1 ? (int)(ringCount - 1) : 0
        };
    }

    private static SceneFeatureGeometry? ReadMultiPoint(ref WkbCursor cursor, byte byteOrder)
    {
        var count = cursor.ReadUInt32(byteOrder);
        if (count == 0)
        {
            return null;
        }

        var allVertices = new List<SceneVertex>((int)count);
        var parts = new List<IReadOnlyList<SceneVertex>>((int)count);
        for (var i = 0; i < count; i++)
        {
            var part = ReadGeometry(ref cursor);
            if (part is { Vertices.Count: > 0 })
            {
                allVertices.AddRange(part.Vertices);
                parts.Add(part.Vertices);
            }
        }

        if (allVertices.Count == 0)
        {
            return null;
        }

        return new SceneFeatureGeometry
        {
            Kind = SceneGeometryKind.Point,
            Vertices = allVertices,
            Parts = parts
        };
    }

    private static SceneFeatureGeometry? ReadMultiLineString(ref WkbCursor cursor, byte byteOrder)
    {
        var count = cursor.ReadUInt32(byteOrder);
        if (count == 0)
        {
            return null;
        }

        var allVertices = new List<SceneVertex>();
        var parts = new List<IReadOnlyList<SceneVertex>>((int)count);
        for (var i = 0; i < count; i++)
        {
            var part = ReadGeometry(ref cursor);
            if (part is { Vertices.Count: > 0 })
            {
                allVertices.AddRange(part.Vertices);
                parts.Add(part.Vertices);
            }
        }

        if (allVertices.Count == 0)
        {
            return null;
        }

        return new SceneFeatureGeometry
        {
            Kind = SceneGeometryKind.LineString,
            Vertices = allVertices,
            Parts = parts
        };
    }

    private static SceneFeatureGeometry? ReadMultiPolygon(ref WkbCursor cursor, byte byteOrder)
    {
        var count = cursor.ReadUInt32(byteOrder);
        if (count == 0)
        {
            return null;
        }

        var allVertices = new List<SceneVertex>();
        var parts = new List<IReadOnlyList<SceneVertex>>((int)count);
        var interiorRingCount = 0;
        for (var i = 0; i < count; i++)
        {
            var part = ReadGeometry(ref cursor);
            if (part is { Vertices.Count: > 0 })
            {
                allVertices.AddRange(part.Vertices);
                parts.Add(part.Vertices);
                interiorRingCount += part.InteriorRingCount;
            }
        }

        if (allVertices.Count == 0)
        {
            return null;
        }

        return new SceneFeatureGeometry
        {
            Kind = SceneGeometryKind.Polygon,
            Vertices = allVertices,
            Parts = parts,
            InteriorRingCount = interiorRingCount
        };
    }
}

internal ref struct WkbCursor
{
    private readonly ReadOnlySpan<byte> _data;
    private int _position;

    public WkbCursor(ReadOnlySpan<byte> data)
    {
        _data = data;
        _position = 0;
    }

    public byte ReadByte()
    {
        var b = _data[_position];
        _position += 1;
        return b;
    }

    public uint ReadUInt32(byte byteOrder)
    {
        var slice = _data.Slice(_position, 4);
        _position += 4;
        return byteOrder == 1
            ? BinaryPrimitives.ReadUInt32LittleEndian(slice)
            : BinaryPrimitives.ReadUInt32BigEndian(slice);
    }

    public double ReadDouble(byte byteOrder)
    {
        var slice = _data.Slice(_position, 8);
        _position += 8;
        return byteOrder == 1
            ? BinaryPrimitives.ReadDoubleLittleEndian(slice)
            : BinaryPrimitives.ReadDoubleBigEndian(slice);
    }
}
