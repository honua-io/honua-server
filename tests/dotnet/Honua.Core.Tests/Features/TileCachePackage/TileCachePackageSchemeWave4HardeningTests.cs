// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.TileCachePackage.Services;
using Honua.Core.Features.Tiles;
using Honua.Core.Tests.Features.Migration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Honua.Core.Tests.Features.TileCachePackage;

public sealed class TileCachePackageSchemeWave4HardeningTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(25)]
    [InlineData(1024)]
    [InlineData(2048)]
    public void Scheme_ZoomLevelAboveSupportedMaximum_IsRejected(int excessiveLevel)
    {
        var lods = new[]
        {
            new TileCacheLodSample(0, (2d * TileCachePackageScheme.WebMercatorHalfWorldMeters) / 256d, null),
            new TileCacheLodSample(excessiveLevel, 1e-9, null)
        };

        var act = () => TileCachePackageScheme.Resolve(
            3857,
            -TileCachePackageScheme.WebMercatorHalfWorldMeters,
            TileCachePackageScheme.WebMercatorHalfWorldMeters,
            256,
            lods);

        act.Should().Throw<NotSupportedException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Scheme_HighZoomWorldCrs84MismatchWithinLegacyAbsoluteTolerance_IsRejected()
    {
        const int zoom = 20;
        var expected = (180d / 256d) / Math.Pow(2d, zoom);
        var distorted = expected + 5e-7;
        var lods = new[] { new TileCacheLodSample(zoom, distorted, null) };

        var act = () => TileCachePackageScheme.Resolve(4326, -180d, 90d, 256, lods);

        act.Should().Throw<NotSupportedException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Scheme_MaxSupportedZoomLevelExactResolution_IsAccepted()
    {
        const int zoom = TileMath.MaxSupportedZoomLevel;
        var expected = (180d / 256d) / Math.Pow(2d, zoom);
        var lods = new[] { new TileCacheLodSample(zoom, expected, null) };

        var match = TileCachePackageScheme.Resolve(4326, -180d, 90d, 256, lods);

        match.Identifier.Should().Be(TileCachePackageScheme.WorldCrs84Quad);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task AdvanceAsync_WhenRelationshipClaimLostToAnotherNode_SkipsRelationshipApply()
    {
        var catalog = Substitute.For<IMigrationBatchRunCatalog, IMigrationBatchRelationshipClaimStore>();
        var claimStore = (IMigrationBatchRelationshipClaimStore)catalog;
        var importService = Substitute.For<IGeoservicesImportService>();
        var orchestrator = BuildOrchestratorWithClaimDenied(catalog, importService);

        var result = await orchestrator.AdvanceAsync("batch-cas-lost");

        result.Should().NotBeNull();
        await claimStore.Received(1).TryClaimRelationshipApplyAsync("batch-cas-lost", Arg.Any<CancellationToken>());
        await importService.DidNotReceiveWithAnyArgs().ApplyRelationshipsAsync(
            default!, default!, default, default);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task AdvanceAsync_WhenRelationshipApplyThrows_ReleasesDistributedClaim()
    {
        var catalog = Substitute.For<IMigrationBatchRunCatalog, IMigrationBatchRelationshipClaimStore>();
        var claimStore = (IMigrationBatchRelationshipClaimStore)catalog;
        var importService = Substitute.For<IGeoservicesImportService>();
        importService.ApplyRelationshipsAsync(
                Arg.Any<MigrationManifestArtifact>(),
                Arg.Any<IReadOnlyDictionary<string, int>>(),
                Arg.Any<IMetadataV2GraphStore?>(),
                Arg.Any<CancellationToken>())
            .Returns<MigrationRelationshipApplyOutcome[]>(_ => throw new InvalidOperationException("transient catalog failure"));
        var orchestrator = BuildOrchestratorWithClaimGranted(catalog, importService);

        var act = async () => await orchestrator.AdvanceAsync("batch-cas-fail");

        await act.Should().ThrowAsync<InvalidOperationException>();
        await claimStore.Received(1).TryClaimRelationshipApplyAsync("batch-cas-fail", Arg.Any<CancellationToken>());
        await claimStore.Received(1).ReleaseRelationshipApplyClaimAsync("batch-cas-fail", Arg.Any<CancellationToken>());
    }

    private static MigrationBatchOrchestrator BuildOrchestratorWithClaimGranted(
        IMigrationBatchRunCatalog catalog,
        IGeoservicesImportService importService)
    {
        ConfigureCatalog(catalog, "batch-cas-fail");
        ((IMigrationBatchRelationshipClaimStore)catalog)
            .TryClaimRelationshipApplyAsync("batch-cas-fail", Arg.Any<CancellationToken>())
            .Returns(true);
        return CreateOrchestrator(catalog, importService);
    }

    private static MigrationBatchOrchestrator BuildOrchestratorWithClaimDenied(
        IMigrationBatchRunCatalog catalog,
        IGeoservicesImportService importService)
    {
        ConfigureCatalog(catalog, "batch-cas-lost");
        ((IMigrationBatchRelationshipClaimStore)catalog)
            .TryClaimRelationshipApplyAsync("batch-cas-lost", Arg.Any<CancellationToken>())
            .Returns(false);
        return CreateOrchestrator(catalog, importService);
    }

    private static void ConfigureCatalog(IMigrationBatchRunCatalog catalog, string batchId)
    {
        const string sourceUrl = "https://source.example/rest/services/demo/FeatureServer";
        var batch = new MigrationBatchRunRecord
        {
            BatchId = batchId,
            SourceKind = "geoservices",
            SourceUrl = sourceUrl,
            Status = MigrationBatchRunStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            TotalChildren = 1,
            ApplyRelationships = true,
            RelationshipsApplied = false
        };
        var child = MigrationBatchOrchestratorHardeningTests.SucceededChild(batchId) with
        {
            ServiceUrl = sourceUrl,
            TableName = "parcels",
        };

        catalog.GetAsync(batchId, Arg.Any<CancellationToken>()).Returns(batch);
        catalog.GetChildrenAsync(batchId, Arg.Any<CancellationToken>()).Returns([child]);
        catalog.GetManifestBodyAsync(batchId, Arg.Any<CancellationToken>())
            .Returns(SerializeMinimalManifest(sourceUrl));
    }

    private static string SerializeMinimalManifest(string sourceUrl)
        => JsonSerializer.Serialize(new MigrationManifestArtifact
        {
            SourceKind = "geoservices-rest",
            Source = new MigrationSourceIdentity
            {
                DisplayName = "Demo",
                BaseUrl = sourceUrl,
                ServiceType = "FeatureServer"
            },
            Summary = new MigrationManifestSummary(),
            TargetResources = [],
            FidelityMatrix = new MigrationFidelityMatrix { Cells = [] }
        }, MigrationEvidencePackJsonContext.Default.MigrationManifestArtifact);

    private static MigrationBatchOrchestrator CreateOrchestrator(
        IMigrationBatchRunCatalog catalog,
        IGeoservicesImportService importService)
    {
        var services = new ServiceCollection();
        services.AddSingleton(catalog);
        services.AddSingleton(Substitute.For<IDistributedImportJobManager>());
        services.AddSingleton(importService);
        var provider = services.BuildServiceProvider();
        return new MigrationBatchOrchestrator(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MigrationBatchOrchestrator>.Instance);
    }
}
