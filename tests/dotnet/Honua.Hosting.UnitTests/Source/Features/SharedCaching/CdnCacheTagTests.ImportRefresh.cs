// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Caching;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Hosting.UnitTests.Features.SharedCaching;

public sealed partial class CdnCacheTagTests
{
    [UnitTest]
    public async Task ReplaceImport_RefreshesPublishedLayer_ClearsItsServerCacheAndPurgesItsTiles()
    {
        var outputCache = Substitute.For<IOutputCacheStore>();
        var catalog = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(PublishedStorageLayers()))
            .BuildServiceProvider();
        var invalidation = new OutputCacheInvalidationService(outputCache, null, null,
            catalog.GetRequiredService<IServiceScopeFactory>(), null,
            NullLogger<OutputCacheInvalidationService>.Instance, Service(new SharedLeases(_time)));
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.RefreshMaterializedFeaturesForSourceTableAsync("Host=db", "public", "imported_parcels", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaterializedFeatureRefreshResult>>(
                [new() { StorageLayerId = 741, LayerName = "Parcels", Schema = "public", Table = "imported_parcels" }]));
        var connections = Substitute.For<IDatabaseConnectionProvider>();
        connections.GetConnectionString().Returns("Host=db");
        await using var services = new ServiceCollection()
            .AddSingleton(publishing)
            .AddSingleton(connections)
            .AddSingleton<IEditedLayerCacheInvalidator>(invalidation)
            .BuildServiceProvider();
        var replaced = ImportResult.CreateSuccess(
            "parcels", SupportedFileFormat.GeoJson, featureCount: 3, physicalTableName: "imported_parcels", schema: "public");

        var result = await ImportedSnapshotRefresher.RefreshAsync(new(services, error => throw error), replaced, CancellationToken.None);

        result.Success.Should().BeTrue();
        await outputCache.Received().EvictByTagAsync("layer:741", Arg.Any<CancellationToken>());
        await outputCache.Received().EvictByTagAsync("tiles", Arg.Any<CancellationToken>());
        _cloudFront.Accepted.SelectMany(paths => paths).Should().Contain("#honua-scope:tiles/741");
    }
}
