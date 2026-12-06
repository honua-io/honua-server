// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Plugins.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class FeatureServerSpatialReferenceTests
{
    [IntegrationTheory]
    [InlineData("json", 1)]
    [InlineData("json", 1500)]
    [InlineData("geojson", 1)]
    [InlineData("geojson", 1500)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_AttributeOnlyPolygon_PreservesFieldsAndGeometryShape(string format, int limit)
    {
        var uri = $"/rest/services/{SpatialReferenceTestLayerCatalog.ServiceId}/FeatureServer/{SpatialReferenceTestLayerCatalog.PolygonLayerId}/query" +
            $"?where=objectid%20%3D%20{_polygonObjectId}&outFields=name&resultRecordCount={limit}&f={format}";

        using var defaultResponse = await _fixture.Client.GetAsync(uri);
        using var attributeResponse = await _fixture.Client.GetAsync(uri + "&returnGeometry=false");
        defaultResponse.Be200Ok();
        attributeResponse.Be200Ok();
        using var defaultDocument = JsonDocument.Parse(await defaultResponse.Content.ReadAsStringAsync());
        using var attributeDocument = JsonDocument.Parse(await attributeResponse.Content.ReadAsStringAsync());
        var expected = defaultDocument.RootElement.GetProperty("features").EnumerateArray().Single();
        var actual = attributeDocument.RootElement.GetProperty("features").EnumerateArray().Single();
        var fields = format == "json" ? "attributes" : "properties";
        expected.GetProperty("geometry").ValueKind.Should().Be(JsonValueKind.Object);
        expected.GetProperty(fields).GetProperty("name").GetString().Should().Be("Centroid Test Polygon");
        JsonElement.DeepEquals(actual.GetProperty(fields), expected.GetProperty(fields)).Should().BeTrue();
        if (format == "geojson")
        {
            actual.GetProperty("geometry").ValueKind.Should().Be(JsonValueKind.Null);
        }
        else
        {
            actual.TryGetProperty("geometry", out _).Should().BeFalse();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_AttributeOnlyPolygon_GeometryDependentComputedFieldHasSourceGeometry()
    {
        _fixture.ReplaceService<IComputedFieldPipeline>(new GeometryNamePipeline());
        await _fixture.RestartHostAsync();
        var uri = $"/rest/services/{SpatialReferenceTestLayerCatalog.ServiceId}/FeatureServer/{SpatialReferenceTestLayerCatalog.PolygonLayerId}/query" +
            $"?where=objectid%20%3D%20{_polygonObjectId}&outFields=name&returnGeometry=false&resultRecordCount=1&f=json";

        using var response = await _fixture.Client.GetAsync(uri);
        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("features", out var features).Should().BeTrue("the server returned {0}", content);
        var feature = features.EnumerateArray().Single();
        feature.GetProperty("attributes").GetProperty("name").GetString().Should().Be("Polygon has geometry");
        feature.TryGetProperty("geometry", out _).Should().BeFalse();
    }

    private sealed class GeometryNamePipeline : IComputedFieldPipeline
    {
        public bool HasComputedFields => true;

        public ValueTask<Feature> ProjectAsync(Feature feature, ComputedFieldContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(feature with
            {
                Attributes = feature.Attributes.SetItem("name", feature.Geometry is { Length: > 0 } ? "Polygon has geometry" : "Polygon has no geometry")
            });
    }
}
