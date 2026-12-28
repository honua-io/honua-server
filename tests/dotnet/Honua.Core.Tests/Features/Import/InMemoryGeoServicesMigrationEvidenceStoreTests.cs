// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Tests.Features.Import;

public sealed class InMemoryGeoServicesMigrationEvidenceStoreTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SaveManifestAsync_ThenList_ReturnsManifestOnlyStatus()
    {
        var store = new InMemoryGeoServicesMigrationEvidenceStore();
        var record = NewRecord("run-1", "https://example.com/arcgis/rest/services/Roads/FeatureServer");

        await store.SaveManifestAsync(record, BuildManifest(targetCount: 2));

        var list = await store.ListAsync(new GeoServicesMigrationRunFilter());
        list.TotalCount.Should().Be(1);
        list.Items.Should().HaveCount(1);
        list.Items[0].RunId.Should().Be("run-1");
        list.Items[0].Status.Should().Be(GeoServicesMigrationRunStatuses.ManifestOnly);
        list.Items[0].HasParity.Should().BeFalse();
        list.Items[0].TargetResourceCount.Should().Be(2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SaveParityAsync_AfterManifest_PromotesStatusToParityClassification()
    {
        var store = new InMemoryGeoServicesMigrationEvidenceStore();
        await store.SaveManifestAsync(NewRecord("run-1", "https://example.com/a"), BuildManifest());

        await store.SaveParityAsync("run-1", BuildParity(GeoServicesMigrationParityClassifications.Warn));

        var list = await store.ListAsync(new GeoServicesMigrationRunFilter());
        list.Items[0].Status.Should().Be(GeoServicesMigrationRunStatuses.Warn);
        list.Items[0].HasParity.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SaveParityAsync_WithoutManifest_Throws()
    {
        var store = new InMemoryGeoServicesMigrationEvidenceStore();

        var act = async () => await store.SaveParityAsync("missing", BuildParity());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*missing*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ListAsync_FiltersBySourceUrlSubstring_CaseInsensitive()
    {
        var store = new InMemoryGeoServicesMigrationEvidenceStore();
        await store.SaveManifestAsync(NewRecord("a", "https://example.com/arcgis/Parcels"), BuildManifest());
        await store.SaveManifestAsync(NewRecord("b", "https://example.com/arcgis/Roads"), BuildManifest());

        var result = await store.ListAsync(new GeoServicesMigrationRunFilter { SourceUrl = "parcels" });

        result.TotalCount.Should().Be(1);
        result.Items[0].RunId.Should().Be("a");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ListAsync_FiltersByStatus_ManifestOnlyAndPass()
    {
        var store = new InMemoryGeoServicesMigrationEvidenceStore();
        await store.SaveManifestAsync(NewRecord("a", "https://example.com/a"), BuildManifest());
        await store.SaveManifestAsync(NewRecord("b", "https://example.com/b"), BuildManifest());
        await store.SaveParityAsync("b", BuildParity(GeoServicesMigrationParityClassifications.Pass));

        var passOnly = await store.ListAsync(new GeoServicesMigrationRunFilter { Status = GeoServicesMigrationRunStatuses.Pass });
        passOnly.TotalCount.Should().Be(1);
        passOnly.Items[0].RunId.Should().Be("b");

        var manifestOnly = await store.ListAsync(new GeoServicesMigrationRunFilter { Status = GeoServicesMigrationRunStatuses.ManifestOnly });
        manifestOnly.TotalCount.Should().Be(1);
        manifestOnly.Items[0].RunId.Should().Be("a");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ListAsync_OrdersNewestFirst_AndPaginates()
    {
        var store = new InMemoryGeoServicesMigrationEvidenceStore();
        var origin = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            await store.SaveManifestAsync(
                NewRecord($"run-{i}", $"https://example.com/{i}", origin.AddMinutes(i)),
                BuildManifest());
        }

        var page0 = await store.ListAsync(new GeoServicesMigrationRunFilter { Page = 0, PageSize = 2 });
        page0.TotalCount.Should().Be(5);
        page0.Items.Select(i => i.RunId).Should().Equal("run-4", "run-3");

        var page1 = await store.ListAsync(new GeoServicesMigrationRunFilter { Page = 1, PageSize = 2 });
        page1.Items.Select(i => i.RunId).Should().Equal("run-2", "run-1");

        var page2 = await store.ListAsync(new GeoServicesMigrationRunFilter { Page = 2, PageSize = 2 });
        page2.Items.Select(i => i.RunId).Should().Equal("run-0");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task GetManifestAsync_ReturnsPersistedArtifact()
    {
        var store = new InMemoryGeoServicesMigrationEvidenceStore();
        var manifest = BuildManifest(targetCount: 3);
        await store.SaveManifestAsync(NewRecord("run-1", "https://example.com/x"), manifest);

        var fetched = await store.GetManifestAsync("run-1");

        fetched.Should().NotBeNull();
        fetched!.TargetResources.Should().HaveCount(3);
        fetched.SourceKind.Should().Be("geoservices-rest");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task GetParityAsync_ReturnsNullWhenAbsent()
    {
        var store = new InMemoryGeoServicesMigrationEvidenceStore();
        await store.SaveManifestAsync(NewRecord("run-1", "https://example.com/x"), BuildManifest());

        (await store.GetParityAsync("run-1")).Should().BeNull();
        (await store.GetParityAsync("missing")).Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SaveManifestAsync_AfterParity_ClearsStaleVerdict()
    {
        // A later manifest must not keep the previous run's pass.
        var store = new InMemoryGeoServicesMigrationEvidenceStore();
        await store.SaveManifestAsync(NewRecord("run-1", "https://example.com/v1"), BuildManifest(targetCount: 1));
        await store.SaveParityAsync("run-1", BuildParity(GeoServicesMigrationParityClassifications.Pass));

        await store.SaveManifestAsync(NewRecord("run-1", "https://example.com/v2"), BuildManifest(targetCount: 4));

        var list = await store.ListAsync(new GeoServicesMigrationRunFilter());
        list.Items.Should().ContainSingle();
        list.Items[0].Status.Should().Be(GeoServicesMigrationRunStatuses.ManifestOnly);
        list.Items[0].HasParity.Should().BeFalse();
        list.Items[0].TargetResourceCount.Should().Be(4);
        (await store.GetParityAsync("run-1")).Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("Pass", GeoServicesMigrationRunStatuses.Pass)]
    [InlineData("PASS", GeoServicesMigrationRunStatuses.Pass)]
    [InlineData("Warn", GeoServicesMigrationRunStatuses.Warn)]
    [InlineData("FAIL", GeoServicesMigrationRunStatuses.Fail)]
    public async Task ListAsync_NormalizesParityClassificationCase(string classification, string expectedStatus)
    {
        var store = new InMemoryGeoServicesMigrationEvidenceStore();
        await store.SaveManifestAsync(NewRecord("run-case", "https://example.com/v1"), BuildManifest());
        await store.SaveParityAsync("run-case", BuildParity(classification));

        var list = await store.ListAsync(new GeoServicesMigrationRunFilter());

        list.Items.Should().ContainSingle();
        list.Items[0].Status.Should().Be(expectedStatus);
        list.Items[0].HasParity.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SaveManifestAsync_Twice_IsIdempotentUpsert()
    {
        var store = new InMemoryGeoServicesMigrationEvidenceStore();
        await store.SaveManifestAsync(NewRecord("run-1", "https://example.com/v1"), BuildManifest(targetCount: 1));
        await store.SaveManifestAsync(NewRecord("run-1", "https://example.com/v2"), BuildManifest(targetCount: 7));

        var list = await store.ListAsync(new GeoServicesMigrationRunFilter());
        list.TotalCount.Should().Be(1);
        list.Items[0].SourceUrl.Should().Be("https://example.com/v2");
        list.Items[0].TargetResourceCount.Should().Be(7);
    }

    private static GeoServicesMigrationRunRecord NewRecord(string runId, string sourceUrl, DateTimeOffset? createdAt = null)
        => new()
        {
            RunId = runId,
            SourceUrl = sourceUrl,
            SourceDisplayName = "ArcGIS Source",
            SourceVersion = "11.2",
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            Actor = "operator@example.com"
        };

    private static MigrationManifestArtifact BuildManifest(int targetCount = 1)
    {
        var compatibility = new MigrationCompatibilityAssessment
        {
            Level = "compatible",
            Reason = "Layer can be represented.",
            ManualSteps = []
        };

        var targets = Enumerable.Range(0, targetCount)
            .Select(i => new MigrationManifestTargetResource
            {
                SourceResourceId = $"resource:Roads:layer:{i}",
                SourceKind = "layer",
                Action = "publish",
                TargetResourceId = $"target:resource:roads:layer-{i}",
                TargetServiceName = "roads",
                TargetResourceName = $"layer-{i}",
                Compatibility = compatibility
            })
            .ToArray();

        return new MigrationManifestArtifact
        {
            SourceKind = "geoservices-rest",
            Source = new MigrationSourceIdentity
            {
                DisplayName = "ArcGIS Source",
                BaseUrl = "https://example.com/arcgis/rest/services/Roads/FeatureServer",
                Product = "ArcGIS",
                Version = "11.2"
            },
            Summary = new MigrationManifestSummary
            {
                SourceResourceCount = targetCount,
                TargetResourceCount = targetCount
            },
            TargetResources = targets
        };
    }

    private static GeoServicesMigrationParityArtifact BuildParity(string classification = "pass")
    {
        return new GeoServicesMigrationParityArtifact
        {
            SourceKind = "geoservices-rest",
            Source = new MigrationSourceIdentity
            {
                DisplayName = "ArcGIS Source",
                BaseUrl = "https://example.com/arcgis/rest/services/Roads/FeatureServer"
            },
            Classification = classification,
            Reasons = []
        };
    }
}
