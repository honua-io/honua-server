// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
[global::Xunit.Trait("Tier", "Fast")]
public sealed class WfsPropertyNameResolverTests
{
    private static readonly MetadataV2Object _resource = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "prefixed", Name = "prefixed" },
        Type = MetadataV2ObjectType.FeatureDataset,
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "eo:cloud_cover", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry }
        ]
    };

    [Theory]
    [InlineData("eo:cloud_cover")]
    [InlineData("eo_x003A_cloud_cover")]
    [InlineData("honua:eo_x003A_cloud_cover")]
    [InlineData("/eo_x003A_cloud_cover")]
    public void Resolve_PrefixedFieldSpellings_ReturnsCanonicalName(string requestedName)
    {
        var resolved = WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(_resource, requestedName) { AllowGeometryAlias = true });

        resolved.Should().Be("eo:cloud_cover");
    }

    [Fact]
    public void Resolve_UnaliasedProperty_AllocationsStayBoundedOnWidePublicSchemas()
    {
        var resource = _resource with
        {
            SchemaFields = [.. _resource.SchemaFields, .. Enumerable.Range(0, 128)
                .Select(i => new MetadataV2Field { Name = $"field_{i}", Type = MetadataV2FieldType.String })]
        };
        var narrow = new WfsPropertyNameRequest(_resource, "objectid");
        var wide = new WfsPropertyNameRequest(resource, "objectid");
        WfsPropertyNameResolver.Resolve(wide).Should().Be("objectid");
        MeasureAllocations(narrow);
        MeasureAllocations(wide);

        var baseline = MeasureAllocations(narrow);
        MeasureAllocations(wide).Should().BeLessThan(baseline + 4096,
            "resolving the first public field should not copy or index the entire schema");
    }

    private static long MeasureAllocations(WfsPropertyNameRequest request)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 16; i++)
        {
            WfsPropertyNameResolver.Resolve(request);
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Fact]
    public void Resolve_HiddenPropertyWithoutPublicationAliases_RequiresExplicitOptIn()
    {
        var resource = _resource with
        {
            SchemaFields = [.. _resource.SchemaFields,
                new MetadataV2Field { Name = "private:id", Type = MetadataV2FieldType.Integer, Hidden = true }]
        };
        var request = new WfsPropertyNameRequest(resource, "honua:private_x003A_id");

        WfsPropertyNameResolver.Resolve(request).Should().BeNull();
        WfsPropertyNameResolver.Resolve(request with { FieldAliases = new Dictionary<string, string>() }).Should().BeNull();
        WfsPropertyNameResolver.Resolve(request with { IncludeHiddenFields = true }).Should().Be("private:id");
    }

    [Fact]
    public void Resolve_UnknownEncodedField_ReturnsNull()
    {
        var resolved = WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(_resource, "missing_x003A_field") { AllowGeometryAlias = true });

        resolved.Should().BeNull();
    }

    [Fact]
    public void Resolve_EncodedUnknownPrefix_DoesNotFallBackToLocalField()
    {
        var resource = _resource with
        {
            SchemaFields = [.. _resource.SchemaFields, new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }]
        };

        var resolved = WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, "missing_x003A_name") { AllowGeometryAlias = true });

        resolved.Should().BeNull();
    }

    [Fact]
    public void Resolve_AdvertisedEncoding_TakesPrecedenceOverEscapeLikeCanonicalName()
    {
        var resource = _resource with
        {
            SchemaFields =
            [
                .. _resource.SchemaFields,
                new MetadataV2Field { Name = "eo_x003A_cloud_cover", Type = MetadataV2FieldType.Double }
            ]
        };

        var resolved = WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, "eo_x003A_cloud_cover") { AllowGeometryAlias = true });

        resolved.Should().Be("eo:cloud_cover");
    }
}
