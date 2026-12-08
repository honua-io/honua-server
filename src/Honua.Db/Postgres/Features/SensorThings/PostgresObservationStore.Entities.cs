// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Features.SensorThings.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using Honua.Core.Features.Geometry.Services;

namespace Honua.Db.Postgres.Features.SensorThings;

internal sealed partial class PostgresObservationStore
{
    private sealed record EntityColumn(string Name, string Column, NpgsqlDbType Type, bool Required = false, bool AllowNull = false);
    private static readonly EntityColumn[] NamedColumns =
        [new("name", "name", NpgsqlDbType.Text, true), new("description", "description", NpgsqlDbType.Text, true), new("properties", "properties", NpgsqlDbType.Jsonb)];

    private static EntityColumn[] Columns(string set) => set switch
    {
        "Things" => NamedColumns,
        "Sensors" => [.. NamedColumns, new("encodingType", "encoding_type", NpgsqlDbType.Text, true), new("metadata", "metadata_json", NpgsqlDbType.Jsonb, true)],
        "ObservedProperties" => [.. NamedColumns, new("definition", "definition", NpgsqlDbType.Text, true)],
        "Locations" => [.. NamedColumns, new("encodingType", "encoding_type", NpgsqlDbType.Text, true), new("location", "location", NpgsqlDbType.Jsonb, true)],
        "FeaturesOfInterest" => [.. NamedColumns, new("encodingType", "encoding_type", NpgsqlDbType.Text, true), new("feature", "feature", NpgsqlDbType.Jsonb, true)],
        "HistoricalLocations" => [new("time", "time", NpgsqlDbType.TimestampTz, true)],
        "Datastreams" => [.. NamedColumns, new("observationType", "observation_type", NpgsqlDbType.Text, true),
            new("unitOfMeasurement/name", "unit_name", NpgsqlDbType.Text, true, true), new("unitOfMeasurement/symbol", "unit_symbol", NpgsqlDbType.Text, true, true),
            new("unitOfMeasurement/definition", "unit_definition", NpgsqlDbType.Text, true, true), new("observedArea", "observed_area", NpgsqlDbType.Jsonb)],
        "Observations" => [new("phenomenonTime", "phenomenon_time", NpgsqlDbType.TimestampTz, true), new("resultTime", "result_time", NpgsqlDbType.TimestampTz),
            new("result", "result_json", NpgsqlDbType.Jsonb, true), new("validTime", "valid_time", NpgsqlDbType.Text),
            new("resultQuality", "result_quality", NpgsqlDbType.Jsonb), new("parameters", "parameters", NpgsqlDbType.Jsonb)],
        _ => throw new SensorThingsValidationException("Unknown sensing entity set.")
    };

    // Translation precedes connection acquisition. Only provider-authored relation identifiers
    // use this reserved token; values remain parameters and are never rewritten.
    private const string DeferredSensingSchema = PostgresSensorThingsSchema.DeferredSchemaToken;
    private const string DeferredBaseSchema = PostgresSensorThingsSchema.DeferredBaseSchemaToken;

    private SensingTables PlanningSensingTables
    {
        get
        {
            var configured = _schemaContext?.CurrentSchema ?? _configuredSchema;
            var schema = string.IsNullOrWhiteSpace(configured) ? "honua" : configured;
            _ = SchemaSearchPath.ValidateAndQuote(schema);
            if (schema is DeferredSensingSchema or DeferredBaseSchema)
                throw new InvalidOperationException("The configured schema collides with the reserved sensing query identifier.");
            return new(DeferredBaseSchema, DeferredSensingSchema);
        }
    }

    private static string? BindSensingSql(string? sql, SensingTables tables)
    {
        if (sql is null) return null;
        var bound = new System.Text.StringBuilder(sql.Length);
        for (var index = 0; index < sql.Length;)
        {
            var start = index;
            var quote = sql[index];
            if (quote is not ('\'' or '"'))
            {
                bound.Append(sql[index++]);
                continue;
            }
            index++;
            var closed = false;
            while (index < sql.Length)
            {
                if (sql[index++] != quote) continue;
                if (index < sql.Length && sql[index] == quote) { index++; continue; }
                closed = true;
                break;
            }
            if (!closed) throw new InvalidOperationException("The authored sensing SQL has an unterminated quoted token.");
            var token = sql[start..index];
            if (quote == '"' && index < sql.Length && sql[index] == '.' &&
                (token == "\"" + DeferredSensingSchema + "\"" || token == "\"" + DeferredBaseSchema + "\""))
                bound.Append(SchemaSearchPath.ValidateAndQuote(token == "\"" + DeferredSensingSchema + "\""
                    ? tables.SensingSchema : tables.BaseSchema));
            else
                bound.Append(token);
        }
        return bound.ToString();
    }

    private sealed record SensingTables(string BaseSchema, string SensingSchema)
    {
        internal string EntityTable(string set) => SchemaSearchPath.QualifyTable(set switch
        {
            "Things" => "sta_thing",
            "Sensors" => "sta_sensor",
            "ObservedProperties" => "sta_observed_property",
            "Datastreams" => "sta_datastream",
            "Observations" => "sta_observation",
            "Locations" => "sta_location",
            "HistoricalLocations" => "sta_historical_location",
            "FeaturesOfInterest" => "sta_feature_of_interest",
            _ => throw new SensorThingsValidationException("Unknown sensing entity set.")
        }, set is "Locations" or "HistoricalLocations" or "FeaturesOfInterest" ? SensingSchema : BaseSchema);

        internal string AssociationTable(string name) => SchemaSearchPath.QualifyTable(name, SensingSchema);
    }

    private async Task<SensingTables> ResolveSensingTablesAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct)
    {
        var schema = _schemaContext?.CurrentSchema ?? _configuredSchema;
        var physical = await PostgresSensorThingsSchema.ResolveAsync(connection, schema, true, _sensingMigration, transaction, requireConfiguredBase: true, cancellationToken: ct).ConfigureAwait(false);
        return new(string.IsNullOrWhiteSpace(schema) ? "honua" : schema, physical);
    }

    public async Task<JsonElement?> GetEntityAsync(string entitySet, long id, CancellationToken cancellationToken)
    {
        await VerifySchemaFloorAsync(cancellationToken).ConfigureAwait(false);
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var tables = await ResolveSensingTablesAsync(lease.Connection, null, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"SELECT {EntityJsonSql(tables, entitySet)} FROM {tables.EntityTable(entitySet)} d WHERE id=@id", lease);
        command.Parameters.AddWithValue("id", id);
        var value = await ExecuteCatalogScalarAsync(command, cancellationToken).ConfigureAwait(false);
        return value is string json ? NormalizeEntity(entitySet, json) : null;
    }

    public async Task<SensorThingsEntityPage> QueryEntitiesAsync(string entitySet, SensorThingsEntityQuery query, CancellationToken cancellationToken)
    {
        await VerifySchemaFloorAsync(cancellationToken).ConfigureAwait(false);
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var tables = await ResolveSensingTablesAsync(lease.Connection, null, cancellationToken).ConfigureAwait(false);
        var predicates = new List<string>();
        var whereSql = BindSensingSql(query.WhereSql, tables);
        var orderSql = BindSensingSql(query.OrderBySql, tables);
        if (!string.IsNullOrWhiteSpace(whereSql)) predicates.Add($"({whereSql})");
        if (query.ParentSet is not null && query.ParentId is not null && query.Navigation is not null)
            predicates.Add(RelationshipPredicate(tables, query.ParentSet, query.Navigation));
        var where = predicates.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", predicates);
        // Exact count(*) is only for $count=true. An ordinary page must not scan for it.
        long total = 0;
        if (query.Count)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM {tables.EntityTable(entitySet)} d{where}", lease);
            BindQuery(count, query);
            total = (long)(await ExecuteCatalogScalarAsync(count, cancellationToken).ConfigureAwait(false) ?? 0L);
        }
        await using var command = new NpgsqlCommand($"SELECT {EntityJsonSql(tables, entitySet, includeDerivedIntervals: query.IncludeDerivedDatastreamIntervals)} FROM {tables.EntityTable(entitySet)} d{where} ORDER BY {orderSql} OFFSET @skip LIMIT @top", lease);
        BindQuery(command, query);
        command.Parameters.AddWithValue("skip", query.Skip);
        command.Parameters.AddWithValue("top", query.Top);
        var result = new List<JsonElement>();
        await using var reader = await ExecuteCatalogReaderAsync(command, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) result.Add(NormalizeEntity(entitySet, reader.GetString(0)));
        return new(result, total);
    }

    private static void BindQuery(NpgsqlCommand command, SensorThingsEntityQuery query)
    {
        AddFilterParameters(command, query.Parameters);
        if (query.ParentId is { } parent) command.Parameters.AddWithValue("parent", parent);
    }

    private static string EntityJsonSql(SensingTables tables, string set, string alias = "d", bool includeDerivedIntervals = true)
    {
        if (set != "Datastreams" || !includeDerivedIntervals) return $"to_jsonb({alias})";
        var geometry = GeoJsonGeometrySql("f.feature", "f.encoding_type");
        return $"""
            to_jsonb({alias}) || (SELECT jsonb_build_object(
                'computed_phenomenon_start', min(o.phenomenon_time),
                'computed_phenomenon_end', max(COALESCE(o.phenomenon_time_end,o.phenomenon_time)),
                'computed_result_start', min(o.result_time), 'computed_result_end', max(o.result_time),
                'computed_observed_area', ST_AsGeoJSON(ST_MakeEnvelope(ST_XMin(max(extent.bounds::text)::box2d),ST_YMin(max(extent.bounds::text)::box2d),ST_XMax(max(extent.bounds::text)::box2d),ST_YMax(max(extent.bounds::text)::box2d),4326))::jsonb)
                FROM (SELECT ST_Extent({geometry}) AS bounds FROM {tables.EntityTable("Observations")} geometry_observation
                    LEFT JOIN {tables.EntityTable("FeaturesOfInterest")} f ON f.id=geometry_observation.feature_of_interest_reference_id
                    WHERE geometry_observation.datastream_reference_id={alias}.id) extent
                LEFT JOIN {tables.EntityTable("Observations")} o ON o.datastream_reference_id={alias}.id
                )
            """;
    }

    private static string GeoJsonGeometrySql(string json, string? encoding = null)
    {
        var geometry = $"CASE WHEN {json}->>'type'='Feature' THEN {json}->'geometry' WHEN {json}->>'type'='FeatureCollection' THEN jsonb_build_object('type','GeometryCollection','geometries',COALESCE((SELECT jsonb_agg(f->'geometry') FROM jsonb_array_elements({json}->'features') f WHERE f->'geometry' IS NOT NULL AND f->'geometry'<>'null'::jsonb),'[]'::jsonb)) ELSE {json} END";
        if (encoding is not null) geometry = $"CASE WHEN lower({encoding}) IN ('application/vnd.geo+json','application/geo+json') THEN {geometry} END";
        return $"ST_SetSRID(ST_GeomFromGeoJSON(NULLIF({geometry},'null'::jsonb)),4326)";
    }

    private static string RelationshipPredicate(SensingTables tables, string parent, string navigation, string childAlias = "d", string parentExpression = "@parent") => ((parent, navigation) switch
    {
        ("Things", "Datastreams") => "d.thing_id=@parent",
        ("Sensors", "Datastreams") => "d.sensor_id=@parent",
        ("ObservedProperties", "Datastreams") => "d.observed_property_id=@parent",
        ("Datastreams", "Observations") => "d.datastream_reference_id=@parent",
        ("FeaturesOfInterest", "Observations") => "d.feature_of_interest_reference_id=@parent",
        ("Things", "HistoricalLocations") => "d.thing_id=@parent",
        ("Datastreams", "Thing") => $"d.id=(SELECT thing_id FROM {tables.EntityTable("Datastreams")} WHERE id=@parent)",
        ("Datastreams", "Sensor") => $"d.id=(SELECT sensor_id FROM {tables.EntityTable("Datastreams")} WHERE id=@parent)",
        ("Datastreams", "ObservedProperty") => $"d.id=(SELECT observed_property_id FROM {tables.EntityTable("Datastreams")} WHERE id=@parent)",
        ("Observations", "Datastream") => $"d.id=(SELECT datastream_reference_id FROM {tables.EntityTable("Observations")} WHERE id=@parent)",
        ("Observations", "FeatureOfInterest") => $"d.id=(SELECT feature_of_interest_reference_id FROM {tables.EntityTable("Observations")} WHERE id=@parent)",
        ("HistoricalLocations", "Thing") => $"d.id=(SELECT thing_id FROM {tables.EntityTable("HistoricalLocations")} WHERE id=@parent)",
        ("Things", "Locations") => $"d.id IN (SELECT location_id FROM {tables.AssociationTable("sta_thing_location")} WHERE thing_id=@parent)",
        ("Locations", "Things") => $"d.id IN (SELECT thing_id FROM {tables.AssociationTable("sta_thing_location")} WHERE location_id=@parent)",
        ("HistoricalLocations", "Locations") => $"d.id IN (SELECT location_id FROM {tables.AssociationTable("sta_historical_location_location")} WHERE historical_location_id=@parent)",
        ("Locations", "HistoricalLocations") => $"d.id IN (SELECT historical_location_id FROM {tables.AssociationTable("sta_historical_location_location")} WHERE location_id=@parent)",
        _ => throw new SensorThingsValidationException("Unknown sensing relationship.")
    }).Replace("d.", childAlias + ".", StringComparison.Ordinal).Replace("@parent", parentExpression, StringComparison.Ordinal);

    private static JsonElement NormalizeEntity(string set, string json)
    {
        var row = JsonNode.Parse(json)!.AsObject();
        var body = new JsonObject { ["@iot.id"] = row["id"]!.DeepClone() };
        foreach (var column in Columns(set))
        {
            var value = row[column.Column];
            if (value is null && !column.Required && column.Name != "resultTime") continue;
            if (column.Name.Contains('/', StringComparison.Ordinal))
            {
                var segments = column.Name.Split('/');
                if (body[segments[0]] is not JsonObject nested) body[segments[0]] = nested = new JsonObject();
                nested[segments[1]] = value?.DeepClone();
            }
            else body[column.Name] = value?.DeepClone();
        }
        if (set == "Observations")
        {
            body["result"] = (row["result_json"] ?? row["result"])?.DeepClone();
            if (row["phenomenon_time_end"] is { } end) body["phenomenonTime"] = $"{row["phenomenon_time"]!.GetValue<string>()}/{end.GetValue<string>()}";
        }
        if (set == "Sensors") body["metadata"] = (row["metadata_json"] ?? row["metadata"])?.DeepClone();
        if (set == "Datastreams" && row.ContainsKey("computed_phenomenon_start"))
        {
            body.Remove("observedArea");
            foreach (var (property, prefix) in new[] { ("phenomenonTime", "computed_phenomenon"), ("resultTime", "computed_result") })
                if (row[prefix + "_start"] is { } start && row[prefix + "_end"] is { } end)
                    body[property] = start.GetValue<string>() + "/" + end.GetValue<string>();
            if (row["computed_observed_area"] is { } area) body["observedArea"] = area.DeepClone();
        }
        return JsonSerializer.SerializeToElement(body, EntityJsonContext.Default.JsonObject);
    }

    public async Task<long> CountUnresolvedFeaturesAsync(CancellationToken cancellationToken)
    {
        await VerifySchemaFloorAsync(cancellationToken).ConfigureAwait(false);
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var tables = await ResolveSensingTablesAsync(lease.Connection, null, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {tables.EntityTable("Observations")} WHERE feature_of_interest_reference_id IS NULL OR datastream_reference_id IS NULL", lease);
        return (long)(await ExecuteCatalogScalarAsync(command, cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    public async Task<long> CreateEntityAsync(string entitySet, JsonElement body, CancellationToken cancellationToken)
        => (await CreateEntityBatchAsync(entitySet, [body], cancellationToken).ConfigureAwait(false))[0];

    public async Task<IReadOnlyList<long>> CreateEntityBatchAsync(string entitySet, IReadOnlyList<JsonElement> bodies, CancellationToken cancellationToken)
    {
        if (bodies.Count is 0 or > 1000) throw new SensorThingsValidationException("Entity batch must contain between 1 and 1000 entities.");
        await VerifySchemaFloorAsync(cancellationToken).ConfigureAwait(false);
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await lease.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var tables = await ResolveSensingTablesAsync(lease.Connection, transaction, cancellationToken).ConfigureAwait(false);
        if (entitySet != "Observations" || bodies.Any(ContainsLocationMutation))
            await LockCatalogRelationshipsAsync(tables, lease.Connection, transaction, cancellationToken).ConfigureAwait(false);
        await StampObservationScopeAsync(tables, lease.Connection, transaction, cancellationToken).ConfigureAwait(false);
        var ids = new List<long>(bodies.Count);
        foreach (var body in bodies) ids.Add(await InsertEntityAsync(tables, lease.Connection, transaction, entitySet, ParseBody(body), 0, cancellationToken).ConfigureAwait(false));
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return ids;
    }

    // The trigger commits the exact request scope with the observation. Schema is not a tenant
    // identity, and null remains distinct from a named schema. Transaction-local settings cannot
    // leak from one pooled connection user to the next.
    private async Task StampObservationScopeAsync(
        SensingTables tables, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT set_config('honua.observation_scope',
                jsonb_build_object('tenantId', @tenant, 'schema', @schema, 'tableSchema', @table_schema)::text, true)
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Text) { Value = (object?)_tenantContext?.TenantId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("schema", NpgsqlDbType.Text) { Value = (object?)_schemaContext?.CurrentSchema ?? DBNull.Value });
        command.Parameters.AddWithValue("table_schema", tables.BaseSchema);
        await ExecuteCatalogNonQueryAsync(command, ct).ConfigureAwait(false);
    }

    private static bool ContainsLocationMutation(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(property => property.Name is "Locations" or "Things" or "HistoricalLocations" || ContainsLocationMutation(property.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(ContainsLocationMutation),
        _ => false
    };

    private static async Task LockCatalogRelationshipsAsync(SensingTables tables, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        // Take this schema-scoped lock before entity row locks. Catalog binding and
        // encoding mutations then see each other's committed association state;
        // direct Observation ingestion retains its independent concurrency.
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@identity,0))", connection, transaction);
        command.Parameters.AddWithValue("identity", tables.BaseSchema + ":honua:sensing:catalog-relationships");
        await ExecuteCatalogNonQueryAsync(command, ct).ConfigureAwait(false);
    }

    private static JsonObject ParseBody(JsonElement body) => body.ValueKind == JsonValueKind.Object
        ? JsonNode.Parse(body.GetRawText())!.AsObject() : throw new SensorThingsValidationException("An entity must be a JSON object.");

    internal static long RequirePositiveEntityId(JsonNode key)
    {
        if (key is not JsonValue value || !value.TryGetValue<long>(out var id) || id <= 0)
        {
            throw new SensorThingsValidationException("@iot.id must be a positive integer.");
        }

        return id;
    }

    private async Task<long> ResolveEntityAsync(SensingTables tables, NpgsqlConnection connection, NpgsqlTransaction transaction, string set, JsonNode? value, int depth, CancellationToken ct)
    {
        if (value is not JsonObject body) throw new SensorThingsValidationException($"{set} must be an entity object or an @iot.id reference.");
        if (body.Count == 1 && body["@iot.id"] is { } key)
        {
            var id = RequirePositiveEntityId(key);
            if (!await ExistsAsync(connection, transaction, tables.EntityTable(set), id, ct).ConfigureAwait(false))
                throw new SensorThingsValidationException($"Referenced {set}({id}) does not exist.");
            return id;
        }
        return await InsertEntityAsync(tables, connection, transaction, set, body, depth + 1, ct).ConfigureAwait(false);
    }

    private async Task<long> InsertEntityAsync(SensingTables tables, NpgsqlConnection connection, NpgsqlTransaction transaction, string set, JsonObject body, int depth, CancellationToken ct)
    {
        if (depth > 20) throw new SensorThingsValidationException("Deep insert exceeds the maximum relationship depth.");
        body.Remove("@iot.id");
        // Existing clients create measurement datastreams without observationType.
        if (set == "Datastreams" && !body.ContainsKey("observationType"))
            body["observationType"] = "http://www.opengis.net/def/observationType/OGC-OM/2.0/OM_Measurement";
        ValidateMembers(set, body);
        if (set == "HistoricalLocations" && body["Locations"] is not JsonArray { Count: > 0 })
            throw new SensorThingsValidationException("HistoricalLocation requires at least one Location.");
        var columns = new List<string>();
        var values = new List<(NpgsqlDbType Type, object Value)>();
        foreach (var column in Columns(set))
        {
            var value = FindValue(body, column.Name);
            if (set == "Observations" && column.Name == "phenomenonTime" && value is null) value = JsonValue.Create(DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            if (set == "Observations" && column.Name == "result" && value is null && body.ContainsKey("result"))
            { columns.Add(column.Column); values.Add((column.Type, "null")); continue; }
            if (value is null && column.AllowNull && HasMember(body, column.Name))
            { columns.Add(column.Column); values.Add((column.Type, DBNull.Value)); continue; }
            if (value is null && column.Required) throw new SensorThingsValidationException($"{column.Name} is required for {set}.");
            if (value is null) continue;
            columns.Add(column.Column);
            values.Add((column.Type, ConvertValue(set, column, value)));
        }
        if (set == "Observations") AddObservationInterval(body, columns, values);
        if (set == "Observations" && body["result"] is JsonValue numeric && numeric.TryGetValue<double>(out var number))
        { columns.Add("result"); values.Add((NpgsqlDbType.Double, number)); }
        foreach (var (navigation, column) in ForeignKeys(set))
        {
            long related;
            if (body[navigation] is { } reference) related = await ResolveEntityAsync(tables, connection, transaction, SensorThingsRelationships.For(set)[navigation].Target, reference, depth, ct).ConfigureAwait(false);
            else if (set == "Observations" && navigation == "FeatureOfInterest")
            {
                var dsIndex = columns.IndexOf("datastream_id");
                var inferred = await InferFeatureAsync(tables, connection, transaction, (long)values[dsIndex].Value, ct).ConfigureAwait(false);
                // A Thing with no location cannot invent a feature. Outside the conformant
                // profile the column stays null, which is the pre-preview observation shape.
                // The conformant profile rejects that write before the insert is committed.
                if (inferred is null)
                {
                    if (IsConformantProfileEnabled(_configuration))
                        throw new SensorThingsValidationException("A locationless Thing requires an explicit FeatureOfInterest.");
                    continue;
                }
                related = inferred.Value;
            }
            else throw new SensorThingsValidationException($"{navigation} is required for {set}.");
            columns.Add(column);
            values.Add((NpgsqlDbType.Bigint, related));
        }
        if (set == "Observations") await ValidateObservationTypeAsync(tables, connection, transaction, body, (long)values[columns.IndexOf("datastream_id")].Value, ct).ConfigureAwait(false);
        if (set == "HistoricalLocations") await LockThingAsync(tables, connection, transaction, (long)values[columns.IndexOf("thing_id")].Value, ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"INSERT INTO {tables.EntityTable(set)} ({string.Join(",", columns)}) VALUES ({string.Join(",", values.Select((_, i) => "@v" + i.ToString(CultureInfo.InvariantCulture)))}) RETURNING id", connection, transaction);
        for (var i = 0; i < values.Count; i++) command.Parameters.AddWithValue("v" + i.ToString(CultureInfo.InvariantCulture), values[i].Type, values[i].Value);
        var id = (long)(await ExecuteCatalogScalarAsync(command, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("Entity insert did not return an identifier."));
        await ApplyCollectionsAsync(tables, connection, transaction, set, id, body, depth, isPatch: false, ct).ConfigureAwait(false);
        if (set == "HistoricalLocations") await SynchronizeCurrentLocationAsync(tables, connection, transaction, id, ct).ConfigureAwait(false);
        return id;
    }

    internal static bool IsConformantProfileEnabled(IConfiguration? configuration)
    {
        var value = configuration?["SensorThings:ConformantProfile"];
        if (value is null)
        {
            return false;
        }

        try
        {
            return bool.Parse(value);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                "Failed to convert configuration value at 'SensorThings:ConformantProfile' to type 'System.Boolean'.",
                exception);
        }
    }

    private static JsonNode? FindValue(JsonObject body, string name)
    {
        var segments = name.Split('/');
        return segments.Length == 1 ? body[name] : body[segments[0]] is JsonObject nested ? nested[segments[1]] : null;
    }

    private static bool HasMember(JsonObject body, string name)
    {
        var segments = name.Split('/');
        return segments.Length == 1 ? body.ContainsKey(name) : body[segments[0]] is JsonObject nested && nested.ContainsKey(segments[1]);
    }

    private static object ConvertValue(string entitySet, EntityColumn column, JsonNode value)
    {
        if (column.Type == NpgsqlDbType.Jsonb) return value.ToJsonString();
        if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var text)) throw new SensorThingsValidationException($"{column.Name} must be a string.");
        if (column.Type == NpgsqlDbType.TimestampTz)
        {
            var start = entitySet == "Observations" && column.Name == "phenomenonTime" ? text.Split('/')[0] : text;
            if (!DateTimeOffset.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant))
                throw new SensorThingsValidationException($"{column.Name} must be an ISO 8601 time.");
            return instant;
        }
        return text;
    }

    private static void AddObservationInterval(JsonObject body, List<string> columns, List<(NpgsqlDbType Type, object Value)> values)
    {
        if (body["phenomenonTime"] is not JsonValue value || !value.TryGetValue<string>(out var text) || !text.Contains('/', StringComparison.Ordinal)) return;
        var parts = text.Split('/');
        if (parts.Length != 2 || !DateTimeOffset.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var end)
            || end < (DateTimeOffset)values[columns.IndexOf("phenomenon_time")].Value) throw new SensorThingsValidationException("phenomenonTime must be an instant or an ordered time interval.");
        columns.Add("phenomenon_time_end"); values.Add((NpgsqlDbType.TimestampTz, end));
    }

    private static IReadOnlyList<(string Navigation, string Column)> ForeignKeys(string set) => set switch
    {
        "Datastreams" => [("Thing", "thing_id"), ("Sensor", "sensor_id"), ("ObservedProperty", "observed_property_id")],
        "Observations" => [("Datastream", "datastream_id"), ("FeatureOfInterest", "feature_of_interest_id")],
        "HistoricalLocations" => [("Thing", "thing_id")],
        _ => []
    };

    private static void ValidateMembers(string set, JsonObject body)
    {
        var allowed = Columns(set).Select(c => c.Name.Split('/')[0]).Concat(SensorThingsRelationships.For(set).Keys).ToHashSet(StringComparer.Ordinal);
        if (set == "Datastreams") { allowed.Add("phenomenonTime"); allowed.Add("resultTime"); }
        foreach (var name in body.Select(p => p.Key)) if (!allowed.Contains(name)) throw new SensorThingsValidationException($"Unknown or read-only property '{name}' on {set}.");
        if (body["properties"] is { } properties && properties is not JsonObject) throw new SensorThingsValidationException("properties must be a JSON object.");
        if (body["parameters"] is { } parameters && parameters is not JsonObject) throw new SensorThingsValidationException("parameters must be a JSON object.");
        if (set == "Datastreams" && body.TryGetPropertyValue("unitOfMeasurement", out var unit) && unit is not JsonObject) throw new SensorThingsValidationException("unitOfMeasurement must be an object.");
        if (body["encodingType"] is JsonValue encoding && encoding.TryGetValue<string>(out var encodingType) && string.IsNullOrWhiteSpace(encodingType))
            throw new SensorThingsValidationException("encodingType cannot be empty.");
        if (set == "Datastreams" && body["observationType"] is JsonValue observationType)
        {
            if (!observationType.TryGetValue<string>(out var type) || !SupportedObservationTypes.Contains(type))
                throw new SensorThingsValidationException("Unsupported observationType.");
        }
        if (set is "Locations" or "FeaturesOfInterest" && body["encodingType"] is JsonValue format && format.TryGetValue<string>(out var mime)
            && IsGeoJsonEncoding(mime) && body.TryGetPropertyValue(set == "Locations" ? "location" : "feature", out var geometry))
            ValidateGeoJson(geometry);
        if (set == "Datastreams" && body["observedArea"] is { } area)
        {
            ValidateGeoJson(area);
            if (area["type"]?.GetValue<string>() != "Polygon") throw new SensorThingsValidationException("observedArea must be a GeoJSON Polygon.");
        }
        if (set == "Sensors" && body["encodingType"] is JsonValue sensorFormat && sensorFormat.TryGetValue<string>(out var sensorMime)
            && sensorMime is "application/pdf" or "text/html" or "http://www.opengis.net/doc/IS/SensorML/2.0"
            && body.TryGetPropertyValue("metadata", out var metadata) && (metadata is not JsonValue scalar || !scalar.TryGetValue<string>(out _)))
            throw new SensorThingsValidationException("This Sensor encodingType requires string metadata.");
        if (body["validTime"] is { } validTime)
        {
            if (validTime is not JsonValue intervalValue || !intervalValue.TryGetValue<string>(out var interval) || interval.Split('/') is not [var start, var end]
                || !DateTimeOffset.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var from)
                || !DateTimeOffset.TryParse(end, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var to) || to < from)
                throw new SensorThingsValidationException("validTime must be an ordered ISO 8601 interval.");
        }
        if (set == "Datastreams")
            foreach (var name in new[] { "phenomenonTime", "resultTime" })
                if (body[name] is { } supplied && (supplied is not JsonValue value || !value.TryGetValue<string>(out var interval)
                    || interval.Split('/') is not [var start, var end] || !DateTimeOffset.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var from)
                    || !DateTimeOffset.TryParse(end, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var to) || to < from))
                    throw new SensorThingsValidationException($"{name} must be an ordered ISO 8601 interval.");
    }

    private static readonly HashSet<string> SupportedObservationTypes =
    [
        "http://www.opengis.net/def/observationType/OGC-OM/2.0/OM_Measurement",
        "http://www.opengis.net/def/observationType/OGC-OM/2.0/OM_CountObservation",
        "http://www.opengis.net/def/observationType/OGC-OM/2.0/OM_TruthObservation",
        "http://www.opengis.net/def/observationType/OGC-OM/2.0/OM_CategoryObservation",
        "http://www.opengis.net/def/observationType/OGC-OM/2.0/OM_Observation",
    ];

    private static bool IsGeoJsonEncoding(string mime) => mime.Equals("application/geo+json", StringComparison.OrdinalIgnoreCase)
        || mime.Equals("application/vnd.geo+json", StringComparison.OrdinalIgnoreCase);

    private static void ValidateGeoJson(JsonNode? value)
    {
        if (value is not JsonObject body || body["type"] is not JsonValue type || !type.TryGetValue<string>(out var kind))
            throw new SensorThingsValidationException("GeoJSON must be an object with a type.");
        if (kind == "Feature")
        {
            if (!body.TryGetPropertyValue("geometry", out var geometry)) throw new SensorThingsValidationException("GeoJSON Feature requires geometry, which may be null.");
            if (geometry is not null) ValidateGeoJson(geometry);
            if (body["properties"] is { } properties && properties is not JsonObject) throw new SensorThingsValidationException("Feature properties must be an object or null.");
            return;
        }
        if (kind == "FeatureCollection")
        {
            if (body["features"] is not JsonArray features) throw new SensorThingsValidationException("FeatureCollection requires a features array.");
            foreach (var feature in features)
            {
                if (feature is not JsonObject item || item["type"]?.ToString() != "Feature") throw new SensorThingsValidationException("FeatureCollection members must be Features.");
                ValidateGeoJson(feature);
            }
            return;
        }
        using var document = JsonDocument.Parse(body.ToJsonString());
        if (!GeoJsonGeometryShapeValidator.IsKnownValidGeometry(document.RootElement)) throw new SensorThingsValidationException("GeoJSON geometry has invalid coordinates or structure.");
    }

    private async Task<long?> InferFeatureAsync(SensingTables tables, NpgsqlConnection connection, NpgsqlTransaction transaction, long datastream, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT l.id, l.name, l.description, l.encoding_type, l.location::text FROM {tables.EntityTable("Locations")} l JOIN {tables.AssociationTable("sta_thing_location")} tl ON tl.location_id=l.id JOIN {tables.EntityTable("Datastreams")} ds ON ds.thing_id=tl.thing_id WHERE ds.id=@ds AND lower(l.encoding_type) IN ('application/vnd.geo+json','application/geo+json') AND NOT ST_IsEmpty({GeoJsonGeometrySql("l.location", "l.encoding_type")}) ORDER BY l.id LIMIT 2 FOR UPDATE OF l", connection, transaction);
        command.Parameters.AddWithValue("ds", datastream);
        JsonObject? body = null;
        long location = 0;
        await using (var reader = await ExecuteCatalogReaderAsync(command, ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                location = reader.GetInt64(0);
                body = new JsonObject { ["name"] = reader.GetString(1), ["description"] = reader.GetString(2), ["encodingType"] = reader.GetString(3), ["feature"] = JsonNode.Parse(reader.GetString(4)) };
                if (await reader.ReadAsync(ct).ConfigureAwait(false)) throw new SensorThingsValidationException("Multiple Thing locations require an explicit FeatureOfInterest.");
            }
        }
        if (body is null) return null;
        await using (var existing = new NpgsqlCommand($"SELECT id FROM {tables.EntityTable("FeaturesOfInterest")} WHERE source_location_id=@location AND feature=@feature::jsonb AND encoding_type=@encoding ORDER BY id LIMIT 1", connection, transaction))
        {
            existing.Parameters.AddWithValue("location", location); existing.Parameters.AddWithValue("feature", body["feature"]!.ToJsonString()); existing.Parameters.AddWithValue("encoding", body["encodingType"]!.GetValue<string>());
            if (await ExecuteCatalogScalarAsync(existing, ct).ConfigureAwait(false) is long prior) return prior;
        }
        var feature = await InsertEntityAsync(tables, connection, transaction, "FeaturesOfInterest", body, 0, ct).ConfigureAwait(false);
        await using var source = new NpgsqlCommand($"UPDATE {tables.EntityTable("FeaturesOfInterest")} SET source_location_id=@location WHERE id=@id", connection, transaction);
        source.Parameters.AddWithValue("location", location); source.Parameters.AddWithValue("id", feature);
        await ExecuteCatalogNonQueryAsync(source, ct).ConfigureAwait(false);
        return feature;
    }

    private static async Task ValidateObservationTypeAsync(SensingTables tables, NpgsqlConnection connection, NpgsqlTransaction transaction, JsonObject body, long datastream, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT observation_type FROM {tables.EntityTable("Datastreams")} WHERE id=@id FOR SHARE", connection, transaction);
        command.Parameters.AddWithValue("id", datastream);
        var type = (string?)await ExecuteCatalogScalarAsync(command, ct).ConfigureAwait(false);
        ValidateObservationResult(body, type);
    }

    private static void ValidateObservationResult(JsonObject body, string? type)
    {
        var result = body["result"];
        var suffix = type?.Split('/').Last();
        var valid = suffix switch
        {
            "OM_Measurement" => result is JsonValue number && number.TryGetValue<double>(out var numeric) && double.IsFinite(numeric),
            "OM_CountObservation" => result is JsonValue count && count.TryGetValue<long>(out _),
            "OM_TruthObservation" => result is JsonValue truth && truth.TryGetValue<bool>(out _),
            "OM_CategoryObservation" => result is JsonValue category && category.TryGetValue<string>(out _),
            "OM_Observation" => body.ContainsKey("result"),
            _ => false
        };
        if (!valid) throw new SensorThingsValidationException("Observation result does not match the Datastream observationType.");
    }

    private async Task ApplyCollectionsAsync(SensingTables tables, NpgsqlConnection connection, NpgsqlTransaction transaction, string set, long id, JsonObject body, int depth, bool isPatch, CancellationToken ct)
    {
        foreach (var relation in SensorThingsRelationships.For(set).Where(r => r.Value.Many))
        {
            if (!body.TryGetPropertyValue(relation.Key, out var value)) continue;
            if (value is not JsonArray array) throw new SensorThingsValidationException($"{relation.Key} must be an array.");
            if (array.Count > 1000) throw new SensorThingsValidationException("Deep insert collection exceeds 1000 entities.");
            var isAssociation = (set, relation.Key) is ("Things", "Locations") or ("Locations", "Things") or ("HistoricalLocations", "Locations") or ("Locations", "HistoricalLocations");
            if (isAssociation)
            {
                var history = set == "HistoricalLocations" || relation.Key == "HistoricalLocations";
                var table = tables.AssociationTable(history ? "sta_historical_location_location" : "sta_thing_location");
                var ownColumn = set == "Locations" ? "location_id" : history ? "historical_location_id" : "thing_id";
                var otherColumn = set == "Locations" ? history ? "historical_location_id" : "thing_id" : "location_id";
                var changed = false;
                if (!history && set == "Things") await LockThingAsync(tables, connection, transaction, id, ct).ConfigureAwait(false);
                if (isPatch && !history && set == "Things")
                {
                    // Per OGC STA 1.0 §10.3 / 1.1 §10.3, patching a Thing's Locations
                    // replaces its current Location bindings and records a new HistoricalLocation
                    // whenever the resulting Location set changed.
                    var targetIds = new List<long>(array.Count);
                    foreach (var item in array)
                    {
                        targetIds.Add(await ResolveEntityAsync(tables, connection, transaction, relation.Value.Target, item, depth, ct).ConfigureAwait(false));
                    }
                    var desired = targetIds.ToHashSet();
                    var existing = await ReadAssociationTargetsAsync(connection, transaction, table, ownColumn, otherColumn, id, ct).ConfigureAwait(false);
                    if (!existing.SetEquals(desired))
                    {
                        await ReplaceAssociationLinksAsync(connection, transaction, table, ownColumn, otherColumn, id, desired, ct).ConfigureAwait(false);
                        await ValidateCurrentLocationEncodingsAsync(tables, connection, transaction, id, ct).ConfigureAwait(false);
                        await RecordHistoryAsync(tables, connection, transaction, id, ct).ConfigureAwait(false);
                    }
                    continue;
                }
                if (isPatch && set == "HistoricalLocations" && relation.Key == "Locations")
                {
                    if (array.Count == 0)
                        throw new SensorThingsValidationException("HistoricalLocation requires at least one Location.");
                    var targetIds = new List<long>(array.Count);
                    foreach (var item in array)
                    {
                        targetIds.Add(await ResolveEntityAsync(tables, connection, transaction, relation.Value.Target, item, depth, ct).ConfigureAwait(false));
                    }
                    await ReplaceAssociationLinksAsync(connection, transaction, table, ownColumn, otherColumn, id, targetIds.Distinct(), ct).ConfigureAwait(false);
                    continue;
                }
                foreach (var item in array)
                {
                    var related = await ResolveEntityAsync(tables, connection, transaction, relation.Value.Target, item, depth, ct).ConfigureAwait(false);
                    if (!history && set == "Locations") await LockThingAsync(tables, connection, transaction, related, ct).ConfigureAwait(false);
                    var added = await InsertAssociationLinkAsync(connection, transaction, table, ownColumn, otherColumn, id, related, ct).ConfigureAwait(false);
                    changed |= added;
                    if (!history && set == "Locations")
                    {
                        await ValidateCurrentLocationEncodingsAsync(tables, connection, transaction, related, ct).ConfigureAwait(false);
                        if (added) await RecordHistoryAsync(tables, connection, transaction, related, ct).ConfigureAwait(false);
                    }
                    if (history && set == "Locations" && added) await SynchronizeCurrentLocationAsync(tables, connection, transaction, related, ct).ConfigureAwait(false);
                }
                if (!history && set == "Things")
                {
                    await ValidateCurrentLocationEncodingsAsync(tables, connection, transaction, id, ct).ConfigureAwait(false);
                    if (changed) await RecordHistoryAsync(tables, connection, transaction, id, ct).ConfigureAwait(false);
                }
                continue;
            }
            var inverse = (set, relation.Key) switch { ("Things", "Datastreams") => "Thing", ("Sensors", "Datastreams") => "Sensor", ("ObservedProperties", "Datastreams") => "ObservedProperty", ("Things", "HistoricalLocations") => "Thing", ("Datastreams", "Observations") => "Datastream", ("FeaturesOfInterest", "Observations") => "FeatureOfInterest", _ => throw new SensorThingsValidationException("Unknown collection relationship.") };
            foreach (var item in array)
            {
                if (item is not JsonObject child) throw new SensorThingsValidationException("Related entities must be objects.");
                if (child.Count == 1 && child["@iot.id"] is not null)
                {
                    var related = await ResolveEntityAsync(tables, connection, transaction, relation.Value.Target, child, depth, ct).ConfigureAwait(false);
                    var column = ForeignKeys(relation.Value.Target).Single(f => f.Navigation == inverse).Column;
                    if (relation.Value.Target == "Observations" && inverse == "Datastream")
                    {
                        await using var resultCommand = new NpgsqlCommand($"SELECT result_json::text FROM {tables.EntityTable("Observations")} WHERE id=@related FOR UPDATE", connection, transaction);
                        resultCommand.Parameters.AddWithValue("related", related);
                        var result = (string?)await ExecuteCatalogScalarAsync(resultCommand, ct).ConfigureAwait(false);
                        await ValidateObservationTypeAsync(tables, connection, transaction, new JsonObject { ["result"] = JsonNode.Parse(result ?? "null") }, id, ct).ConfigureAwait(false);
                    }
                    var referenceAssignment = relation.Value.Target == "Observations"
                        ? "," + (inverse == "Datastream" ? "datastream_reference_id" : "feature_of_interest_reference_id") + "=@id"
                        : string.Empty;
                    await using var update = new NpgsqlCommand($"UPDATE {tables.EntityTable(relation.Value.Target)} SET {column}=@id{referenceAssignment} WHERE id=@related", connection, transaction);
                    update.Parameters.AddWithValue("id", id); update.Parameters.AddWithValue("related", related);
                    await ExecuteCatalogNonQueryAsync(update, ct).ConfigureAwait(false);
                }
                else
                {
                    var nested = child.DeepClone().AsObject(); nested[inverse] = new JsonObject { ["@iot.id"] = id };
                    await InsertEntityAsync(tables, connection, transaction, relation.Value.Target, nested, depth + 1, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task<HashSet<long>> ReadAssociationTargetsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string table, string ownColumn, string otherColumn, long id, CancellationToken ct)
    {
        var existing = new HashSet<long>();
        await using var command = new NpgsqlCommand($"SELECT {otherColumn} FROM {table} WHERE {ownColumn}=@id", connection, transaction);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await ExecuteCatalogReaderAsync(command, ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) existing.Add(reader.GetInt64(0));
        return existing;
    }

    private static async Task ReplaceAssociationLinksAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string table, string ownColumn, string otherColumn, long id, IEnumerable<long> targets, CancellationToken ct)
    {
        await using (var clear = new NpgsqlCommand($"DELETE FROM {table} WHERE {ownColumn}=@id", connection, transaction))
        {
            clear.Parameters.AddWithValue("id", id);
            await ExecuteCatalogNonQueryAsync(clear, ct).ConfigureAwait(false);
        }

        foreach (var related in targets)
        {
            await InsertAssociationLinkAsync(connection, transaction, table, ownColumn, otherColumn, id, related, ct).ConfigureAwait(false);
        }
    }

    private static async Task<bool> InsertAssociationLinkAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string table, string ownColumn, string otherColumn, long id, long related, CancellationToken ct)
    {
        await using var link = new NpgsqlCommand($"INSERT INTO {table} ({ownColumn},{otherColumn}) VALUES (@id,@related) ON CONFLICT DO NOTHING", connection, transaction);
        link.Parameters.AddWithValue("id", id);
        link.Parameters.AddWithValue("related", related);
        return await ExecuteCatalogNonQueryAsync(link, ct).ConfigureAwait(false) > 0;
    }

    private static async Task RecordHistoryAsync(SensingTables tables, NpgsqlConnection connection, NpgsqlTransaction transaction, long thing, CancellationToken ct)
    {
        await using (var locations = new NpgsqlCommand($"SELECT EXISTS(SELECT 1 FROM {tables.AssociationTable("sta_thing_location")} WHERE thing_id=@thing)", connection, transaction))
        {
            locations.Parameters.AddWithValue("thing", thing);
            if (await ExecuteCatalogScalarAsync(locations, ct).ConfigureAwait(false) is not true) return;
        }
        await using var command = new NpgsqlCommand($"INSERT INTO {tables.EntityTable("HistoricalLocations")} (thing_id,time) VALUES (@thing,clock_timestamp()) RETURNING id", connection, transaction);
        command.Parameters.AddWithValue("thing", thing);
        var id = (long)(await ExecuteCatalogScalarAsync(command, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("History insert did not return an identifier."));
        await using var links = new NpgsqlCommand($"INSERT INTO {tables.AssociationTable("sta_historical_location_location")} (historical_location_id,location_id) SELECT @history,location_id FROM {tables.AssociationTable("sta_thing_location")} WHERE thing_id=@thing", connection, transaction);
        links.Parameters.AddWithValue("history", id); links.Parameters.AddWithValue("thing", thing);
        await ExecuteCatalogNonQueryAsync(links, ct).ConfigureAwait(false);
    }

    private static async Task LockThingAsync(SensingTables tables, NpgsqlConnection connection, NpgsqlTransaction transaction, long thing, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT id FROM {tables.EntityTable("Things")} WHERE id=@thing FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("thing", thing);
        await ExecuteCatalogScalarAsync(command, ct).ConfigureAwait(false);
    }

    private static async Task ValidateCurrentLocationEncodingsAsync(SensingTables tables, NpgsqlConnection connection, NpgsqlTransaction transaction, long thing, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM {tables.AssociationTable("sta_thing_location")} tl JOIN {tables.EntityTable("Locations")} l ON l.id=tl.location_id WHERE tl.thing_id=@thing GROUP BY lower(l.encoding_type) HAVING count(*)>1)", connection, transaction);
        command.Parameters.AddWithValue("thing", thing);
        if (await ExecuteCatalogScalarAsync(command, ct).ConfigureAwait(false) is true)
            throw new SensorThingsValidationException("A Thing's current Locations must have distinct encodingTypes.");
    }

    private static async Task SynchronizeCurrentLocationAsync(SensingTables tables, NpgsqlConnection connection, NpgsqlTransaction transaction, long history, CancellationToken ct)
    {
        await using var current = new NpgsqlCommand($"SELECT h.thing_id FROM {tables.EntityTable("HistoricalLocations")} h WHERE h.id=@history AND NOT EXISTS (SELECT 1 FROM {tables.EntityTable("HistoricalLocations")} newer WHERE newer.thing_id=h.thing_id AND newer.id<>h.id AND newer.time>=h.time)", connection, transaction);
        current.Parameters.AddWithValue("history", history);
        if (await ExecuteCatalogScalarAsync(current, ct).ConfigureAwait(false) is not long thing) return;
        await LockThingAsync(tables, connection, transaction, thing, ct).ConfigureAwait(false);
        if (await ExecuteCatalogScalarAsync(current, ct).ConfigureAwait(false) is not long) return;
        await using var replace = new NpgsqlCommand($"DELETE FROM {tables.AssociationTable("sta_thing_location")} WHERE thing_id=@thing; INSERT INTO {tables.AssociationTable("sta_thing_location")} (thing_id,location_id) SELECT @thing,location_id FROM {tables.AssociationTable("sta_historical_location_location")} WHERE historical_location_id=@history", connection, transaction);
        replace.Parameters.AddWithValue("thing", thing); replace.Parameters.AddWithValue("history", history);
        await ExecuteCatalogNonQueryAsync(replace, ct).ConfigureAwait(false);
        await ValidateCurrentLocationEncodingsAsync(tables, connection, transaction, thing, ct).ConfigureAwait(false);
    }

    public async Task<bool> PatchEntityAsync(string entitySet, long id, JsonElement body, CancellationToken cancellationToken)
    {
        await VerifySchemaFloorAsync(cancellationToken).ConfigureAwait(false);
        var patch = ParseBody(body); patch.Remove("@iot.id"); ValidateMembers(entitySet, patch);
        foreach (var relation in SensorThingsRelationships.For(entitySet))
        {
            if (!patch.TryGetPropertyValue(relation.Key, out var reference)) continue;
            var references = relation.Value.Many ? reference is JsonArray collection ? collection.ToArray() : throw new SensorThingsValidationException("Collection navigation binding must be an array.") : new[] { reference };
            foreach (var item in references) if (item is not JsonObject related || related.Count != 1 || !related.ContainsKey("@iot.id"))
                throw new SensorThingsValidationException("PATCH navigation properties must contain existing @iot.id references; inline entities are not allowed.");
        }
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await lease.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var tables = await ResolveSensingTablesAsync(lease.Connection, transaction, cancellationToken).ConfigureAwait(false);
        await LockCatalogRelationshipsAsync(tables, lease.Connection, transaction, cancellationToken).ConfigureAwait(false);
        // sta_observation is partitioned, so its primary key is (id, phenomenon_time).
        // An id that matches more than one row must not be patched.
        DateTimeOffset? observationPhenomenonTime = null;
        if (entitySet == "Observations")
        {
            var times = await LockObservationTimesAsync(tables, lease.Connection, transaction, id, cancellationToken).ConfigureAwait(false);
            if (times.Count == 0) return false;
            if (times.Count != 1) throw new SensorThingsConflictException("Observation id matches more than one row.");
            observationPhenomenonTime = times[0];
        }
        else if (!await ExistsAsync(lease.Connection, transaction, tables.EntityTable(entitySet), id, cancellationToken).ConfigureAwait(false)) return false;
        await using (var current = new NpgsqlCommand($"SELECT to_jsonb(d)::text FROM {tables.EntityTable(entitySet)} d WHERE id=@id{ObservationTimeClause(observationPhenomenonTime)} FOR UPDATE", lease.Connection, transaction))
        {
            current.Parameters.AddWithValue("id", id);
            BindObservationTime(current, observationPhenomenonTime);
            var json = (string?)await ExecuteCatalogScalarAsync(current, cancellationToken).ConfigureAwait(false);
            var existing = json is null ? null : JsonNode.Parse(NormalizeEntity(entitySet, json).GetRawText())?.AsObject();
            foreach (var column in Columns(entitySet).Where(column => column.Type == NpgsqlDbType.Jsonb && ShouldMergePatchMember(column.Name)))
            {
                if (patch[column.Name] is JsonObject incoming && existing?[column.Name] is JsonObject previous)
                {
                    var merged = (JsonObject)previous.DeepClone();
                    MergeComplexMembers(merged, incoming);
                    patch[column.Name] = merged;
                }
            }
            if (existing is not null)
            {
                existing.Remove("@iot.id");
                ApplyPatchMembers(existing, patch);
                ValidateMembers(entitySet, existing);
            }
        }
        var assignments = new List<string>();
        await using var command = new NpgsqlCommand { Connection = lease.Connection, Transaction = transaction };
        foreach (var column in Columns(entitySet))
        {
            if (!patch.ContainsKey(column.Name.Split('/')[0])) continue;
            if (column.Name.Contains('/', StringComparison.Ordinal) && !HasMember(patch, column.Name)) continue;
            var value = FindValue(patch, column.Name);
            if (value is null && column.Required && !column.AllowNull && !(entitySet == "Observations" && column.Name == "result")) throw new SensorThingsValidationException($"{column.Name} cannot be null.");
            var parameter = "v" + assignments.Count.ToString(CultureInfo.InvariantCulture);
            assignments.Add(column.Column + "=@" + parameter);
            command.Parameters.AddWithValue(parameter, column.Type, value is null ? entitySet == "Observations" && column.Name == "result" ? "null" : DBNull.Value : ConvertValue(entitySet, column, value));
        }
        if (entitySet == "Observations" && patch.TryGetPropertyValue("phenomenonTime", out var phenomenonTime))
        {
            var text = phenomenonTime!.GetValue<string>();
            object end = DBNull.Value;
            if (text.Contains('/', StringComparison.Ordinal))
            {
                var parts = text.Split('/');
                if (parts.Length != 2 || !DateTimeOffset.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedEnd)
                    || parsedEnd < (DateTimeOffset)ConvertValue(entitySet, new("phenomenonTime", "phenomenon_time", NpgsqlDbType.TimestampTz), phenomenonTime))
                    throw new SensorThingsValidationException("phenomenonTime must be an ordered time interval.");
                end = parsedEnd;
            }
            assignments.Add("phenomenon_time_end=@end"); command.Parameters.AddWithValue("end", NpgsqlDbType.TimestampTz, end);
        }
        if (entitySet == "Observations" && patch.TryGetPropertyValue("result", out var result))
        {
            object numericResult = result is JsonValue numeric && numeric.TryGetValue<double>(out var number) ? number : DBNull.Value;
            assignments.Add("result=@numericResult"); command.Parameters.AddWithValue("numericResult", NpgsqlDbType.Double, numericResult);
        }
        foreach (var (navigation, column) in ForeignKeys(entitySet))
        {
            if (!patch.TryGetPropertyValue(navigation, out var navigationValue)) continue;
            var related = await ResolveEntityAsync(tables, lease.Connection, transaction, SensorThingsRelationships.For(entitySet)[navigation].Target, navigationValue, 0, cancellationToken).ConfigureAwait(false);
            var parameter = "v" + assignments.Count.ToString(CultureInfo.InvariantCulture);
            assignments.Add(column + "=@" + parameter); command.Parameters.AddWithValue(parameter, related);
            if (entitySet == "Observations") assignments.Add((navigation == "Datastream" ? "datastream_reference_id" : "feature_of_interest_reference_id") + "=@" + parameter);
        }
        if (assignments.Count > 0)
        {
            command.CommandText = $"UPDATE {tables.EntityTable(entitySet)} SET {string.Join(",", assignments)} WHERE id=@id{ObservationTimeClause(observationPhenomenonTime)}";
            command.Parameters.AddWithValue("id", id);
            BindObservationTime(command, observationPhenomenonTime);
            var updated = await ExecuteCatalogNonQueryAsync(command, cancellationToken).ConfigureAwait(false);
            if (observationPhenomenonTime is not null && updated != 1)
                throw new SensorThingsConflictException("Observation id matches more than one row.");
        }
        if (entitySet == "Observations")
        {
            // A timestamp PATCH moves the partition key. Validate the updated row,
            // while the UPDATE itself remains guarded by the original locked key.
            var updatedPhenomenonTime = patch["phenomenonTime"] is { } updatedTime
                ? (DateTimeOffset)ConvertValue(entitySet, new("phenomenonTime", "phenomenon_time", NpgsqlDbType.TimestampTz), updatedTime)
                : observationPhenomenonTime;
            await using var check = new NpgsqlCommand($"SELECT result_json::text,datastream_id FROM {tables.EntityTable("Observations")} WHERE id=@id{ObservationTimeClause(updatedPhenomenonTime)}", lease.Connection, transaction);
            check.Parameters.AddWithValue("id", id);
            BindObservationTime(check, updatedPhenomenonTime);
            JsonObject? observation = null; long datastream = 0;
            await using (var reader = await ExecuteCatalogReaderAsync(check, cancellationToken).ConfigureAwait(false))
            {
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) { observation = new JsonObject { ["result"] = JsonNode.Parse(reader.GetString(0)) }; datastream = reader.GetInt64(1); }
            }
            if (observation is null) throw new SensorThingsConflictException("Updated Observation could not be resolved.");
            await ValidateObservationTypeAsync(tables, lease.Connection, transaction, observation, datastream, cancellationToken).ConfigureAwait(false);
        }
        if (entitySet == "Datastreams" && patch.TryGetPropertyValue("observationType", out var observationType))
        {
            await using var results = new NpgsqlCommand($"SELECT result_json::text FROM {tables.EntityTable("Observations")} WHERE datastream_reference_id=@id", lease.Connection, transaction);
            results.Parameters.AddWithValue("id", id);
            await using var reader = await ExecuteCatalogReaderAsync(results, cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                ValidateObservationResult(new JsonObject { ["result"] = JsonNode.Parse(reader.GetString(0)) }, observationType!.GetValue<string>());
        }
        await ApplyCollectionsAsync(tables, lease.Connection, transaction, entitySet, id, patch, 0, isPatch: true, cancellationToken).ConfigureAwait(false);
        if (entitySet == "Locations")
        {
            var things = new List<long>();
            await using (var linked = new NpgsqlCommand($"SELECT t.id FROM {tables.EntityTable("Things")} t JOIN {tables.AssociationTable("sta_thing_location")} tl ON tl.thing_id=t.id WHERE tl.location_id=@location ORDER BY t.id FOR UPDATE OF t", lease.Connection, transaction))
            {
                linked.Parameters.AddWithValue("location", id);
                await using var reader = await ExecuteCatalogReaderAsync(linked, cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) things.Add(reader.GetInt64(0));
            }
            foreach (var thing in things) await ValidateCurrentLocationEncodingsAsync(tables, lease.Connection, transaction, thing, cancellationToken).ConfigureAwait(false);
        }
        if (entitySet == "HistoricalLocations") await SynchronizeCurrentLocationAsync(tables, lease.Connection, transaction, id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static bool ShouldMergePatchMember(string name) =>
        name is "properties" or "parameters" or "unitOfMeasurement";

    private static void ApplyPatchMembers(JsonObject target, JsonObject patch)
    {
        foreach (var (name, value) in patch)
        {
            if (ShouldMergePatchMember(name) && value is JsonObject incoming && target[name] is JsonObject previous)
                MergeComplexMembers(previous, incoming);
            else
                target[name] = value?.DeepClone();
        }
    }

    private static void MergeComplexMembers(JsonObject target, JsonObject patch)
    {
        foreach (var (name, value) in patch)
        {
            if (value is JsonObject incoming && target[name] is JsonObject previous) MergeComplexMembers(previous, incoming);
            else target[name] = value?.DeepClone();
        }
    }

    public async Task<bool> DeleteEntityAsync(string entitySet, long id, CancellationToken cancellationToken)
    {
        await VerifySchemaFloorAsync(cancellationToken).ConfigureAwait(false);
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await lease.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var tables = await ResolveSensingTablesAsync(lease.Connection, transaction, cancellationToken).ConfigureAwait(false);
        try
        {
            if (entitySet != "Observations") await LockCatalogRelationshipsAsync(tables, lease.Connection, transaction, cancellationToken).ConfigureAwait(false);
            if (entitySet == "Locations")
            {
                await using var history = new NpgsqlCommand($"DELETE FROM {tables.EntityTable("HistoricalLocations")} WHERE id IN (SELECT historical_location_id FROM {tables.AssociationTable("sta_historical_location_location")} WHERE location_id=@id)", lease.Connection, transaction);
                history.Parameters.AddWithValue("id", id); await ExecuteCatalogNonQueryAsync(history, cancellationToken).ConfigureAwait(false);
            }
            var observationPhenomenonTime = default(DateTimeOffset?);
            if (entitySet == "Observations")
            {
                var times = await LockObservationTimesAsync(tables, lease.Connection, transaction, id, cancellationToken).ConfigureAwait(false);
                if (times.Count == 0) return false;
                if (times.Count != 1) throw new SensorThingsConflictException("Observation id matches more than one row.");
                observationPhenomenonTime = times[0];
            }
            // Per OGC STA 1.0 §10.4 (Table 23) and 1.1 §10.4, deleting a Thing, Sensor,
            // ObservedProperty, Datastream, or FeatureOfInterest cascades to its dependent
            // Datastreams and/or Observations within the same transaction.
            if (ReferencedDatastreamColumn(entitySet) is { } referenceColumn)
            {
                await using var cascadeObservations = new NpgsqlCommand(
                    $"DELETE FROM {tables.EntityTable("Observations")} WHERE datastream_id IN (SELECT id FROM {tables.EntityTable("Datastreams")} WHERE {referenceColumn}=@id)",
                    lease.Connection, transaction);
                cascadeObservations.Parameters.AddWithValue("id", id);
                await ExecuteCatalogNonQueryAsync(cascadeObservations, cancellationToken).ConfigureAwait(false);

                await using var cascadeDatastreams = new NpgsqlCommand(
                    $"DELETE FROM {tables.EntityTable("Datastreams")} WHERE {referenceColumn}=@id",
                    lease.Connection, transaction);
                cascadeDatastreams.Parameters.AddWithValue("id", id);
                await ExecuteCatalogNonQueryAsync(cascadeDatastreams, cancellationToken).ConfigureAwait(false);
            }
            else if (entitySet == "Datastreams")
            {
                await using var cascadeObservations = new NpgsqlCommand(
                    $"DELETE FROM {tables.EntityTable("Observations")} WHERE datastream_id=@id",
                    lease.Connection, transaction);
                cascadeObservations.Parameters.AddWithValue("id", id);
                await ExecuteCatalogNonQueryAsync(cascadeObservations, cancellationToken).ConfigureAwait(false);
            }
            else if (entitySet == "FeaturesOfInterest")
            {
                await using var cascadeObservations = new NpgsqlCommand(
                    $"DELETE FROM {tables.EntityTable("Observations")} WHERE feature_of_interest_id=@id",
                    lease.Connection, transaction);
                cascadeObservations.Parameters.AddWithValue("id", id);
                await ExecuteCatalogNonQueryAsync(cascadeObservations, cancellationToken).ConfigureAwait(false);
            }
            await using var command = new NpgsqlCommand($"DELETE FROM {tables.EntityTable(entitySet)} WHERE id=@id{ObservationTimeClause(observationPhenomenonTime)}", lease.Connection, transaction);
            command.Parameters.AddWithValue("id", id);
            BindObservationTime(command, observationPhenomenonTime);
            var deleted = await ExecuteCatalogNonQueryAsync(command, cancellationToken).ConfigureAwait(false) > 0;
            if (observationPhenomenonTime is not null && !deleted)
                throw new SensorThingsConflictException("Observation id matches more than one row.");
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return deleted;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // Migration 059 datastream foreign keys are not ON DELETE CASCADE. Leave the
            // parent in place and report the reference instead of a 500.
            throw new SensorThingsConflictException("The entity is still referenced and cannot be deleted.");
        }
    }

    private static string? ReferencedDatastreamColumn(string entitySet) => entitySet switch
    {
        "Things" => "thing_id",
        "Sensors" => "sensor_id",
        "ObservedProperties" => "observed_property_id",
        _ => null
    };

    private static async Task<IReadOnlyList<DateTimeOffset>> LockObservationTimesAsync(
        SensingTables tables,
        NpgsqlConnection connection, NpgsqlTransaction transaction, long id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT phenomenon_time FROM {tables.EntityTable("Observations")} WHERE id=@id FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("id", id);
        var times = new List<DateTimeOffset>();
        await using var reader = await ExecuteCatalogReaderAsync(command, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) times.Add(reader.GetFieldValue<DateTimeOffset>(0));
        return times;
    }

    private static string ObservationTimeClause(DateTimeOffset? phenomenonTime) =>
        phenomenonTime is null ? string.Empty : " AND phenomenon_time=@observationPhenomenonTime";

    private static void BindObservationTime(NpgsqlCommand command, DateTimeOffset? phenomenonTime)
    {
        if (phenomenonTime is { } time) command.Parameters.AddWithValue("observationPhenomenonTime", NpgsqlDbType.TimestampTz, time);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonObject))]
internal sealed partial class EntityJsonContext : System.Text.Json.Serialization.JsonSerializerContext { }
