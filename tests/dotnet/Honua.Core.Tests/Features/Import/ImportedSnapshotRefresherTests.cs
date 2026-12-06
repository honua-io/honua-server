// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Core.Tests.Features.Import;

public sealed class ImportedSnapshotRefresherTests
{
    private static readonly ImportResult Replaced = ImportResult.CreateSuccess(
        "parcels", SupportedFileFormat.GeoJson, featureCount: 3, physicalTableName: "imported_parcels", schema: "public");

    [UnitTest]
    public async Task RefreshAsync_PublishedLayerRefreshFails_ReportsTheImportAsFailed()
    {
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.RefreshMaterializedFeaturesForSourceTableAsync("Host=db", "public", "imported_parcels", Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException("Layer snapshot materialization exceeded its budget."));
        var reported = new List<Exception>();
        await using var services = ServicesWith(publishing);

        var result = await ImportedSnapshotRefresher.RefreshAsync(new(services, reported.Add), Replaced, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(ImportFailureCodes.PublishedLayerNotRefreshed, result.ErrorCode);
        Assert.Equal(ImportFailureKind.ServerFault, ImportFailureCodes.KindOf(result));
        Assert.Contains("still serves the previous data", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(Replaced.FeatureCount, result.FeatureCount);
        Assert.IsType<TimeoutException>(Assert.Single(reported));
        Assert.Equal(result.ErrorMessage, BackgroundImportFailure.From(result).Message);
    }

    [UnitTest]
    public async Task RefreshAsync_PublishedLayersRefreshed_KeepsTheImportResultAndInvalidatesEachLayersCaches()
    {
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.RefreshMaterializedFeaturesForSourceTableAsync("Host=db", "public", "imported_parcels", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaterializedFeatureRefreshResult>>([Refreshed(41), Refreshed(42)]));
        var caches = Substitute.For<IEditedLayerCacheInvalidator>();
        await using var services = ServicesWith(publishing, caches);

        var result = await ImportedSnapshotRefresher.RefreshAsync(new(services, error => throw error), Replaced, CancellationToken.None);

        Assert.Same(Replaced, result);
        await caches.Received(1).InvalidateEditedStorageLayerAsync(41, Arg.Any<CancellationToken>());
        await caches.Received(1).InvalidateEditedStorageLayerAsync(42, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task RefreshAsync_RefreshFails_LeavesCachesAlone()
    {
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.RefreshMaterializedFeaturesForSourceTableAsync("Host=db", "public", "imported_parcels", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("refresh failed"));
        var caches = Substitute.For<IEditedLayerCacheInvalidator>();
        await using var services = ServicesWith(publishing, caches);

        await ImportedSnapshotRefresher.RefreshAsync(new(services, _ => { }), Replaced, CancellationToken.None);

        await caches.DidNotReceiveWithAnyArgs().InvalidateEditedStorageLayerAsync(default, default);
    }

    [UnitTest]
    public async Task RefreshAsync_SecondLayerFails_InvalidatesTheCommittedLayerAndReportsTheImportAsFailed()
    {
        var publishing = Substitute.For<ILayerPublishingService>();
        var failure = SnapshotRefreshIncompleteException.ForFailures([Refreshed(41)], [new TimeoutException("budget")]);
        publishing.RefreshMaterializedFeaturesForSourceTableAsync("Host=db", "public", "imported_parcels", Arg.Any<CancellationToken>())
            .ThrowsAsync(failure);
        var caches = Substitute.For<IEditedLayerCacheInvalidator>();
        var reported = new List<Exception>();
        await using var services = ServicesWith(publishing, caches);

        var result = await ImportedSnapshotRefresher.RefreshAsync(new(services, reported.Add), Replaced, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(ImportFailureCodes.PublishedLayerNotRefreshed, result.ErrorCode);
        Assert.Same(failure, Assert.Single(reported));
        await caches.Received(1).InvalidateEditedStorageLayerAsync(41, Arg.Any<CancellationToken>());
        await caches.ReceivedWithAnyArgs(1).InvalidateEditedStorageLayerAsync(default, default);
    }

    [UnitTest]
    public async Task RefreshAsync_CanceledAfterALayerCommitted_PurgesItAndThrowsTheCancellation()
    {
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.RefreshMaterializedFeaturesForSourceTableAsync("Host=db", "public", "imported_parcels", Arg.Any<CancellationToken>())
            .ThrowsAsync(SnapshotRefreshIncompleteException.ForFailures([Refreshed(41)], [new OperationCanceledException()]));
        var caches = Substitute.For<IEditedLayerCacheInvalidator>();
        await using var services = ServicesWith(publishing, caches);

        var refresh = () => ImportedSnapshotRefresher.RefreshAsync(new(services, error => throw error), Replaced, CancellationToken.None);

        await Assert.ThrowsAsync<OperationCanceledException>(refresh);
        await caches.Received(1).InvalidateEditedStorageLayerAsync(41, CancellationToken.None);
    }

    [UnitTest]
    public async Task RefreshAsync_CacheInvalidationFails_ReportsTheImportAsFailed()
    {
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.RefreshMaterializedFeaturesForSourceTableAsync("Host=db", "public", "imported_parcels", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaterializedFeatureRefreshResult>>([Refreshed(41)]));
        var caches = Substitute.For<IEditedLayerCacheInvalidator>();
        caches.InvalidateEditedStorageLayerAsync(41, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("cdn down"));
        var reported = new List<Exception>();
        await using var services = ServicesWith(publishing, caches);

        var result = await ImportedSnapshotRefresher.RefreshAsync(new(services, reported.Add), Replaced, CancellationToken.None);

        Assert.False(result.Success);
        Assert.IsType<InvalidOperationException>(Assert.Single(reported));
    }

    private static MaterializedFeatureRefreshResult Refreshed(int storageLayerId) => new()
    {
        StorageLayerId = storageLayerId,
        LayerName = "Parcels",
        Schema = "public",
        Table = "imported_parcels"
    };

    private static ServiceProvider ServicesWith(ILayerPublishingService publishing, IEditedLayerCacheInvalidator? caches = null)
    {
        var connections = Substitute.For<IDatabaseConnectionProvider>();
        connections.GetConnectionString().Returns("Host=db");
        var services = new ServiceCollection()
            .AddSingleton(publishing)
            .AddSingleton(connections);
        if (caches is not null)
        {
            services.AddSingleton(caches);
        }

        return services.BuildServiceProvider();
    }
}
