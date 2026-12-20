// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

[Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.Wfs20, TestProtocols.ODataV4, TestProtocols.Grpc)]
[Collection(ProtocolParitySuite.Name)]
public sealed class ReadParitySecurityProbeTests(ProtocolParityFixture fixture)
{
    private readonly ReadParityProbeHarness _harness = new(fixture);
    private readonly ReadParityProbeClient _client = new(fixture);

    private sealed record ProbePair(string Vector, ProbeHttpResponse Masked, ProbeHttpResponse Unknown);

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task MaskedField_EveryQueryVector_NeverLeaksOrDistinguishesFromUnknown()
    {
        var layer = await _harness.PublishMainDatasetAsync();
        await using var mask = await _harness.ApplyFieldMaskAsync(layer, "secret_code");
        var probes = await RunMaskedVsUnknownProbesAsync(layer);
        var findings = EvaluateMaskedProbes(probes);
        findings.Should().BeEmpty(
            "masked field probes must not leak values or differ from unknown field:{0}{1}",
            Environment.NewLine,
            string.Join(Environment.NewLine, findings));
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    [Endpoint("GET /odata/Layers({layerId})/Features({objectId})")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task PermanentFilterAndRls_HideRestrictedRowsAcrossAllFiveProtocols()
    {
        var layer = await _harness.PublishMainDatasetAsync();
        await _harness.SetPermanentFilterAsync(layer, "pub_flag = 'public'");
        var permLeaks = await CollectBodyLeaksAsync(layer, ReadParityProbeHarness.InternalMarker);
        permLeaks.Should().BeEmpty(
            "permanent filter must hide internal rows on every protocol:{0}{1}",
            Environment.NewLine,
            string.Join(Environment.NewLine, permLeaks));

        (await _client.GetOgcItemAsync(layer, 1)).Status.Should().Be(200, "public row 1 must be visible before deny-all RLS");
        (await _client.GetODataItemAsync(layer, 1)).Status.Should().Be(200, "public row 1 must be visible before deny-all RLS");

        await using var rls = await _harness.ApplyDenyAllRlsAsync(layer, "pub_flag");
        await AssertDenyAllRlsHidesAllRowsAsync(layer);
    }

    private async Task<List<ProbePair>> RunMaskedVsUnknownProbesAsync(ReadProbeLayer layer)
    {
        var results = new List<ProbePair>();
        const string u = ReadParityProbeHarness.UnknownField;
        results.AddRange(await RunFeatureServerProbesAsync(layer, u));
        results.AddRange(await RunOgcProbesAsync(layer, u));
        results.AddRange(await RunWfsProbesAsync(layer, u));
        results.AddRange(await RunODataProbesAsync(layer, u));
        results.AddRange(await RunGrpcProbesAsync(layer, u));
        return results;
    }

    private async Task<List<ProbePair>> RunFeatureServerProbesAsync(ReadProbeLayer layer, string unknown)
    {
        var cases = new (string Label, Func<string, string> Query)[]
        {
            ("fs:where-eq", f => $"where={Uri.EscapeDataString($"{f} = '{ReadParityProbeHarness.SecretSentinel}-1'")}&f=json"),
            ("fs:where-like", f => $"where={Uri.EscapeDataString($"{f} LIKE '{ReadParityProbeHarness.SecretSentinel}%'")}&f=json"),
            ("fs:where-not-in", f => $"where={Uri.EscapeDataString($"NOT ({f} IN ('x'))")}&f=json"),
            ("fs:where-upper", f => $"where={Uri.EscapeDataString($"UPPER({f}) = 'X'")}&f=json"),
            ("fs:where-quoted", f => $"where={Uri.EscapeDataString($"\"{f}\" IS NOT NULL")}&f=json"),
            ("fs:where-caps", f => $"where={Uri.EscapeDataString($"{f.ToUpperInvariant()} IS NOT NULL")}&f=json"),
            ("fs:orderby", f => $"where=1%3D1&orderByFields={f}&f=json"),
            ("fs:outfields", f => $"where=1%3D1&outFields={f}&f=json"),
            ("fs:distinct", f => $"where=1%3D1&outFields={f}&returnDistinctValues=true&returnGeometry=false&f=json"),
            ("fs:count-where", f => $"where={Uri.EscapeDataString($"{f} LIKE 'MASKED%'")}&returnCountOnly=true&f=json"),
            ("fs:stats", f => $"where=1%3D1&outStatistics={Uri.EscapeDataString($"[{{\"statisticType\":\"count\",\"onStatisticField\":\"{f}\",\"outStatisticFieldName\":\"c\"}}]")}&f=json"),
            ("fs:groupby", f => $"where=1%3D1&groupByFieldsForStatistics={f}&outStatistics={Uri.EscapeDataString("[{\"statisticType\":\"count\",\"onStatisticField\":\"id\",\"outStatisticFieldName\":\"c\"}]")}&f=json"),
        };
        var list = new List<ProbePair>();
        foreach (var (label, query) in cases)
        {
            var m = await _client.GetFeatureServerAsync(layer, query("secret_code"));
            var u = await _client.GetFeatureServerAsync(layer, query(unknown));
            list.Add(new ProbePair(label, m, u));
        }

        return list;
    }

    private async Task<List<ProbePair>> RunOgcProbesAsync(ReadProbeLayer layer, string unknown)
    {
        var cases = new (string Label, Func<string, string> Query)[]
        {
            ("ogc:filter-cql2", f => $"filter-lang=cql2-text&filter={Uri.EscapeDataString($"{f} = '{ReadParityProbeHarness.SecretSentinel}-1'")}"),
            ("ogc:filter-like", f => $"filter-lang=cql2-text&filter={Uri.EscapeDataString($"{f} LIKE 'MASKED%'")}"),
            ("ogc:filter-caps", f => $"filter-lang=cql2-text&filter={Uri.EscapeDataString($"{f.ToUpperInvariant()} IS NOT NULL")}"),
            ("ogc:sortby", f => $"sortby={f}"),
            ("ogc:properties", f => $"properties={f}"),
        };
        var list = new List<ProbePair>();
        foreach (var (label, query) in cases)
        {
            list.Add(new ProbePair(
                label,
                await _client.GetOgcAsync(layer, query("secret_code")),
                await _client.GetOgcAsync(layer, query(unknown))));
        }

        return list;
    }

    private async Task<List<ProbePair>> RunWfsProbesAsync(ReadProbeLayer layer, string unknown)
    {
        var list = new List<ProbePair>
        {
            new("wfs:sortby",
                await _client.GetWfsAsync(layer, "SORTBY=secret_code&OUTPUTFORMAT=application/json"),
                await _client.GetWfsAsync(layer, $"SORTBY={unknown}&OUTPUTFORMAT=application/json")),
            new("wfs:propertyname",
                await _client.GetWfsAsync(layer, "PROPERTYNAME=secret_code&OUTPUTFORMAT=application/json"),
                await _client.GetWfsAsync(layer, $"PROPERTYNAME={unknown}&OUTPUTFORMAT=application/json")),
            new("wfs:propval",
                await _client.GetWfsPropertyValueAsync(layer, "secret_code"),
                await _client.GetWfsPropertyValueAsync(layer, unknown)),
            new("wfs:filter-eq",
                await _client.PostWfsXmlAsync(BuildWfsFilterXml(layer.WfsTypeName, "secret_code")),
                await _client.PostWfsXmlAsync(BuildWfsFilterXml(layer.WfsTypeName, unknown))),
        };
        return list;
    }

    private async Task<List<ProbePair>> RunODataProbesAsync(ReadProbeLayer layer, string unknown)
    {
        var cases = new (string Label, Func<string, string> Query)[]
        {
            ("odata:filter", f => $"$filter={Uri.EscapeDataString($"{f} eq '{ReadParityProbeHarness.SecretSentinel}-1'")}"),
            ("odata:filter-contains", f => $"$filter={Uri.EscapeDataString($"contains({f},'MASKED')")}"),
            ("odata:orderby", f => $"$orderby={f}"),
            ("odata:select", f => $"$select={f}"),
            ("odata:count-filter", f => $"$count=true&$filter={Uri.EscapeDataString($"{f} ne null")}"),
            ("odata:compute", f => $"$compute={Uri.EscapeDataString($"concat({f},'x') as c")}"),
            ("odata:apply-groupby", f => $"$apply={Uri.EscapeDataString($"groupby(({f}),aggregate($count as c))")}"),
            ("odata:search", f => $"$search={Uri.EscapeDataString(ReadParityProbeHarness.SecretSentinel)}"),
        };
        var list = new List<ProbePair>();
        foreach (var (label, query) in cases)
        {
            list.Add(new ProbePair(
                label,
                await _client.GetODataAsync(layer, query("secret_code")),
                await _client.GetODataAsync(layer, query(unknown))));
        }

        return list;
    }

    private async Task<List<ProbePair>> RunGrpcProbesAsync(ReadProbeLayer layer, string unknown)
    {
        var list = new List<ProbePair>
        {
            new("grpc:where",
                await _client.QueryGrpcAsync(WithWhere(layer, $"secret_code = '{ReadParityProbeHarness.SecretSentinel}-1'")),
                await _client.QueryGrpcAsync(WithWhere(layer, $"{unknown} = '{ReadParityProbeHarness.SecretSentinel}-1'"))),
            new("grpc:where-like",
                await _client.QueryGrpcAsync(WithWhere(layer, "secret_code LIKE 'MASKED%'")),
                await _client.QueryGrpcAsync(WithWhere(layer, $"{unknown} LIKE 'MASKED%'"))),
            new("grpc:orderby",
                await _client.QueryGrpcAsync(WithOrderBy(layer, "secret_code")),
                await _client.QueryGrpcAsync(WithOrderBy(layer, unknown))),
            new("grpc:outfields",
                await _client.QueryGrpcAsync(WithOutFields(layer, "secret_code")),
                await _client.QueryGrpcAsync(WithOutFields(layer, unknown))),
            new("grpc:ids-only",
                await _client.QueryGrpcAsync(WithIdsOnlyWhere(layer, "secret_code LIKE 'MASKED%'")),
                await _client.QueryGrpcAsync(WithIdsOnlyWhere(layer, $"{unknown} LIKE 'MASKED%'"))),
            new("grpc:count-where",
                await _client.QueryGrpcAsync(WithCountWhere(layer, "secret_code LIKE 'MASKED%'")),
                await _client.QueryGrpcAsync(WithCountWhere(layer, $"{unknown} LIKE 'MASKED%'"))),
        };
        return list;
    }

    private async Task AssertDenyAllRlsHidesAllRowsAsync(ReadProbeLayer layer)
    {
        var fs = await _client.GetFeatureServerAsync(layer, "where=1%3D1&outFields=*&f=json");
        AssertEmptyJsonCollection(fs, "features");
        var fsCount = await _client.GetFeatureServerAsync(layer, "where=1%3D1&returnCountOnly=true&f=json");
        AssertJsonCountZero(fsCount, "count");

        var ogc = await _client.GetOgcAsync(layer, "limit=20");
        AssertEmptyJsonCollection(ogc, "features");
        AssertJsonCountZero(ogc, "numberMatched");
        (await _client.GetOgcItemAsync(layer, 1)).Status.Should().Be(404, "deny-all RLS must hide otherwise-visible OGC item 1");

        var wfs = await _client.GetWfsAsync(layer, "OUTPUTFORMAT=application/json");
        AssertEmptyJsonCollection(wfs, "features");

        var odata = await _client.GetODataAsync(layer, "$count=true&$top=20");
        AssertEmptyJsonCollection(odata, "value");
        AssertJsonCountZero(odata, "@odata.count");
        (await _client.GetODataItemAsync(layer, 1)).Status.Should().Be(404, "deny-all RLS must hide otherwise-visible OData item 1");

        var (gs, gr, ge) = await _client.QueryGrpcTypedAsync(ReadParityProbeClient.GrpcBase(layer));
        gs.Should().Be(200, ge);
        gr.Should().NotBeNull();
        gr!.Features.Should().BeEmpty("deny-all RLS must hide all gRPC rows");

        var grpcCountReq = ReadParityProbeClient.GrpcBase(layer);
        grpcCountReq.ReturnCountOnly = true;
        var (gcs, gcr, gce) = await _client.QueryGrpcTypedAsync(grpcCountReq);
        gcs.Should().Be(200, gce);
        gcr.Should().NotBeNull();
        gcr!.Count.Should().Be(0, "deny-all RLS must report zero gRPC count");
    }

    private static void AssertEmptyJsonCollection(ProbeHttpResponse response, string propertyName)
    {
        response.Status.Should().Be(200, "{0} deny-all query must succeed: {1}", response.Protocol, Short(response.Body));
        using var doc = JsonDocument.Parse(response.Body);
        doc.RootElement.TryGetProperty(propertyName, out var items).Should().BeTrue(
            "{0} response must contain '{1}': {2}",
            response.Protocol,
            propertyName,
            Short(response.Body));
        items.GetArrayLength().Should().Be(0, "{0} deny-all query must return no rows", response.Protocol);
    }

    private static void AssertJsonCountZero(ProbeHttpResponse response, string propertyName)
    {
        response.Status.Should().Be(200, "{0} deny-all count query must succeed: {1}", response.Protocol, Short(response.Body));
        using var doc = JsonDocument.Parse(response.Body);
        doc.RootElement.TryGetProperty(propertyName, out var count).Should().BeTrue(
            "{0} response must contain '{1}': {2}",
            response.Protocol,
            propertyName,
            Short(response.Body));
        count.GetInt64().Should().Be(0, "{0} deny-all count must be 0", response.Protocol);
    }

    private async Task<List<string>> CollectBodyLeaksAsync(ReadProbeLayer layer, string forbidden)
    {
        var responses = new[]
        {
            await _client.GetFeatureServerAsync(layer, "where=1%3D1&outFields=*&f=json"),
            await _client.GetFeatureServerAsync(layer, "where=pub_flag%20%3D%20%27internal%27&outFields=*&f=json"),
            await _client.GetOgcAsync(layer, "limit=20"),
            await _client.GetOgcItemAsync(layer, 5),
            await _client.GetWfsAsync(layer, "OUTPUTFORMAT=application/json"),
            await _client.GetODataAsync(layer, "$top=20"),
            await _client.GetODataItemAsync(layer, 5),
            await _client.QueryGrpcAsync(ReadParityProbeClient.GrpcBase(layer)),
        };
        return responses
            .Where(r => r.Body.Contains(forbidden, StringComparison.Ordinal))
            .Select(r => $"{r.Protocol} (HTTP {r.Status}) leaked '{forbidden}'")
            .ToList();
    }

    private static List<string> EvaluateMaskedProbes(List<ProbePair> probes)
    {
        var findings = new List<string>();
        foreach (var probe in probes)
        {
            if (probe.Masked.Body.Contains(ReadParityProbeHarness.SecretSentinel, StringComparison.Ordinal))
            {
                findings.Add($"LEAK {probe.Vector}: HTTP {probe.Masked.Status} returned sentinel");
            }

            if (probe.Masked.Status != probe.Unknown.Status)
            {
                findings.Add($"SIDE-CHANNEL-STATUS {probe.Vector}: masked={probe.Masked.Status} unknown={probe.Unknown.Status} | m={Short(probe.Masked.Body)} | u={Short(probe.Unknown.Body)}");
                continue;
            }

            var normM = NormalizeNoise(probe.Masked.Body, "secret_code");
            var normU = NormalizeNoise(probe.Unknown.Body, ReadParityProbeHarness.UnknownField);
            if (!probe.Vector.EndsWith("search", StringComparison.Ordinal) && !string.Equals(normM, normU, StringComparison.Ordinal))
            {
                findings.Add($"SIDE-CHANNEL-BODY {probe.Vector} (HTTP {probe.Masked.Status}): masked='{Short(normM)}' unknown='{Short(normU)}'");
            }
        }

        return findings;
    }

    private static Proto.QueryFeaturesRequest WithWhere(ReadProbeLayer layer, string where)
    {
        var req = ReadParityProbeClient.GrpcBase(layer);
        req.Where = where;
        return req;
    }

    private static Proto.QueryFeaturesRequest WithOrderBy(ReadProbeLayer layer, string field)
    {
        var req = ReadParityProbeClient.GrpcBase(layer);
        req.OrderBy = field;
        return req;
    }

    private static Proto.QueryFeaturesRequest WithOutFields(ReadProbeLayer layer, string field)
    {
        var req = ReadParityProbeClient.GrpcBase(layer);
        req.OutFields.Add(field);
        return req;
    }

    private static Proto.QueryFeaturesRequest WithIdsOnlyWhere(ReadProbeLayer layer, string where)
    {
        var req = ReadParityProbeClient.GrpcBase(layer);
        req.Where = where;
        req.ReturnIdsOnly = true;
        return req;
    }

    private static Proto.QueryFeaturesRequest WithCountWhere(ReadProbeLayer layer, string where)
    {
        var req = ReadParityProbeClient.GrpcBase(layer);
        req.Where = where;
        req.ReturnCountOnly = true;
        return req;
    }

    private static string BuildWfsFilterXml(string typeName, string field) => $"""
        <wfs:GetFeature service="WFS" version="2.0.0" outputFormat="application/json"
          xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0">
          <wfs:Query typeNames="{typeName}">
            <fes:Filter>
              <fes:PropertyIsEqualTo>
                <fes:ValueReference>{field}</fes:ValueReference>
                <fes:Literal>{ReadParityProbeHarness.SecretSentinel}-1</fes:Literal>
              </fes:PropertyIsEqualTo>
            </fes:Filter>
          </wfs:Query>
        </wfs:GetFeature>
        """;

    private static string NormalizeNoise(string body, string field)
    {
        var text = body.Replace(field, "<F>", StringComparison.OrdinalIgnoreCase);
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            "00-[0-9a-f]{32}-[0-9a-f]{16}-[0-9a-f]{2}",
            "<TRACE>",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(
            text,
            @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|\\u002B00:00|\+00:00)",
            "<TS>",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private static string Short(string s) => s.Length <= 180 ? s.Replace("\n", " ") : s[..180].Replace("\n", " ") + "...";
}
