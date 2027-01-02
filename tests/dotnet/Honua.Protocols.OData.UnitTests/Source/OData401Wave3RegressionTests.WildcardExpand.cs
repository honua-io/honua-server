// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Protocols.OData.UnitTests;

public sealed partial class OData401Wave3RegressionTests
{
    private static readonly MetadataV2Relationship[] RepeatedAndSpacedRelationships =
    [
        CreateRelationship("first", "Children", "a"),
        CreateRelationship("second", "Children", "b"),
        CreateRelationship("third", "Inspection History", "name")
    ];

    [UnitTheory]
    [InlineData(null)]
    [InlineData("alpha")]
    public async Task WildcardExpand_RepeatedAndSpacedNames_ReturnsEachNavigationUnderItsPublishedName(string? search)
    {
        using var doc = await ExecuteExpandAsync("*", search);

        doc.RootElement.GetProperty("@odata.context").GetString()
            .Should().EndWith("#Features(Children_rfirst(),Children_rsecond(),InspectionHistory())");
        var row = doc.RootElement.GetProperty("value")[0];
        ReadRelatedName(row, "Children_rfirst").Should().Be("a");
        ReadRelatedName(row, "Children_rsecond").Should().Be("b");
        ReadRelatedName(row, "InspectionHistory").Should().Be("name");
    }

    [UnitTest]
    public async Task WildcardExpand_BesideAListedNavigation_KeepsTheListedOptions()
    {
        using var doc = await ExecuteExpandAsync("*,Children_rfirst($select=name)", search: null);

        doc.RootElement.GetProperty("@odata.context").GetString()
            .Should().EndWith("#Features(Children_rfirst(name),Children_rsecond(),InspectionHistory())");
        var row = doc.RootElement.GetProperty("value")[0];
        row.EnumerateObject().Count(static property => property.Value.ValueKind == JsonValueKind.Array).Should().Be(3);
    }

    [UnitTest]
    public void GenerateMetadata_RepeatedAndSpacedNames_DeclaresTheNamesWildcardExpandReturns()
    {
        var resource = NumericResource() with { Relationships = RepeatedAndSpacedRelationships };

        var names = ODataNavigationNames.For(resource).Select(static navigation => navigation.Name).ToArray();
        var metadata = new ODataMetadataService(NullLogger<ODataMetadataLog>.Instance).GenerateMetadataDocumentV2(
            [resource],
            new DescriptiveMetadata
            {
                Identifier = "catalog",
                Kind = DescribedItemKind.Catalog,
                Title = "Catalog",
                MetadataDate = DateTimeOffset.UnixEpoch
            });

        names.Should().Equal("Children_rfirst", "Children_rsecond", "InspectionHistory");
        names.Should().OnlyContain(name => metadata.Contains($"<NavigationProperty Name=\"{name}\"", StringComparison.Ordinal));
    }

    private static MetadataV2Relationship CreateRelationship(string id, string name, string destinationField) => new()
    {
        Id = id,
        Name = name,
        RelatedResourceId = "res-1",
        OriginField = "objectid",
        DestinationField = destinationField
    };

    private static async Task<JsonDocument> ExecuteExpandAsync(string expand, string? search)
    {
        await using var provider = CreateIeee754ServiceProvider(RepeatedAndSpacedRelationships);
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<ODataStreamingQueryHandler>();
        var context = CreateIeee754HttpContext(scope.ServiceProvider, "/odata/Layers(1)/Features");

        var result = await handler.HandleGetFeaturesAsync(context, layerId: 1, expand: expand, search: search);
        return await ExecuteJsonResultAsync(context, result);
    }

    private static string? ReadRelatedName(JsonElement row, string navigation)
        => row.GetProperty(navigation).EnumerateArray().Should().ContainSingle().Subject.GetProperty("name").GetString();
}
