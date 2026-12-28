// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.GeoServices.UnitTests.Source.FeatureServer;

public sealed class FeatureServerHardeningTests
{
    [UnitTheory]
    [InlineData("image/png; invalid;;;")]
    [InlineData("image/png; charset=")]
    [InlineData("image/*")]
    [InlineData("   ")]
    public void TryNormalizeAllowedMimeType_MalformedOrWildcard_ReturnsFalse(string contentType)
    {
        var normalized = AttachmentHandler.NormalizeAllowedMimeType(
            contentType,
            "image/*,text/csv");

        normalized.Should().BeNull();
    }

    [UnitTest]
    public void TryNormalizeAllowedMimeType_ValidWithParameters_ReturnsCanonicalMediaType()
    {
        var normalized = AttachmentHandler.NormalizeAllowedMimeType(
            "text/csv; charset=utf-8",
            "image/*,text/csv");

        normalized.Should().Be("text/csv; charset=utf-8");
    }

    [UnitTest]
    public void ReadNumber_OverflowingJsonNumber_ReturnsNull()
    {
        using var document = JsonDocument.Parse("""{"v":1e309}""");

        var value = FeatureServerJsonMembers.ReadNumber(document.RootElement, "v");

        value.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("""{"fixedIntervalBin":{"field":"score","intervalSize":0}}""")]
    [InlineData("""{"fixedIntervalBin":{"field":"score","intervalSize":-5}}""")]
    [InlineData("""{"fixedIntervalBin":{"field":"score","intervalSize":1e309}}""")]
    [InlineData("""{"fixedIntervalBin":{"field":"score","intervalSize":10,"start":100,"end":100}}""")]
    [InlineData("""{"fixedIntervalBin":{"field":"score","intervalSize":10,"start":100,"end":50}}""")]
    [InlineData("""{"fixedIntervalBin":{"field":"score","intervalSize":10,"start":1e309}}""")]
    [InlineData("""{"fixedIntervalBin":{"field":"score","intervalSize":1,"start":0,"end":1e12}}""")]
    public void TryParseBinDefinition_InvalidFixedIntervalBin_ReturnsFalse(string binJson)
    {
        var ok = FeatureServerEndpoints.TryParseBinDefinition(binJson, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTheory]
    [InlineData("[123]")]
    [InlineData("""["bad"]""")]
    [InlineData("true")]
    public void GeoServicesFeatureJsonConverter_NonObjectArrayElement_ThrowsJsonException(string json)
    {
        var deserialize = () => JsonSerializer.Deserialize(json, FeatureServerJsonContext.Default.GeoServicesFeatureArray);

        deserialize.Should().Throw<JsonException>();
    }

    [UnitTest]
    public void GeoServicesFeatureJsonConverter_CaseInsensitiveProperties_Deserializes()
    {
        const string json = """{"ATTRIBUTES":{"objectid":7},"GEOMETRY":{"x":1.5,"y":2.5},"CENTROID":{"x":1.5,"y":2.5}}""";

        var feature = JsonSerializer.Deserialize(json, FeatureServerJsonContext.Default.GeoServicesFeature);

        feature.Should().NotBeNull();
        feature!.Attributes.Should().ContainKey("objectid");
        feature.IncludeGeometry.Should().BeTrue();
        feature.Geometry.Should().NotBeNull();
        feature.Centroid.Should().NotBeNull();
    }

    [UnitTheory]
    [InlineData("""[{"id":0,"updates":[null]}]""")]
    [InlineData("""[{"id":0,"adds":[null]}]""")]
    public void TryParseSynchronizeReplicaEdits_NullAddOrUpdateEntry_ReturnsFalse(string editsJson)
    {
        var layers = new[]
        {
            new FeatureServerEndpoints.ReplicaLayerV2(
                PublicLayerId: 0,
                StorageLayerId: 10,
                Publication: new MetadataV2Layer(),
                Resource: new MetadataV2Object())
        };

        var ok = FeatureServerEndpoints.TryParseSynchronizeReplicaEdits(editsJson, layers, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }
}
