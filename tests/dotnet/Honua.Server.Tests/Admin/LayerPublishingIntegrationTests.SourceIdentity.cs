// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishSourceLayer_CompositePrimaryKey_RefusesTheRepeatingKeyColumn()
    {
        var table = $"parcels_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (
                    county_id integer,
                    parcel_no integer,
                    name text,
                    geom geometry(Point, 4326),
                    PRIMARY KEY (county_id, parcel_no));
                INSERT INTO public.{table} VALUES
                    (1, 1, 'a', ST_SetSRID(ST_Point(1, 1), 4326)),
                    (1, 2, 'b', ST_SetSRID(ST_Point(2, 2), 4326));
                """);

            var refused = await PostPublishLayerAsync(SourceRequest(new SourceShape(table)
            {
                Fields = ["county_id", "parcel_no", "name"]
            }));

            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused.Payload);
            refused.Payload.Should().Contain("primary-key-unique").And.Contain("county_id");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishSourceLayer_ViewKey_RefusesRepeatsAndAcceptsVerifiedUniqueRows()
    {
        var table = $"owners_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (id integer PRIMARY KEY, name text, geom geometry(Point, 4326));
                INSERT INTO public.{table} VALUES
                    (1, 'a', ST_SetSRID(ST_Point(1, 1), 4326)),
                    (2, 'b', ST_SetSRID(ST_Point(2, 2), 4326));
                CREATE VIEW public.{table}_joined AS
                    SELECT o.id, o.name, o.geom FROM public.{table} o CROSS JOIN generate_series(1, 2);
                CREATE VIEW public.{table}_plain AS SELECT id, name, geom FROM public.{table};
                """);

            var repeated = await PostPublishLayerAsync(SourceRequest(new SourceShape($"{table}_joined")));
            repeated.StatusCode.Should().Be(HttpStatusCode.BadRequest, repeated.Payload);
            repeated.Payload.Should().Contain("primary-key-unique").And.Contain("'id' repeats");

            var layer = await PublishLayerAsync(SourceRequest(new SourceShape($"{table}_plain")));
            _layerId = layer.StorageLayerId;
            layer.PrimaryKey.Should().Be("id");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP VIEW IF EXISTS public.{table}_joined;
                DROP VIEW IF EXISTS public.{table}_plain;
                DROP TABLE IF EXISTS public.{table};
                """);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/{storageLayerId}/features/refresh")]
    public async Task RefreshSnapshot_KeyRepeatedAfterPublish_IsRefusedAndKeepsTheSnapshot()
    {
        var table = $"unkeyed_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (id integer, name text, geom geometry(Point, 4326));
                INSERT INTO public.{table} VALUES
                    (1, 'a', ST_SetSRID(ST_Point(1, 1), 4326)),
                    (2, 'b', ST_SetSRID(ST_Point(2, 2), 4326));
                """);
            var layer = await PublishLayerAsync(SourceRequest(new SourceShape(table) { PrimaryKey = "id" }));
            _layerId = layer.StorageLayerId;
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(
                $"INSERT INTO public.{table} VALUES (2, 'c', ST_SetSRID(ST_Point(3, 3), 4326));");

            using var refresh = await _client.PostAsync(
                $"/api/v1/admin/connections/{_connectionId}/layers/{layer.StorageLayerId}/features/refresh", content: null);

            var payload = await refresh.Content.ReadAsStringAsync();
            refresh.StatusCode.Should().Be(HttpStatusCode.BadRequest, payload);
            payload.Should().Contain("primary-key-unique").And.Contain("'id' repeats");
            (await CountSnapshotRowsAsync(layer.StorageLayerId)).Should().Be(2);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishSourceLayer_UndeclaredSrid_UsesRowSridOrRequestedSrid()
    {
        var table = $"undeclared_{Guid.NewGuid():N}";
        _retainedSourceServiceName = _serviceName + "_bare";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (id integer PRIMARY KEY, name text, geom geometry(Point, 4326));
                INSERT INTO public.{table} VALUES (1, 'a', ST_SetSRID(ST_Point(10, 20), 4326));
                CREATE VIEW public.{table}_3857 AS
                    SELECT id, name, ST_Transform(geom, 3857) AS geom FROM public.{table};
                CREATE VIEW public.{table}_bare AS
                    SELECT id, name, ST_SetSRID(geom, 0) AS geom FROM public.{table};
                """);

            var transformed = await PublishLayerAsync(SourceRequest(new SourceShape($"{table}_3857") { PrimaryKey = "id", Srid = 3857 }));
            transformed.Srid.Should().Be(3857);

            var missing = await PostPublishLayerAsync(
                SourceRequest(new SourceShape($"{table}_bare") { PrimaryKey = "id", Srid = null, ServiceSuffix = "_bare" }));
            missing.StatusCode.Should().Be(HttpStatusCode.BadRequest, missing.Payload);
            missing.Payload.Should().Contain("source-srid");

            var stated = await PublishLayerAsync(
                SourceRequest(new SourceShape($"{table}_bare") { PrimaryKey = "id", ServiceSuffix = "_bare" }));
            _layerId = stated.StorageLayerId;
            stated.Srid.Should().Be(4326);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP VIEW IF EXISTS public.{table}_3857;
                DROP VIEW IF EXISTS public.{table}_bare;
                DROP TABLE IF EXISTS public.{table};
                """);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishSourceLayer_SecondGeometryColumn_PublishesTheRequestedColumn()
    {
        var table = $"buildings_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (
                    id integer PRIMARY KEY,
                    name text,
                    footprint geometry(Polygon, 4326),
                    centroid geometry(Point, 4326));
                INSERT INTO public.{table} VALUES (
                    1, 'a',
                    ST_GeomFromText('POLYGON((0 0, 0 1, 1 1, 1 0, 0 0))', 4326),
                    ST_SetSRID(ST_Point(0.5, 0.5), 4326));
                """);

            var layer = await PublishLayerAsync(SourceRequest(new SourceShape(table)
            {
                PrimaryKey = "id",
                GeometryColumn = "centroid",
                GeometryType = null
            }));
            _layerId = layer.StorageLayerId;

            layer.GeometryType.Should().Be("Point");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    private sealed record SourceShape(string Table)
    {
        public string? PrimaryKey { get; init; }

        public int? Srid { get; init; } = 4326;

        public string ServiceSuffix { get; init; } = string.Empty;

        public string GeometryColumn { get; init; } = "geom";

        public string? GeometryType { get; init; } = "Point";

        public string[] Fields { get; init; } = _idNameFields;
    }

    private PublishLayerRequest SourceRequest(SourceShape shape) => new()
    {
        Schema = "public",
        Table = shape.Table,
        LayerName = $"Source {shape.Table}",
        ServiceName = _serviceName + shape.ServiceSuffix,
        GeometryColumn = shape.GeometryColumn,
        GeometryType = shape.GeometryType,
        Srid = shape.Srid,
        PrimaryKey = shape.PrimaryKey,
        Fields = shape.Fields,
        Enabled = true
    };

    private async Task<long> CountSnapshotRowsAsync(int layerId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM features WHERE layer_id = @layerId;";
        command.Parameters.AddWithValue("layerId", layerId);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
