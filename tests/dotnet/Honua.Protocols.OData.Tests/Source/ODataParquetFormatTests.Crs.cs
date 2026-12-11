// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;

namespace Honua.Server.Tests.Features.Protocols.OData;

public sealed partial class ODataParquetFormatTests
{
    private const int StatePlaneNewYorkLongIslandSrid = 2263;
    private const int WebMercatorSrid = 3857;

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Features({layerId})?$format=parquet")]
    public async Task Features_FormatParquet_LayerCrsWithoutProjJson_WritesWgs84AndNamesIt()
    {
        await ReprojectTestLayerAsync(StatePlaneNewYorkLongIslandSrid);

        var response = await _fixture.Client.GetAsync(
            $"/odata/Features({TestLayerId})?$format=parquet&$top=100");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be(ParquetContentType);
        ReadContentCrs(response).Should().Be("<http://www.opengis.net/def/crs/OGC/1.3/CRS84>");

        var decoded = await DecodeAsync(await response.Content.ReadAsByteArrayAsync());
        var sanFrancisco = SeededCities[0];
        var point = (Point)decoded.Rows.Single(row => row.ObjectId == sanFrancisco.ObjectId).Geometry!;
        point.X.Should().BeApproximately(sanFrancisco.X, 1e-6);
        point.Y.Should().BeApproximately(sanFrancisco.Y, 1e-6);
        AssertGeoMetadata(decoded.GeoMetadata);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Features({layerId})?$format=parquet")]
    public async Task Features_FormatParquet_LayerCrsWithProjJson_KeepsLayerCrs()
    {
        await ReprojectTestLayerAsync(WebMercatorSrid);

        var response = await _fixture.Client.GetAsync(
            $"/odata/Features({TestLayerId})?$format=parquet&$top=100");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        ReadContentCrs(response).Should().Be("<http://www.opengis.net/def/crs/EPSG/0/3857>");

        var decoded = await DecodeAsync(await response.Content.ReadAsByteArrayAsync());
        var point = (Point)decoded.Rows.Single(row => row.ObjectId == SeededCities[0].ObjectId).Geometry!;
        point.X.Should().BeApproximately(-13627665.27, 1.0, "the layer stays in Web Mercator metres");
    }

    private static string ReadContentCrs(HttpResponseMessage response)
    {
        response.Headers.TryGetValues("Content-Crs", out var values).Should().BeTrue(
            "a GeoParquet response names the CRS it wrote");
        return values!.Single();
    }

    private async Task ReprojectTestLayerAsync(int srid)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using (var connection = await _fixture.Postgres.GetConnectionAsync(schema))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE features SET geometry = ST_Transform(geometry, @srid) WHERE layer_id = @layerId AND geometry IS NOT NULL;";
            command.Parameters.AddWithValue("srid", srid);
            command.Parameters.AddWithValue("layerId", TestLayerId);
            await command.ExecuteNonQueryAsync();
        }

        _fixture.MutateV2Graph(graph =>
        {
            var publication = graph.Publications.First(candidate => candidate.LayerIndex == TestLayerId);
            return graph with
            {
                Resources = graph.Resources
                    .Select(resource => resource.Metadata?.Id == publication.ResourceId
                        ? resource with
                        {
                            Spatial = (resource.Spatial ?? new MetadataV2ObjectSpatial()) with
                            {
                                SpatialReference = new MetadataV2SpatialReference
                                {
                                    Srid = srid,
                                    Crs = $"EPSG:{srid}",
                                    IsGeographic = false,
                                },
                                StorageCrs = null,
                            },
                        }
                        : resource)
                    .ToArray(),
            };
        });
    }
}
