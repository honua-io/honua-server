// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Honua.Server.Tests.Features.Protocols.Grpc;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private sealed record DimensionCase(string Seed, string Added, string Updated);

    private static readonly Dictionary<string, DimensionCase> DimensionCases = new()
    {
        ["PointZ"] = new("POINT Z (1 2 3)", "POINT Z (4 5 6)", "POINT Z (4 5 7.5)"),
        ["PolygonZM"] = new(
            "POLYGON ZM ((0 0 1 2, 1 0 1 2, 1 1 1 2, 0 0 1 2))",
            "POLYGON ZM ((5 5 3 4, 6 5 3 4, 6 6 3 4, 5 5 3 4))",
            "POLYGON ZM ((5 5 -3 8, 6 5 -3 8, 6 6 -3 8, 5 5 -3 8))"),
    };

    public static TheoryData<string> DimensionTypes() => [.. DimensionCases.Keys];

    // An editable layer is a managed copy; the dimension-typed source stays read-only.
    [IntegrationTheory]
    [MemberData(nameof(DimensionTypes))]
    [Operation(Operations.Create, Operations.ApplyEdits, Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.Grpc)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task PublishDimensionTypedTable_KeepsZAndMThroughGrpcReadsAndEdits(string geometryType)
    {
        var shapes = DimensionCases[geometryType];
        await CreateDimensionTableAsync(_tableName, geometryType, shapes.Seed);
        await CreateDimensionTableAsync(_nonCanonicalIdTableName, geometryType, shapes.Seed);
        await UseServerFeatureStoreConnectionAsync();
        TrackPublishedLayer(await PublishLayerAsync(DimensionLayer(_tableName, geometryType, "managed")));
        var source = await PublishLayerAsync(DimensionLayer(_nonCanonicalIdTableName, geometryType, "source"));
        using var grpc = LayerGrpcClient.Create(_fixture);

        (await grpc.ReadVerticesAsync(_serviceName, source.ServiceLayerIndex!.Value)).Should().Equal(Vertices(shapes.Seed));
        (await grpc.ReadVerticesAsync(_serviceName, _layerIndex.Value)).Should().Equal(Vertices(shapes.Seed));

        var objectId = await grpc.AddAsync(_serviceName, _layerIndex.Value, ProtoGeometry(shapes.Added));
        (await grpc.ReadVerticesAsync(_serviceName, _layerIndex.Value, objectId)).Should().Equal(Vertices(shapes.Added));
        await grpc.UpdateAsync(_serviceName, _layerIndex.Value, new Proto.Feature { Id = objectId, Geometry = ProtoGeometry(shapes.Updated) });
        (await grpc.ReadVerticesAsync(_serviceName, _layerIndex.Value, objectId)).Should().Equal(Vertices(shapes.Updated));
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Protocol(TestProtocols.Grpc)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_FeatureLimitWithLargeGeometries_StoresEveryFeature()
    {
        const int featureLimit = 500;
        await CreateDimensionTableAsync(_tableName, "Polygon", "POLYGON ((0 0, 1 0, 1 1, 0 0))");
        await UseServerFeatureStoreConnectionAsync();
        TrackPublishedLayer(await PublishLayerAsync(DimensionLayer(_tableName, "Polygon", "managed")));
        using var grpc = LayerGrpcClient.Create(_fixture);

        var response = await grpc.ApplyAsync(_serviceName, _layerIndex.Value, GrpcLargeEdits.Create(featureLimit));

        response.AddResults.Should().HaveCount(featureLimit).And.OnlyContain(static added => added.Success);
        (await grpc.ReadVerticesAsync(_serviceName, _layerIndex.Value, response.AddResults[^1].ObjectId))
            .Should().HaveCount(GrpcLargeEdits.VerticesPerFeature);
    }

    private PublishLayerRequest DimensionLayer(string table, string geometryType, string storageMode)
    {
        var baseType = geometryType.TrimEnd('Z', 'M');
        var dimensions = geometryType[baseType.Length..];
        return new()
        {
            Schema = _schema,
            Table = table,
            LayerName = $"Layer {table}",
            GeometryColumn = "geom",
            GeometryType = baseType,
            HasZ = dimensions.Contains('Z', StringComparison.Ordinal),
            HasM = dimensions.Contains('M', StringComparison.Ordinal),
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNamePopulationFields,
            ServiceName = _serviceName,
            Enabled = true,
            StorageMode = storageMode,
            Capabilities = storageMode == "managed" ? ["Query", "Create", "Update", "Delete"] : ["Query"],
        };
    }

    private async Task CreateDimensionTableAsync(string table, string geometryType, string seed)
        => await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            DROP TABLE IF EXISTS public.{table};
            CREATE TABLE public.{table} (
                id SERIAL PRIMARY KEY,
                name TEXT NOT NULL,
                population INTEGER,
                geom geometry({geometryType}, 4326) NOT NULL
            );
            INSERT INTO public.{table} (name, population, geom) VALUES ('seed', 1, ST_GeomFromText('{seed}', 4326));
            """);

    // Built by hand from the WKT ordinates, so neither side of the comparison uses the server's encoder.
    private static Proto.Geometry ProtoGeometry(string wkt)
    {
        var geometry = new WKTReader().Read(wkt);
        if (geometry is not Polygon polygon)
        {
            var point = ProtoCoordinate(geometry.Coordinate);
            var proto = new Proto.PointGeometry { X = point.X, Y = point.Y };
            if (point.HasZ)
            {
                proto.Z = point.Z;
            }

            if (point.HasM)
            {
                proto.M = point.M;
            }

            return new Proto.Geometry { Point = proto };
        }

        var ring = new Proto.CoordinateSequence();
        ring.Coords.AddRange(polygon.ExteriorRing.Coordinates.Select(ProtoCoordinate));
        return new Proto.Geometry { Polygon = new Proto.PolygonGeometry { Rings = { ring } } };
    }

    private static Proto.Coordinate ProtoCoordinate(Coordinate source)
    {
        var coordinate = new Proto.Coordinate { X = source.X, Y = source.Y };
        if (!double.IsNaN(source.Z))
        {
            coordinate.Z = source.Z;
        }

        if (!double.IsNaN(source.M))
        {
            coordinate.M = source.M;
        }

        return coordinate;
    }

    private static string[] Vertices(string wkt)
        => [.. new WKTReader().Read(wkt).Coordinates.Select(Vertex)];

    private static string[] Vertices(Proto.Geometry geometry)
        => geometry.ShapeCase == Proto.Geometry.ShapeOneofCase.Point
            ? [Vertex(new CoordinateZM(
                geometry.Point.X, geometry.Point.Y, geometry.Point.HasZ ? geometry.Point.Z : double.NaN, geometry.Point.HasM ? geometry.Point.M : double.NaN))]
            : [.. PolygonRings(geometry).SelectMany(static ring => ring.Coords).Select(static vertex => Vertex(new CoordinateZM(
                vertex.X, vertex.Y, vertex.HasZ ? vertex.Z : double.NaN, vertex.HasM ? vertex.M : double.NaN)))];

    // A managed copy stores polygons as MultiPolygon.
    private static IEnumerable<Proto.CoordinateSequence> PolygonRings(Proto.Geometry geometry)
        => geometry.ShapeCase == Proto.Geometry.ShapeOneofCase.MultiPolygon
            ? geometry.MultiPolygon.Polygons.SelectMany(static polygon => polygon.Rings)
            : geometry.Polygon.Rings;

    private static string Vertex(Coordinate vertex)
        => string.Create(CultureInfo.InvariantCulture, $"{vertex.X} {vertex.Y} {vertex.Z} {vertex.M}");

    private sealed class LayerGrpcClient : IDisposable
    {
        private readonly GrpcChannel _channel;
        private readonly Proto.FeatureService.FeatureServiceClient _client;
        private readonly Metadata _headers;

        private LayerGrpcClient(GrpcChannel channel, Metadata headers)
        {
            _channel = channel;
            _client = new Proto.FeatureService.FeatureServiceClient(channel);
            _headers = headers;
        }

        public static LayerGrpcClient Create(WebAppFixture fixture)
        {
            var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, fixture.CreateHandler()),
            });
            var headers = new Metadata
            {
                { "X-API-Key", WebAppFixture.SharedAdminPassword },
                { "X-Honua-Test-Schema", fixture.CurrentSchema! },
            };
            return new LayerGrpcClient(channel, headers);
        }

        public async Task<string[]> ReadVerticesAsync(string service, int layer, params long[] objectIds)
        {
            var query = new Proto.QueryFeaturesRequest { ServiceId = service, LayerId = layer, ReturnGeometry = true };
            query.ObjectIds.AddRange(objectIds);
            var response = await _client.QueryFeaturesAsync(query, _headers);
            return Vertices(response.Features.Should().ContainSingle().Which.Geometry);
        }

        public async Task<long> CountIntersectingWgs84Async(string service, int layer, Proto.Geometry filter)
        {
            var query = new Proto.QueryFeaturesRequest
            {
                ServiceId = service,
                LayerId = layer,
                ReturnCountOnly = true,
                SpatialFilter = new Proto.SpatialFilter
                {
                    SpatialRelationship = Proto.SpatialRelationship.Intersects,
                    SpatialReference = new Proto.SpatialReference { Wkid = 4326 },
                    Geometry = filter,
                },
            };
            var response = await _client.QueryFeaturesAsync(query, _headers);
            return response.Count;
        }

        public async Task<Proto.ApplyEditsResponse> ApplyAsync(string service, int layer, Proto.ApplyEditsRequest request)
        {
            request.ServiceId = service;
            request.LayerId = layer;
            return await _client.ApplyEditsAsync(request, _headers);
        }

        public async Task<long> AddAsync(string service, int layer, Proto.Geometry geometry)
        {
            var request = NewEditsRequest(service, layer);
            request.Adds.Add(new Proto.Feature { Geometry = geometry, Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "grpc" } } });
            var response = await _client.ApplyEditsAsync(request, _headers);
            return response.AddResults.Should().ContainSingle().Which.ObjectId;
        }

        public async Task UpdateAsync(string service, int layer, Proto.Feature update)
        {
            var request = NewEditsRequest(service, layer);
            request.Updates.Add(update);
            var response = await _client.ApplyEditsAsync(request, _headers);
            response.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        }

        public async Task DeleteAsync(string service, int layer, long objectId)
        {
            var request = NewEditsRequest(service, layer);
            request.Deletes.Add(objectId);
            var response = await _client.ApplyEditsAsync(request, _headers);
            response.DeleteResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        }

        public void Dispose() => _channel.Dispose();

        private static Proto.ApplyEditsRequest NewEditsRequest(string service, int layer)
            => new() { ServiceId = service, LayerId = layer, RollbackOnFailure = true };
    }
}
