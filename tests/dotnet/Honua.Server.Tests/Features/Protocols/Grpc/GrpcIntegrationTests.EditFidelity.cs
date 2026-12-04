// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.ApplyEdits, Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_GeometryWithZAndM_IsStoredAndReadBackOnEveryProtocol()
    {
        var added = await ApplyPointAsync(new Proto.Feature(), MeasuredPoint(z: 12.5, m: 3.25));
        var objectId = added.AddResults.Should().ContainSingle().Which.ObjectId;
        try
        {
            await AssertStoredPointAsync(objectId, z: 12.5, m: 3.25);

            var updated = await ApplyPointAsync(new Proto.Feature { Id = objectId }, MeasuredPoint(z: -4.75, m: 8));
            updated.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
            await AssertStoredPointAsync(objectId, z: -4.75, m: 8);
        }
        finally
        {
            await RemoveAddedFeatureAsync(objectId);
        }
    }

    private static Proto.Geometry MeasuredPoint(double z, double m)
        => new() { Point = new Proto.PointGeometry { X = AddedFeatureX, Y = AddedFeatureY, Z = z, M = m } };

    private async Task<Proto.ApplyEditsResponse> ApplyPointAsync(Proto.Feature feature, Proto.Geometry geometry)
    {
        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = WebAppFixture.TestLayerId,
            RollbackOnFailure = true,
        };
        feature.Geometry = geometry;
        (feature.Id == 0 ? request.Adds : request.Updates).Add(feature);
        return await _client.ApplyEditsAsync(request, _headers);
    }

    private async Task AssertStoredPointAsync(long objectId, double z, double m)
    {
        var query = new Proto.QueryFeaturesRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = WebAppFixture.TestLayerId,
            ReturnGeometry = true,
        };
        query.ObjectIds.Add(objectId);
        var grpcPoint = (await _client.QueryFeaturesAsync(query, _headers)).Features.Should().ContainSingle().Which.Geometry.Point;
        (grpcPoint.Z, grpcPoint.M).Should().Be((z, m), "gRPC reads back the ordinates gRPC wrote");

        var rest = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
            $"?objectIds={objectId.ToString(CultureInfo.InvariantCulture)}&returnGeometry=true&returnZ=true&returnM=true&f=json");
        rest.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await rest.Content.ReadAsStringAsync());
        var restPoint = document.RootElement.GetProperty("features")[0].GetProperty("geometry");
        (restPoint.GetProperty("z").GetDouble(), restPoint.GetProperty("m").GetDouble())
            .Should().Be((z, m), "GeoServices REST reads back the ordinates gRPC wrote");

        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        // A dimension-typed column accepts the stored geometry only when it carries Z and M.
        command.CommandText = """
            CREATE TEMP TABLE IF NOT EXISTS measured_points (shape geometry(PointZM, 4326));
            INSERT INTO measured_points (shape)
            SELECT ST_SetSRID(geometry, 4326) FROM features WHERE layer_id = @layerId AND objectid = @objectId
            RETURNING ST_Z(shape), ST_M(shape);
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("objectId", objectId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        (reader.GetDouble(0), reader.GetDouble(1)).Should().Be((z, m), "PostGIS stores the ordinates gRPC wrote");
    }
}
