// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Operation(Operations.Update)]
    [Operation(Operations.Delete)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/extents/refresh")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    [Endpoint("PUT /api/v1/admin/connections/{id}/layers/{storageLayerId}/enabled")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/layers/{storageLayerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task SourceLayerLifecycle_ReadOnlyLogin_KeepsTheCatalogInTheMetadataDatabase()
    {
        var database = await CreateConnectionDatabaseAsync();
        var role = $"reader_{Guid.NewGuid():N}";
        var readOnlyConnectionId = Guid.Empty;
        try
        {
            var ownerConnectionString = BuildConnectionString(database);
            await CreatePostGisTableAsync(ownerConnectionString, _tableName);
            var readOnly = await CreateReadOnlyLoginAsync(ownerConnectionString, database, role);
            var customerBefore = await DescribeCustomerDatabaseAsync(ownerConnectionString);
            readOnlyConnectionId = await CreateTransientSecureConnectionAsync(readOnly, $"reader-{Guid.NewGuid():N}");

            var layer = await PublishLayerAsync(
                SourceRequest(new SourceShape(_tableName) { PrimaryKey = "id" }), readOnlyConnectionId.ToString());
            (await CountMetadataCatalogRowsAsync(layer.StorageLayerId, readOnlyConnectionId)).Should().Be(1);
            await AssertCollectionItemCountAsync(layer.StorageLayerId, 1);
            await RefreshToggleAndDeleteAsync(readOnlyConnectionId, layer.StorageLayerId);

            (await CountMetadataCatalogRowsAsync(layer.StorageLayerId, readOnlyConnectionId)).Should().Be(0);
            (await DescribeCustomerDatabaseAsync(ownerConnectionString)).Should().Be(customerBefore);
            (await ScalarAsync(ownerConnectionString, "SELECT to_regnamespace('honua') IS NULL")).Should().Be(true);
        }
        finally
        {
            if (readOnlyConnectionId != Guid.Empty)
            {
                await DeleteSecureConnectionAsync(readOnlyConnectionId);
            }

            await DropConnectionDatabaseAsync(database);
            await ExecuteAsync(BuildAdminConnectionString(), $"DROP ROLE IF EXISTS {role};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishOneGeometryTypeOfMixedTable_InAnotherDatabase_IsRefusedWithoutCreatingAView()
    {
        var database = await CreateConnectionDatabaseAsync();
        var connectionId = Guid.Empty;
        try
        {
            var connectionString = BuildConnectionString(database);
            await ExecuteAsync(connectionString, $"""
                CREATE EXTENSION IF NOT EXISTS postgis;
                CREATE TABLE public.{_tableName} (id integer PRIMARY KEY, name text, geom geometry(Geometry, 4326));
                INSERT INTO public.{_tableName} VALUES
                    (1, 'point', ST_SetSRID(ST_Point(1, 1), 4326)),
                    (2, 'line', ST_SetSRID(ST_MakeLine(ST_Point(0, 0), ST_Point(1, 1)), 4326));
                """);
            var customerBefore = await DescribeCustomerDatabaseAsync(connectionString);
            connectionId = await CreateTransientSecureConnectionAsync(connectionString, $"mixed-{Guid.NewGuid():N}");

            var refused = await PostPublishLayerAsync(
                SourceRequest(new SourceShape(_tableName) { PrimaryKey = "id", GeometryType = "Point" }), connectionId);

            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused.Payload);
            refused.Payload.Should().Contain("mixes geometry types");
            (await DescribeCustomerDatabaseAsync(connectionString)).Should().Be(customerBefore);
        }
        finally
        {
            if (connectionId != Guid.Empty)
            {
                await DeleteSecureConnectionAsync(connectionId);
            }

            await DropConnectionDatabaseAsync(database);
        }
    }

    private async Task<string> CreateReadOnlyLoginAsync(string ownerConnectionString, string database, string role)
    {
        await ExecuteAsync(ownerConnectionString, $"""
            CREATE ROLE {role} LOGIN PASSWORD 'reader-secret';
            REVOKE TEMPORARY ON DATABASE {database} FROM PUBLIC;
            REVOKE CREATE ON SCHEMA public FROM PUBLIC;
            GRANT USAGE ON SCHEMA public TO {role};
            GRANT SELECT ON public.{_tableName} TO {role};
            ALTER ROLE {role} SET default_transaction_read_only = on;
            """);
        return new NpgsqlConnectionStringBuilder(ownerConnectionString) { Username = role, Password = "reader-secret" }
            .ConnectionString;
    }

    private async Task RefreshToggleAndDeleteAsync(Guid connectionId, int layerId)
    {
        var layersRoute = $"/api/v1/admin/connections/{connectionId}/layers";
        await AssertSucceedsAsync(_client.PostAsync($"{layersRoute}/extents/refresh?serviceName={_serviceName}", null));
        await AssertSucceedsAsync(_client.PostAsync($"{layersRoute}/{layerId}/features/refresh", null));
        foreach (var enabled in new[] { false, true })
        {
            using var change = JsonContent.Create(new LayerEnabledRequest { Enabled = enabled }, options: _jsonOptions);
            await AssertSucceedsAsync(_client.PutAsync($"{layersRoute}/{layerId}/enabled?serviceName={_serviceName}", change));
        }

        await AssertSucceedsAsync(_client.DeleteAsync($"{layersRoute}/{layerId}"));
        await AssertSucceedsAsync(_client.DeleteAsync($"/api/v1/admin/connections/{connectionId}/services/{_serviceName}"));
    }

    private static async Task AssertSucceedsAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task AssertCollectionItemCountAsync(int layerId, int expected)
    {
        using var response = await _client.GetAsync($"/ogc/features/collections/{layerId}/items?f=json&limit=10");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(expected, payload);
    }

    private async Task<long> CountMetadataCatalogRowsAsync(int layerId, Guid connectionId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*) FROM honua.layers
            WHERE layer_id = @layerId AND source_connection_id = @connectionId;
            """;
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("connectionId", connectionId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // Every relation the database holds outside the system catalogs, with the source table's rows.
    private async Task<string> DescribeCustomerDatabaseAsync(string ownerConnectionString)
        => (string)(await ScalarAsync(ownerConnectionString, $"""
            SELECT string_agg(n.nspname || '.' || c.relname || ':' || c.relkind::text, ',' ORDER BY n.nspname, c.relname)
                || '|' || (SELECT string_agg(t::text, ',' ORDER BY t.id) FROM public.{_tableName} AS t)
            FROM pg_class AS c
            JOIN pg_namespace AS n ON n.oid = c.relnamespace
            WHERE n.nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast')
            """))!;

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Operation(Operations.Update)]
    [Endpoint("GET /api/v1/admin/connections")]
    [Endpoint("PUT /api/v1/admin/connections/{id}")]
    [Endpoint("GET /api/v1/admin/connections/{id}/layers")]
    public async Task DeactivatedConnection_StaysListedAndItsLayersAnswerServiceUnavailable()
    {
        var layer = await PublishLayerAsync(SourceRequest(new SourceShape(_tableName) { PrimaryKey = "id" }));
        _layerId = layer.StorageLayerId;
        try
        {
            await PutConnectionAsync(new { isActive = false });

            (await ListConnectionStatesAsync(string.Empty)).Should().Contain(_connectionId, false);
            (await ListConnectionStatesAsync("?isActive=false")).Should().ContainKey(_connectionId);
            (await ListConnectionStatesAsync("?isActive=true")).Should().NotContainKey(_connectionId);

            using var layers = await _client.GetAsync($"/api/v1/admin/connections/{_connectionId}/layers?serviceName={_serviceName}");
            var payload = await layers.Content.ReadAsStringAsync();
            layers.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, payload);
            payload.Should().Contain("data connection behind this resource is inactive");
        }
        finally
        {
            await PutConnectionAsync(new { isActive = true });
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    public async Task DeactivatedConnection_PublicProtocolsAnswerServiceUnavailable()
    {
        var layer = await PublishLayerAsync(SourceRequest(new SourceShape(_tableName) { PrimaryKey = "id" }));
        TrackPublishedLayer(layer);
        var typeName = await GetAdvertisedWfsTypeNameAsync(layer.StorageLayerId);
        try
        {
            await PutConnectionAsync(new { isActive = false });

            string[] statusPaths =
            [
                $"/ogc/features/collections/{layer.StorageLayerId}/items?f=json",
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={Uri.EscapeDataString(typeName)}",
                $"/odata/Layers({layer.StorageLayerId})/Features"
            ];
            foreach (var path in statusPaths)
            {
                using var response = await _client.GetAsync(path);
                var payload = await response.Content.ReadAsStringAsync();
                response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, $"{path}: {payload}");
                payload.Should().Contain("inactive", path);
            }

            using var query = await _client.GetAsync(
                $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?f=json&where=1%3D1&outFields=*");
            var queryPayload = await query.Content.ReadAsStringAsync();
            queryPayload.Should().Contain("503").And.Contain("inactive").And.NotContain("features");
        }
        finally
        {
            await PutConnectionAsync(new { isActive = true });
        }
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task ValidateTable_SlowAndLargeSources_WarnInsteadOfFailing()
    {
        var table = $"slow_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (id integer PRIMARY KEY, name text, geom geometry(Point, 4326));
                INSERT INTO public.{table} SELECT i, 'n' || i, ST_SetSRID(ST_Point(i, i), 4326) FROM generate_series(1, 3) i;
                CREATE FUNCTION public.{table}_pause(value anyelement) RETURNS anyelement
                    LANGUAGE plpgsql VOLATILE AS $$ BEGIN PERFORM pg_sleep(0.7); RETURN value; END $$;
                CREATE VIEW public.{table}_view AS
                    SELECT public.{table}_pause(id) AS id, name, public.{table}_pause(geom) AS geom FROM public.{table};
                """);
            var publisher = CreateBoundedPublisher(new LayerPublishingOptions
            {
                ValidationSampleRows = 2,
                ValidationTimeoutSeconds = 1,
                AsyncPublishRowThreshold = 1
            });
            var connectionString = _fixture.Postgres.ConnectionString;

            var sampled = await publisher.ValidateTableForPublishAsync(connectionString, ValidationOf(table));
            sampled.Checks.Should().Contain(check => check.Code == "sampled-scan" && check.Severity == "warning");
            sampled.IsValid.Should().BeTrue(string.Join("; ", sampled.Checks.Select(check => check.Message)));

            var slow = await publisher.ValidateTableForPublishAsync(connectionString, ValidationOf($"{table}_view"));
            slow.Checks.Should().Contain(check => check.Code == "geometry-scan" && check.Severity == "warning");
            slow.Checks.Should().Contain(check => check.Code == "primary-key-unique" && check.Message.Contains("did not finish"));

            (await publisher.CountSourceRowsAsync(connectionString, "public", $"{table}_view")).Should().BeGreaterThan(1);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP VIEW IF EXISTS public.{table}_view;
                DROP FUNCTION IF EXISTS public.{table}_pause(anyelement);
                DROP TABLE IF EXISTS public.{table};
                """);
        }
    }

    private TablePublishValidationRequest ValidationOf(string table) => new()
    {
        ConnectionId = _connectionId,
        Schema = "public",
        Table = table,
        LayerName = table,
        GeometryColumn = "geom",
        PrimaryKey = "id",
        TargetSrid = 4326,
        Fields = _idNameFields
    };

    private PostgreSqlLayerPublishingService CreateBoundedPublisher(LayerPublishingOptions options)
    {
        var services = _fixture.Services;
        return new PostgreSqlLayerPublishingService(
            services.GetRequiredService<ITableDiscoveryService>(),
            services.GetRequiredService<Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphStore>(),
            services.GetRequiredService<ILogger<PostgreSqlLayerPublishingService>>(),
            services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Database:Schema"],
            featureStoreConnections: services.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
            publishingOptions: options,
            schemaConfiguration: services.GetRequiredService<Honua.Db.Postgres.Features.Infrastructure.PostgresSchemaConfiguration>());
    }

    private async Task PutConnectionAsync(object update)
    {
        using var response = await _client.PutAsJsonAsync($"/api/v1/admin/connections/{_connectionId}", update);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task<Dictionary<Guid, bool>> ListConnectionStatesAsync(string query)
    {
        using var response = await _client.GetAsync($"/api/v1/admin/connections{query}");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.GetProperty("data").EnumerateArray().ToDictionary(
            connection => connection.GetProperty("connectionId").GetGuid(),
            connection => connection.GetProperty("isActive").GetBoolean());
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
