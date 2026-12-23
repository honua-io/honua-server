// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Features.Styling.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Styling;

public sealed class StyleSuggestionServiceTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(MetadataV2GeometryType.Polygon)]
    [InlineData(MetadataV2GeometryType.MultiPolygon)]
    [InlineData(MetadataV2GeometryType.GeometryCollection)]
    public async Task SuggestAsync_PolygonLikeGeometry_PrefersNumericFieldForChoropleth(
        MetadataV2GeometryType geometryType)
    {
        // A numeric field should score higher than a categorical field for
        // polygon-like geometries (including GeometryCollection).
        var numericProfile = new FieldProfile
        {
            FieldName = "population",
            FieldType = "Double",
            TotalCount = 100,
            NullCount = 5,
            DistinctCount = 50,
            MinValue = 0.0,
            MaxValue = 1000.0,
            MeanValue = 500.0,
            StandardDeviation = 200.0
        };
        var categoricalProfile = new FieldProfile
        {
            FieldName = "status",
            FieldType = "String",
            TotalCount = 100,
            NullCount = 5,
            DistinctCount = 5
        };

        var stub = new StubFieldProfilingService(
            profiles: [numericProfile, categoricalProfile],
            numericValues: [10, 200, 400, 600, 800, 990]);

        var resource = CreateResource(
            "test",
            geometryType,
            [
                Field("objectid", MetadataV2FieldType.Integer, "id.primary"),
                Field("shape", MetadataV2FieldType.Geometry, "geometry.primary"),
                Field("population", MetadataV2FieldType.Double),
                Field("status", MetadataV2FieldType.String)
            ]);

        var service = new StyleSuggestionService(stub, NullLogger<StyleSuggestionService>.Instance);
        var result = await service.SuggestAsync(resource, 1);

        result.SuggestedField.Should().NotBeNull();
        result.SuggestedField!.Name.Should().Be("population",
            "polygon-like geometries should prefer numeric fields for choropleth");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(HonuaEdition.Pro)]
    [InlineData(HonuaEdition.Enterprise)]
    public async Task SuggestAsync_PropagatesEditionFromOptions(HonuaEdition edition)
    {
        var profile = new FieldProfile
        {
            FieldName = "category",
            FieldType = "String",
            TotalCount = 100,
            NullCount = 0,
            DistinctCount = 3,
            SampleValues = [new SampleValue("A", 40), new SampleValue("B", 30), new SampleValue("C", 30)]
        };

        var stub = new StubFieldProfilingService(profiles: [profile], numericValues: []);
        var resource = CreateResource(
            "test",
            MetadataV2GeometryType.Point,
            [Field("category", MetadataV2FieldType.String)]);

        var service = new StyleSuggestionService(stub, NullLogger<StyleSuggestionService>.Instance);
        var result = await service.SuggestAsync(resource, 1, new StyleSuggestionOptions { Edition = edition });

        result.Edition.Should().Be(edition);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SuggestAsync_GeometryOnlyFallback_PropagatesEdition()
    {
        // Layer with no eligible fields triggers geometry-only fallback
        var stub = new StubFieldProfilingService(profiles: [], numericValues: []);
        var resource = CreateResource(
            "test",
            MetadataV2GeometryType.Point,
            [Field("shape", MetadataV2FieldType.Geometry, "geometry.primary")]);

        var service = new StyleSuggestionService(stub, NullLogger<StyleSuggestionService>.Instance);
        var result = await service.SuggestAsync(
            resource,
            1,
            new StyleSuggestionOptions { Edition = HonuaEdition.Enterprise });

        result.Edition.Should().Be(HonuaEdition.Enterprise);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SuggestAsync_NumericCategories_AreSpelledAsMapLibreClientsSpellThem()
    {
        var profile = new FieldProfile
        {
            FieldName = "dose",
            FieldType = "Double",
            TotalCount = 100,
            MinValue = 0.00005,
            MaxValue = 1,
            DistinctCount = 2,
            SampleValues = [new SampleValue("0.00005", 60), new SampleValue("1.0", 40)]
        };
        var stub = new StubFieldProfilingService(profiles: [profile], numericValues: []);
        var resource = CreateResource("test", MetadataV2GeometryType.Point, [Field("dose", MetadataV2FieldType.Double)]);

        var service = new StyleSuggestionService(stub, NullLogger<StyleSuggestionService>.Instance);
        var result = await service.SuggestAsync(
            resource, 1, new StyleSuggestionOptions { PreferredMethod = ClassificationMethod.UniqueValue });

        result.Classification!.Categories.Should().Equal("0.00005", "1");
    }

    private static MetadataV2Object CreateResource(
        string name,
        MetadataV2GeometryType geometryType,
        IReadOnlyList<MetadataV2Field> fields)
    {
        return new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = name,
                Name = name,
                Title = name
            },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = fields,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = geometryType,
                PrimaryGeometryField = fields.FirstOrDefault(field =>
                    field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)?.Name
            }
        };
    }

    private static MetadataV2Field Field(
        string name,
        MetadataV2FieldType type,
        params string[] semanticRoles)
    {
        return new MetadataV2Field
        {
            Name = name,
            Type = type,
            SemanticRoles = semanticRoles
        };
    }

    private sealed class StubFieldProfilingService(
        IReadOnlyList<FieldProfile> profiles,
        double[] numericValues) : IFieldProfilingService
    {
        public Task<IReadOnlyList<FieldProfile>> ProfileFieldsAsync(
            int layerId, IReadOnlyList<MetadataV2Field> fields, int sampleLimit,
            CancellationToken cancellationToken = default)
        {
            // Return only profiles whose field name matches the requested fields
            var result = profiles
                .Where(p => fields.Any(f =>
                    string.Equals(f.Name, p.FieldName, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            return Task.FromResult<IReadOnlyList<FieldProfile>>(result);
        }

        public Task<double[]> GetNumericValuesAsync(
            int layerId, string fieldName, int limit,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(numericValues);
        }
    }
}
