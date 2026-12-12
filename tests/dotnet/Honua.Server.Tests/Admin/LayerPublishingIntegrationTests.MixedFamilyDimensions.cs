// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [InlineData("source")]
    [InlineData("managed")]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishMixedGeometry_FlatPolygonBesideElevatedPoint_DecidesZPerFamily(string storageMode)
    {
        var table = $"mixed_dims_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (id integer PRIMARY KEY, name text NOT NULL, geom geometry CHECK (ST_SRID(geom) = 4326));
                INSERT INTO public.{table} (id, name, geom) VALUES
                    (1, 'poly', ST_GeomFromText('POLYGON((-157 21, -157 21.1, -156.9 21.1, -157 21))', 4326)),
                    (2, 'ptz', ST_GeomFromText('POINT Z (-157.8 21.3 100)', 4326));
                """);

            (await PublishFamilyHasZAsync(table, "Polygon", storageMode)).Should().BeFalse();
            (await PublishFamilyHasZAsync(table, "Point", storageMode)).Should().BeTrue();
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP VIEW IF EXISTS public.{table}__honua_pt;
                DROP VIEW IF EXISTS public.{table}__honua_pg;
                DROP TABLE IF EXISTS public.{table};
                """);
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishMixedGeometry_HasZOnFlatFamily_RefusalNamesTheRequestedFlag()
    {
        var table = $"mixed_dims_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (id integer PRIMARY KEY, name text NOT NULL, geom geometry CHECK (ST_SRID(geom) = 4326));
                INSERT INTO public.{table} (id, name, geom) VALUES
                    (1, 'poly', ST_GeomFromText('POLYGON((-157 21, -157 21.1, -156.9 21.1, -157 21))', 4326)),
                    (2, 'ptz', ST_GeomFromText('POINT Z (-157.8 21.3 100)', 4326));
                """);

            var refused = await PostPublishLayerAsync(new PublishLayerRequest
            {
                Schema = "public",
                Table = table,
                LayerName = $"Mixed elevated polygon {table}",
                ServiceName = _serviceName,
                GeometryColumn = "geom",
                GeometryType = "Polygon",
                HasZ = true,
                Srid = 4326,
                PrimaryKey = "id",
                Fields = _idNameFields,
                Enabled = true
            });

            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused.Payload);
            refused.Payload.Should().Contain("hasZ was requested").And.NotContain("hasM");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP VIEW IF EXISTS public.{table}__honua_pg;
                DROP TABLE IF EXISTS public.{table};
                """);
        }
    }

    private async Task<bool> PublishFamilyHasZAsync(string table, string family, string storageMode)
    {
        var request = FamilyDimensionRequest(table, family, storageMode);
        await PublishLayerAsync(request);
        return _fixture.GetCurrentV2GraphSnapshot().Graph.Resources
            .Single(resource => resource.Metadata.Name == request.LayerName)
            .Display!.HasZ;
    }

    private PublishLayerRequest FamilyDimensionRequest(string table, string family, string storageMode) => new()
    {
        Schema = "public",
        Table = table,
        LayerName = $"Mixed {family} {storageMode} {table}",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = family,
        Srid = 4326,
        PrimaryKey = "id",
        Fields = _idNameFields,
        StorageMode = storageMode,
        Enabled = true
    };
}
