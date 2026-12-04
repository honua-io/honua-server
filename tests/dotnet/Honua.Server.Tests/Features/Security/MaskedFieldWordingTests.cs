// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Security;

// Filters and layer definitions that name a masked field fail exactly as they do for a missing field.
[Collection("Database")]
public sealed class MaskedFieldWordingTests(MaskedFieldDisclosureFixture fixture)
    : IClassFixture<MaskedFieldDisclosureFixture>
{
    private const string MaskedField = MaskedFieldDisclosureFixture.DisplayField;
    private const string Service = $"/rest/services/{WebAppFixture.TestServiceId}";
    private const string FieldIsNull = "{field}%20IS%20NULL";
    private const string LayerDefs = "layerDefs=%7B%220%22%3A%22" + FieldIsNull + "%22%7D";

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Query)]
    [Operation(Operations.Find)]
    [Operation(Operations.Identify)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/find")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/identify")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [InlineData($"{Service}/FeatureServer/0/query?where={FieldIsNull}&outFields=name&f=json")]
    [InlineData($"{Service}/MapServer/find?searchText=masked-probe&searchFields=name&layers=0&f=json&{LayerDefs}")]
    [InlineData($"{Service}/MapServer/identify?geometry=-122.5,37.5&geometryType=esriGeometryPoint&sr=4326&tolerance=5"
        + $"&mapExtent=-123,37,-122,38&imageDisplay=400,400,96&layers=all:0&f=json&{LayerDefs}")]
    [InlineData($"/ogc/features/collections/0/items?filter={FieldIsNull}&filter-lang=cql2-text&f=json")]
    public Task FilterNamingAMaskedField_ReadsAsUnknownField(string template)
        => ShouldReadAsUnknownAsync(GetBodyAsync, template);

    internal static async Task ShouldReadAsUnknownAsync(Func<string, Task<string>> send, string template)
    {
        var unknown = await MaskedFieldResponses.ShouldReadAsUnknownAsync(send, new(template, MaskedField));

        unknown.Should().Contain(MaskedFieldResponses.UnknownField, "the request must reach field validation");
    }

    private async Task<string> GetBodyAsync(string path)
    {
        using var response = await fixture.App.Client.GetAsync(path);
        return await response.Content.ReadAsStringAsync();
    }
}
