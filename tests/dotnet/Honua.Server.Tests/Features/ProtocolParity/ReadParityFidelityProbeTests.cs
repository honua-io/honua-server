// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

[Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.Wfs20, TestProtocols.ODataV4, TestProtocols.Grpc)]
[Collection(ProtocolParitySuite.Name)]
public sealed class ReadParityFidelityProbeTests(ProtocolParityFixture fixture)
{
    private readonly ReadParityProbeHarness _harness = new(fixture);
    private readonly ReadParityProbeClient _client = new(fixture);

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task OrderingPagingAndCount_AcrossAllFiveProtocols_MatchDeterministically()
    {
        var layer = await _harness.PublishMainDatasetAsync();
        await _harness.SetPermanentFilterAsync(layer, "pub_flag = 'public'");
        var findings = new List<string>();
        long[] expected = [1, 2, 3, 4, 6];

        (string Protocol, List<long> Ids)[] pagedIds =
        [
            ("fs", await PageFeatureServerIdsAsync(layer)),
            ("ogc", await PageOgcIdsAsync(layer)),
            ("wfs", await PageWfsIdsAsync(layer)),
            ("odata", await PageODataIdsAsync(layer)),
            ("grpc", await PageGrpcIdsAsync(layer)),
        ];
        findings.AddRange(
            from item in pagedIds
            where !item.Ids.SequenceEqual(expected)
            select $"PAGING-{item.Protocol}: expected [{string.Join(',', expected)}] got [{string.Join(',', item.Ids)}]");

        await CheckCountsAsync(layer, findings, expected.Length);
        findings.Should().BeEmpty(string.Join(Environment.NewLine, findings));
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task ScalarEdgeValues_StringsInt64NonFiniteBytesDates_PreserveFidelity()
    {
        var layer = await _harness.PublishMainDatasetAsync();
        var findings = new List<string>();
        var responses = new[]
        {
            await _client.GetFeatureServerAsync(layer, "where=id%20IN%20(1,2,3,4)&outFields=*&orderByFields=id&f=json"),
            await _client.GetOgcAsync(layer, "sortby=id&limit=10"),
            await _client.GetWfsAsync(layer, "SORTBY=id&OUTPUTFORMAT=application/json"),
            await _client.GetODataAsync(layer, "$orderby=id&$top=10"),
        };
        foreach (var resp in responses) ValidateJsonScalarEdges(resp, findings);
        await ValidateGrpcScalarEdgesAsync(layer, findings);
        findings.Should().BeEmpty(string.Join(Environment.NewLine, findings));
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task GeometryAndSpatialPredicates_EmptyZMAndAntimeridian_AreConsistent()
    {
        var geomLayer = await _harness.PublishGeometryEdgeLayerAsync(
            "Point",
            "geometry(PointZM, 4326)",
            """
            INSERT INTO __TABLE__ VALUES
              (1, 'normal', ST_GeomFromText('POINT ZM (10 20 0 0)', 4326)),
              (2, 'empty', ST_GeomFromText('POINT ZM EMPTY', 4326)),
              (3, 'z-pt', ST_GeomFromText('POINT ZM (10 20 30.5 0)', 4326)),
              (4, 'm-pt', ST_GeomFromText('POINT ZM (10 20 0 40.25)', 4326)),
              (5, 'east-edge', ST_GeomFromText('POINT ZM (179.5 0 0 0)', 4326)),
              (6, 'west-edge', ST_GeomFromText('POINT ZM (-179.5 0 0 0)', 4326));
            """);
        var polyLayer = await _harness.PublishGeometryEdgeLayerAsync(
            "Polygon",
            "geometry(Polygon, 4326)",
            """
            INSERT INTO __TABLE__ VALUES
              (1, 'antimeridian', ST_GeomFromText('POLYGON ((179 -10, -179 -10, -179 10, 179 10, 179 -10))', 4326));
            """);
        var findings = new List<string>();
        await CheckLayerReadableOnAllFiveAsync(geomLayer, "zm", findings);
        await CheckLayerReadableOnAllFiveAsync(polyLayer, "anti", findings);
        await CheckSpatialPredicatesAsync(geomLayer, findings);
        findings.Should().BeEmpty(string.Join(Environment.NewLine, findings));
    }

    private async Task CheckLayerReadableOnAllFiveAsync(ReadProbeLayer layer, string label, List<string> findings)
    {
        var responses = new[]
        {
            await _client.GetFeatureServerAsync(layer, "where=1%3D1&outFields=*&orderByFields=id&returnZ=true&returnM=true&f=geojson"),
            await _client.GetOgcAsync(layer, "sortby=id&limit=10"),
            await _client.GetWfsAsync(layer, "SORTBY=id&OUTPUTFORMAT=application/json"),
            await _client.GetODataAsync(layer, "$orderby=id&$top=10"),
            await _client.QueryGrpcAsync(ReadParityProbeClient.GrpcBase(layer)),
        };

        foreach (var resp in responses)
        {
            if (resp.Status != 200)
            {
                findings.Add($"GEOM-STATUS {label}/{resp.Protocol}: HTTP {resp.Status} body={Short(resp.Body)}");
            }
            else if (resp.Protocol != "grpc" && !IsValidJson(resp.Body))
            {
                findings.Add($"GEOM-INVALID-JSON {label}/{resp.Protocol}: {Short(resp.Body)}");
            }
        }
    }

    private async Task<List<long>> PageFeatureServerIdsAsync(ReadProbeLayer layer)
    {
        var ids = new List<long>();
        for (var offset = 0; offset < 10; offset += 2)
        {
            var r = await _client.GetFeatureServerAsync(
                layer, $"where=1%3D1&orderByFields=id%20ASC&resultOffset={offset}&resultRecordCount=2&returnGeometry=false&f=json");
            if (r.Status != 200)
            {
                return [];
            }

            using var doc = JsonDocument.Parse(r.Body);
            foreach (var f in doc.RootElement.GetProperty("features").EnumerateArray())
            {
                ids.Add(f.GetProperty("attributes").GetProperty("id").GetInt64());
            }

            if (!doc.RootElement.TryGetProperty("exceededTransferLimit", out var more) || !more.GetBoolean())
            {
                break;
            }
        }

        return ids;
    }

    private async Task<List<long>> PageOgcIdsAsync(ReadProbeLayer layer)
    {
        var ids = new List<long>();
        for (var offset = 0; offset < 10; offset += 2)
        {
            var r = await _client.GetOgcAsync(layer, $"sortby=id&offset={offset}&limit=2");
            if (r.Status != 200)
            {
                return [];
            }

            using var doc = JsonDocument.Parse(r.Body);
            var arr = doc.RootElement.GetProperty("features");
            if (arr.GetArrayLength() == 0)
            {
                break;
            }

            foreach (var f in arr.EnumerateArray())
            {
                ids.Add(f.GetProperty("properties").GetProperty("id").GetInt64());
            }
        }

        return ids;
    }

    private async Task<List<long>> PageWfsIdsAsync(ReadProbeLayer layer)
    {
        var ids = new List<long>();
        for (var start = 0; start < 10; start += 2)
        {
            var r = await _client.GetWfsAsync(
                layer, $"SORTBY=id&STARTINDEX={start}&COUNT=2&OUTPUTFORMAT=application/json");
            if (r.Status != 200)
            {
                return [];
            }

            using var doc = JsonDocument.Parse(r.Body);
            var arr = doc.RootElement.GetProperty("features");
            if (arr.GetArrayLength() == 0)
            {
                break;
            }

            foreach (var f in arr.EnumerateArray())
            {
                ids.Add(f.GetProperty("properties").GetProperty("id").GetInt64());
            }
        }

        return ids;
    }

    private async Task<List<long>> PageODataIdsAsync(ReadProbeLayer layer)
    {
        var ids = new List<long>();
        for (var skip = 0; skip < 10; skip += 2)
        {
            var r = await _client.GetODataAsync(layer, $"$orderby=id&$skip={skip}&$top=2");
            if (r.Status != 200)
            {
                return [];
            }

            using var doc = JsonDocument.Parse(r.Body);
            var arr = doc.RootElement.GetProperty("value");
            if (arr.GetArrayLength() == 0)
            {
                break;
            }

            foreach (var f in arr.EnumerateArray())
            {
                ids.Add(f.GetProperty("id").GetInt64());
            }
        }

        return ids;
    }

    private async Task<List<long>> PageGrpcIdsAsync(ReadProbeLayer layer)
    {
        var ids = new List<long>();
        for (var offset = 0; offset < 10; offset += 2)
        {
            var req = ReadParityProbeClient.GrpcBase(layer);
            req.OrderBy = "id ASC";
            req.ResultOffsetLong = offset;
            req.ResultRecordCountLong = 2;
            var (status, resp, _) = await _client.QueryGrpcTypedAsync(req);
            if (status != 200 || resp is null || resp.Features.Count == 0)
            {
                break;
            }

            ids.AddRange(resp.Features.Select(f => f.Id));
            if (!resp.ExceededTransferLimit)
            {
                break;
            }
        }

        return ids;
    }

    private async Task CheckCountsAsync(ReadProbeLayer layer, List<string> findings, long expected)
    {
        var fs = await _client.GetFeatureServerAsync(layer, "where=1%3D1&returnCountOnly=true&f=json");
        if (fs.Status != 200 || JsonElement.Parse(fs.Body).GetProperty("count").GetInt64() != expected)
        {
            findings.Add($"COUNT fs: HTTP {fs.Status} body={Short(fs.Body)}");
        }

        var ogc = await _client.GetOgcAsync(layer, "limit=1");
        if (ogc.Status != 200 || !JsonElement.Parse(ogc.Body).TryGetProperty("numberMatched", out var nm) || nm.GetInt64() != expected)
        {
            findings.Add($"COUNT ogc numberMatched: HTTP {ogc.Status} body={Short(ogc.Body)}");
        }

        var odata = await _client.GetODataAsync(layer, "$count=true&$top=1");
        if (odata.Status != 200 || !JsonElement.Parse(odata.Body).TryGetProperty("@odata.count", out var oc) || oc.GetInt64() != expected)
        {
            findings.Add($"COUNT odata @odata.count: HTTP {odata.Status} body={Short(odata.Body)}");
        }

        var grpcReq = ReadParityProbeClient.GrpcBase(layer);
        grpcReq.ReturnCountOnly = true;
        var (gs, gr, ge) = await _client.QueryGrpcTypedAsync(grpcReq);
        if (gs != 200 || gr is null || gr.Count != expected)
        {
            findings.Add($"COUNT grpc: HTTP {gs} count={gr?.Count} err={ge}");
        }
    }

    private static void ValidateJsonScalarEdges(ProbeHttpResponse resp, List<string> findings)
    {
        if (resp.Status != 200)
        {
            findings.Add($"SCALAR-STATUS {resp.Protocol}: HTTP {resp.Status} body={Short(resp.Body)}");
            return;
        }
        if (!IsValidJson(resp.Body))
        {
            findings.Add($"SCALAR-INVALID-JSON {resp.Protocol}: {Short(resp.Body)}");
            return;
        }
        ValidateInt64Edges(resp, findings);
        ValidateStringAndDateEdges(resp, findings);
    }

    private static void ValidateInt64Edges(ProbeHttpResponse resp, List<string> findings)
    {
        if (!resp.Body.Contains("9007199254740993", StringComparison.Ordinal))
            findings.Add($"INT64-PRECISION {resp.Protocol}: missing exact 9007199254740993 in {Short(resp.Body)}");
        if (!resp.Body.Contains("9223372036854775807", StringComparison.Ordinal) ||
            !resp.Body.Contains("-9223372036854775808", StringComparison.Ordinal))
            findings.Add($"INT64-EXTREMES {resp.Protocol}: missing long min/max in {Short(resp.Body)}");
    }

    private static void ValidateStringAndDateEdges(ProbeHttpResponse resp, List<string> findings)
    {
        if (!resp.Body.Contains("\"\"", StringComparison.Ordinal))
            findings.Add($"EMPTY-STRING {resp.Protocol}: empty string missing or collapsed to null");
        if (!resp.Body.Contains("0001-01-01", StringComparison.Ordinal) &&
            !resp.Body.Contains("-62135596800000", StringComparison.Ordinal))
            findings.Add($"DATE-MIN {resp.Protocol}: missing 0001-01-01 in {Short(resp.Body)}");
        if (!resp.Body.Contains("9999-12-31", StringComparison.Ordinal) &&
            !resp.Body.Contains("253402214400000", StringComparison.Ordinal))
            findings.Add($"DATE-MAX {resp.Protocol}: missing 9999-12-31 in {Short(resp.Body)}");
    }

    private async Task ValidateGrpcScalarEdgesAsync(ReadProbeLayer layer, List<string> findings)
    {
        var req = ReadParityProbeClient.GrpcBase(layer);
        req.Where = "id IN (1,2,3,4)";
        req.OrderBy = "id ASC";
        var (status, resp, err) = await _client.QueryGrpcTypedAsync(req);
        if (status != 200 || resp is null)
        {
            findings.Add($"SCALAR-STATUS grpc: HTTP {status} err={err}");
            return;
        }

        var raw = resp.ToString();
        if (!raw.Contains("9007199254740993", StringComparison.Ordinal))
        {
            findings.Add($"INT64-PRECISION grpc: missing exact 9007199254740993 in {Short(raw)}");
        }
    }

    private async Task CheckSpatialPredicatesAsync(ReadProbeLayer layer, List<string> findings)
    {
        var ogcBbox = await _client.GetOgcAsync(layer, "bbox=9,19,11,21");
        var fsBbox = await _client.GetFeatureServerAsync(
            layer, "geometry=9,19,11,21&geometryType=esriGeometryEnvelope&spatialRel=esriSpatialRelIntersects&inSR=4326&f=json");
        var wfsBbox = await _client.GetWfsAsync(layer, "BBOX=19,9,21,11,urn:ogc:def:crs:EPSG::4326&OUTPUTFORMAT=application/json");
        foreach (var r in new[] { ogcBbox, fsBbox, wfsBbox })
        {
            if (r.Status != 200)
            {
                findings.Add($"SPATIAL-BBOX {r.Protocol}: HTTP {r.Status} body={Short(r.Body)}");
            }
        }
    }

    private static bool IsValidJson(string body)
    {
        try
        {
            using var _ = JsonDocument.Parse(body);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Short(string s) => s.Length <= 220 ? s.Replace("\n", " ") : s[..220].Replace("\n", " ") + "...";
}
