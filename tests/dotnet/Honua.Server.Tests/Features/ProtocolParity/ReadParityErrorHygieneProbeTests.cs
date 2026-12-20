// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

[Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.Wfs20, TestProtocols.ODataV4, TestProtocols.Grpc)]
[Collection(ProtocolParitySuite.Name)]
public sealed class ReadParityErrorHygieneProbeTests(ProtocolParityFixture fixture)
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
    public async Task MalformedInputs_AcrossAllFiveProtocols_Return4xxWithoutInternalLeaks()
    {
        var layer = await _harness.PublishMainDatasetAsync();
        var findings = new List<string>();
        var responses = await CollectMalformedResponsesAsync(layer);

        foreach (var resp in responses)
        {
            var effectiveStatus = EffectiveStatus(resp);
            if (effectiveStatus is < 400 or >= 500)
            {
                findings.Add($"BAD-STATUS {resp.Protocol}: expected 4xx got {effectiveStatus} (http {resp.Status}) body='{Short(resp.Body)}'");
            }

            try
            {
                ReadParityProbeClient.AssertNoInternalLeak(resp, layer.TableName);
            }
            catch (InvalidOperationException ex)
            {
                findings.Add(ex.Message);
            }
        }

        findings.Should().BeEmpty(
            "malformed query inputs must return clean 4xx without leaking internals:{0}{1}",
            Environment.NewLine,
            string.Join(Environment.NewLine, findings));
    }

    private async Task<List<ProbeHttpResponse>> CollectMalformedResponsesAsync(ReadProbeLayer layer)
    {
        var list = new List<ProbeHttpResponse>();
        list.AddRange(await CollectFeatureServerMalformedAsync(layer));
        list.AddRange(await CollectOgcMalformedAsync(layer));
        list.AddRange(await CollectWfsMalformedAsync(layer));
        list.AddRange(await CollectODataMalformedAsync(layer));
        list.AddRange(await CollectGrpcMalformedAsync(layer));
        return list;
    }

    private async Task<List<ProbeHttpResponse>> CollectFeatureServerMalformedAsync(ReadProbeLayer layer) =>
    [
        await _client.GetFeatureServerAsync(layer, "where=name%20%3D%20%27unterminated&f=json"),
        await _client.GetFeatureServerAsync(layer, "where=name%20%3D%20%27a%00b%27&f=json"),
        await _client.GetFeatureServerAsync(layer, "where=no_such_col%20%3D%201&f=json"),
        await _client.GetFeatureServerAsync(layer, "geometry=1,2,3&geometryType=esriGeometryEnvelope&f=json"),
        await _client.GetFeatureServerAsync(layer, "outSR=9999999&f=json"),
        await _client.GetFeatureServerAsync(layer, "resultRecordCount=-1&f=json"),
        await _client.GetFeatureServerAsync(layer, "resultOffset=-5&f=json"),
        await _client.GetFeatureServerAsync(layer, "resultRecordCount=99999999999999999999&f=json"),
    ];

    private async Task<List<ProbeHttpResponse>> CollectOgcMalformedAsync(ReadProbeLayer layer) =>
    [
        await _client.GetOgcAsync(layer, "filter-lang=cql2-text&filter=name%20%3D%20%27unterminated"),
        await _client.GetOgcAsync(layer, "filter-lang=cql2-text&filter=name%20%3D%20%27a%00b%27"),
        await _client.GetOgcAsync(layer, "filter-lang=cql2-text&filter=no_such_col%20%3D%201"),
        await _client.GetOgcAsync(layer, "bbox=1,2,3"),
        await _client.GetOgcAsync(layer, "bbox=NaN,0,1,1"),
        await _client.GetOgcAsync(layer, "crs=http://www.opengis.net/def/crs/EPSG/0/9999999"),
        await _client.GetOgcAsync(layer, "limit=-1"),
        await _client.GetOgcAsync(layer, "offset=-5"),
        await _client.GetOgcAsync(layer, "limit=99999999999999999999"),
    ];

    private async Task<List<ProbeHttpResponse>> CollectWfsMalformedAsync(ReadProbeLayer layer) =>
    [
        await _client.GetWfsAsync(layer, "BBOX=1,2,3&OUTPUTFORMAT=application/json"),
        await _client.GetWfsAsync(layer, "SRSNAME=urn:ogc:def:crs:EPSG::9999999&OUTPUTFORMAT=application/json"),
        await _client.GetWfsAsync(layer, "COUNT=-1&OUTPUTFORMAT=application/json"),
        await _client.GetWfsAsync(layer, "STARTINDEX=-5&OUTPUTFORMAT=application/json"),
        await _client.GetWfsAsync(layer, "COUNT=99999999999999999999&OUTPUTFORMAT=application/json"),
    ];

    private async Task<List<ProbeHttpResponse>> CollectODataMalformedAsync(ReadProbeLayer layer) =>
    [
        await _client.GetODataAsync(layer, "$filter=name%20eq%20%27unterminated"),
        await _client.GetODataAsync(layer, "$filter=no_such_col%20eq%201"),
        await _client.GetODataAsync(layer, "$top=-1"),
        await _client.GetODataAsync(layer, "$skip=-5"),
        await _client.GetODataAsync(layer, "$top=99999999999999999999"),
    ];

    private async Task<List<ProbeHttpResponse>> CollectGrpcMalformedAsync(ReadProbeLayer layer)
    {
        var nul = ReadParityProbeClient.GrpcBase(layer);
        nul.Where = "name = 'a\0b'";
        var badWhere = ReadParityProbeClient.GrpcBase(layer);
        badWhere.Where = "name = 'unterminated";
        var negLimit = ReadParityProbeClient.GrpcBase(layer);
        negLimit.ResultRecordCountLong = -1;
        var negOffset = ReadParityProbeClient.GrpcBase(layer);
        negOffset.ResultOffsetLong = -5;
        return
        [
            await _client.QueryGrpcAsync(nul),
            await _client.QueryGrpcAsync(badWhere),
            await _client.QueryGrpcAsync(negLimit),
            await _client.QueryGrpcAsync(negOffset),
        ];
    }

    private static int EffectiveStatus(ProbeHttpResponse resp)
    {
        if (resp.Protocol != "featureserver" || resp.Status != 200)
        {
            return resp.Status;
        }

        try
        {
            var root = System.Text.Json.JsonElement.Parse(resp.Body);
            if (root.TryGetProperty("error", out var err) && err.TryGetProperty("code", out var code))
            {
                return code.GetInt32();
            }
        }
        catch (System.Text.Json.JsonException)
        {
            return resp.Status;
        }

        return resp.Status;
    }

    private static string Short(string s) => s.Length <= 180 ? s.Replace("\n", " ") : s[..180].Replace("\n", " ") + "...";
}
