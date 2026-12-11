// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task ValidateTable_GenericColumnBeyondTheSample_KeepsTheRequestedFamilyFilter()
    {
        var table = $"shapes_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (id integer PRIMARY KEY, name text, geom geometry(Geometry, 4326));
                INSERT INTO public.{table} VALUES
                    (1, 'a', ST_SetSRID(ST_Point(1, 1), 4326)),
                    (2, 'b', ST_SetSRID(ST_Point(2, 2), 4326)),
                    (3, 'c', ST_GeomFromText('POLYGON((0 0, 0 1, 1 1, 1 0, 0 0))', 4326));
                """);
            var publisher = CreateBoundedPublisher(new LayerPublishingOptions { ValidationSampleRows = 2 });

            var validation = await publisher.ValidateTableForPublishAsync(_fixture.Postgres.ConnectionString, new TablePublishValidationRequest
            {
                ConnectionId = _connectionId,
                Schema = "public",
                Table = table,
                LayerName = table,
                GeometryColumn = "geom",
                GeometryType = "Point",
                PrimaryKey = "id",
                TargetSrid = 4326,
                Fields = _idNameFields
            });

            validation.Checks.Should().Contain(
                check => check.Code == "mixed-geometry" && check.Severity == "warning",
                string.Join("; ", validation.Checks.Select(check => $"{check.Code}/{check.Severity}: {check.Message}")));
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishSourceLayer_UntaggedRowsIntoServiceOfAnotherSrid_IsRefused()
    {
        var table = $"untagged_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (id integer PRIMARY KEY, name text, geom geometry(Point, 4326));
                INSERT INTO public.{table} VALUES (1, 'a', ST_SetSRID(ST_Point(10, 20), 4326));
                CREATE VIEW public.{table}_bare AS SELECT id, name, ST_SetSRID(geom, 0) AS geom FROM public.{table};
                """);
            var layer = await PublishLayerAsync(SourceRequest(new SourceShape(table) { PrimaryKey = "id" }));
            _layerId = layer.StorageLayerId;

            var refused = await PostPublishLayerAsync(
                SourceRequest(new SourceShape($"{table}_bare") { PrimaryKey = "id", Srid = 3857 }));

            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused.Payload);
            refused.Payload.Should().Contain("source-srid").And.Contain("3857");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP VIEW IF EXISTS public.{table}_bare;
                DROP TABLE IF EXISTS public.{table};
                """);
        }
    }
}
