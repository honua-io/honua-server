// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class OgcWfsImportServiceTests
{
    private const string UncountedEmptyPage = """{"type":"FeatureCollection","numberMatched":"unknown","features":[]}""";

    public static TheoryData<string[]> IncompleteResponses => new()
    {
        { [PageOfOne("Only", matched: 3), EmptyPage(matched: 3)] },
        { [PageOfOne("Only", matched: 3), EmptyPage(matched: 0)] },
        { [PageOfOne("First", matched: 3), PageOfOne("Second", matched: 1)] },
        { [UncountedEmptyPage] },
    };

    [Theory]
    [MemberData(nameof(IncompleteResponses))]
    public async Task ImportFeaturesAsync_OverwriteFromAnIncompleteResponse_KeepsThePriorRows(string[] responses)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("wfs_incomplete");
        try
        {
            var request = new OgcWfsImportRequest
            {
                ServiceUrl = DefaultServiceUrl,
                TargetSchema = schemaName,
                ApplyMode = true,
                AllowUnsafeLocalUrls = true,
                OverwriteExisting = true,
            };
            using var seedClient = new HttpClient(new FakeWfsHandler(
                BuildPointFeatureCollection(("First", 1, -157.85, 21.30), ("Second", 2, -157.80, 21.35))));
            await CreateService(seedClient, BuildPointInventory(), targetSchema: schemaName).ImportFeaturesAsync(request);
            var before = await ReadCityRowsAsync(schemaName, "wfs_cities");
            before.Should().HaveCount(2);

            using var truncatedClient = new HttpClient(new SequencedWfsHandler(responses));
            var result = await CreateService(truncatedClient, BuildPointInventory(), targetSchema: schemaName).ImportFeaturesAsync(request);

            (await ReadCityRowsAsync(schemaName, "wfs_cities")).Should().BeEquivalentTo(before);
            result.Success.Should().BeFalse();
            result.FeaturesCopied.Should().Be(0);
            (await FindTablesLikeAsync(schemaName, "wfs_cities__%")).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static string PageOfOne(string name, int matched)
        => BuildPointFeatureCollection((name, 9, -155, 19))
            .Replace("\"numberMatched\":1", $"\"numberMatched\":{matched}", StringComparison.Ordinal);

    private static string EmptyPage(int matched)
        => $$"""{"type":"FeatureCollection","numberMatched":{{matched}},"features":[]}""";

    [Fact]
    public async Task ImportFeaturesAsync_OverwriteFromASourceThatReportsNoFeatures_EmptiesTheTable()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("wfs_emptied");
        try
        {
            var request = new OgcWfsImportRequest
            {
                ServiceUrl = DefaultServiceUrl,
                TargetSchema = schemaName,
                ApplyMode = true,
                AllowUnsafeLocalUrls = true,
                OverwriteExisting = true,
            };
            using var seedClient = new HttpClient(new FakeWfsHandler(BuildPointFeatureCollection(("First", 1, -157.85, 21.30))));
            await CreateService(seedClient, BuildPointInventory(), targetSchema: schemaName).ImportFeaturesAsync(request);

            using var emptyClient = new HttpClient(new FakeWfsHandler(BuildPointFeatureCollection()));
            var result = await CreateService(emptyClient, BuildPointInventory(), targetSchema: schemaName).ImportFeaturesAsync(request);

            result.Success.Should().BeTrue(result.ErrorMessage);
            (await ReadCityRowsAsync(schemaName, "wfs_cities")).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }
}
