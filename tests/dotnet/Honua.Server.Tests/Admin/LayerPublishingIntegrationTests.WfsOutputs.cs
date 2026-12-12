// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Wfs20)]
    [Endpoint("GET /wfs")]
    public async Task WfsGeoJson_ProjectedDefaultCrs_NamesTheCrs()
    {
        var layer = await PublishProjectedSquareAsync(2264, WakeCountySquare);
        var typeName = Uri.EscapeDataString(await GetAdvertisedWfsTypeNameAsync(layer.StorageLayerId));
        var request = $"/wfs?service=WFS&version=2.0.0&request=GetFeature&typeNames={typeName}&outputFormat=application/json&count=1";

        using var projected = await GetJsonAsync(request);
        projected.RootElement.GetProperty("crs").GetProperty("properties").GetProperty("name").GetString()
            .Should().Be("urn:ogc:def:crs:EPSG::2264");

        using var geographic = await GetJsonAsync(request + "&srsName=" + Uri.EscapeDataString("urn:ogc:def:crs:EPSG::4326"));
        geographic.RootElement.TryGetProperty("crs", out _).Should().BeFalse("WGS 84 output is what GeoJSON readers assume");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Wfs20)]
    [Endpoint("GET /wfs")]
    public async Task WfsCsv_AttributesNamedIdAndGeometry_KeepEveryHeaderUnique()
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"DROP TABLE IF EXISTS public.{_tableName}; "
            + $"CREATE TABLE public.{_tableName} (fid integer PRIMARY KEY, id text, geometry text, geom geometry(Point, 4326) NOT NULL); "
            + $"INSERT INTO public.{_tableName} VALUES (1, 'source-id', 'label', ST_SetSRID(ST_Point(1, 1), 4326));");
        var layer = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Layer {_tableName}",
            ServiceName = _serviceName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "fid",
            Fields = ["fid", "id", "geometry"],
            Enabled = true,
        });
        TrackPublishedLayer(layer);
        var typeName = Uri.EscapeDataString(await GetAdvertisedWfsTypeNameAsync(layer.StorageLayerId));

        foreach (var paging in new[] { string.Empty, "&count=10&startIndex=0" })
        {
            var csv = await _client.GetStringAsync(
                $"/wfs?service=WFS&version=2.0.0&request=GetFeature&typeNames={typeName}&outputFormat=text/csv{paging}");
            var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var headers = lines[0].Split(',');
            headers.Should().OnlyHaveUniqueItems(csv);
            var row = lines[1].Split(',');
            row[Array.IndexOf(headers, "id")].Should().Be("source-id", csv);
            row[Array.IndexOf(headers, "geometry")].Should().Be("label", csv);
        }
    }
}
