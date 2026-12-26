// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Stac;
using Honua.Protocols.Stac.Models;

namespace Honua.Server.Tests.Features.Protocols.Stac;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class StacSearchContractTests
{
    [Fact]
    public void CanonicalFields_AreAcceptedByFieldsAndSort()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "acq_time", Type = MetadataV2FieldType.DateTime }
            ],
            Temporal = new MetadataV2ObjectTemporal { StartTimeField = "acq_time" }
        };

        var fields = new StacFieldsExtension
        {
            Includes = ImmutableArray.Create("properties.datetime")
        };

        SearchEndpoints.TryBuildFieldSelection(
            resource,
            fields,
            out _,
            out _,
            out var fieldsError).Should().BeTrue(fieldsError);

        foreach (var field in new[] { "datetime", "properties.datetime", "id" })
        {
            SearchEndpoints.TryBuildSortOrder(
                resource,
                ImmutableArray.Create(new StacSortDefinition { Field = field }),
                out _,
                out var sortError).Should().BeTrue(sortError);
        }
    }

    [Fact]
    public void IncludeMode_RequiredId_DoesNotDisablePhysicalFieldProjection()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "wide_payload", Type = MetadataV2FieldType.String }
            ]
        };

        SearchEndpoints.TryBuildFieldSelection(
            resource,
            new StacFieldsExtension { Includes = ImmutableArray.Create("properties.name") },
            out var outFields,
            out _,
            out var error).Should().BeTrue(error);

        outFields.IsDefault.Should().BeFalse();
        outFields.Should().ContainSingle().Which.Should().Be("name");
    }

    [Fact]
    public void DatetimeSort_WithoutTemporalField_UsesResourcePrimaryId()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "record_key",
                    Type = MetadataV2FieldType.String,
                    SemanticRoles = ["id.primary"]
                }
            ]
        };

        SearchEndpoints.TryBuildSortOrder(
            resource,
            ImmutableArray.Create(new StacSortDefinition { Field = "datetime" }),
            out var orderBy,
            out var error).Should().BeTrue(error);

        orderBy.Should().ContainSingle().Which.Field.Should().Be("record_key");
    }

    [Fact]
    public void FieldsParameter_PropertiesWildcardWithAnotherField_SelectsEveryProperty()
    {
        var resource = CreateCloudCoverResource();

        SearchEndpoints.TryParseFieldsParameter("id,properties", out var fields, out var parseError)
            .Should().BeTrue(parseError);
        SearchEndpoints.TryBuildFieldSelection(
            resource,
            fields!,
            out var outFields,
            out var projection,
            out var error).Should().BeTrue(error);

        outFields.Should().Contain(["name", "cloud_cover"]);
        projection!.SelectedProperties.Should().Contain(["name", "cloud_cover"]);
    }

    [Fact]
    public void SortWithFieldsOmittingTheSortField_ReadsTheSortFieldWithoutReturningIt()
    {
        var resource = CreateCloudCoverResource();
        var request = new StacSearchRequest
        {
            Sortby = ImmutableArray.Create(new StacSortDefinition { Field = "properties.cloud_cover" }),
            Fields = new StacFieldsExtension { Includes = ImmutableArray.Create("id", "properties.name") }
        };

        var (isSuccess, query, projection, error) = SearchEndpoints.TryApplySortAndFieldSelection(
            request, resource, new FeatureQuery());

        isSuccess.Should().BeTrue(error);
        query.OutFields.Should().Contain(["name", "cloud_cover"]);
        projection!.SelectedProperties.Should().NotContain("cloud_cover");
    }

    [Fact]
    public void ValidateCollectionCount_OverMaxSearchCollections_ReturnsFalse()
    {
        var collections = Enumerable.Range(0, SearchEndpoints.MaxSearchCollections + 1)
            .Select(static i => $"c{i}")
            .ToImmutableArray();

        var ok = SearchEndpoints.ValidateCollectionCount(collections, out var error);

        ok.Should().BeFalse();
        error.Should().Contain(SearchEndpoints.MaxSearchCollections.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static MetadataV2Object CreateCloudCoverResource()
        => new()
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "cloud_cover", Type = MetadataV2FieldType.Double }
            ]
        };
}
