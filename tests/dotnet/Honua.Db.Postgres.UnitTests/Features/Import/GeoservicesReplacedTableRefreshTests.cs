// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.Migration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoservicesReplacedTableRefreshTests
{
    [Fact]
    public async Task RefreshLayersOfReplacedTableAsync_LayerRefreshFails_StillRemapsAttachmentsOfEveryLayer()
    {
        const int committedLayerId = 7;
        const int failedLayerId = 8;
        var objectIds = new Dictionary<long, long> { [101] = 1 };
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.RefreshMaterializedFeaturesForSourceTableAsync("Host=unused", "honua_data", "parcels", Arg.Any<CancellationToken>())
            .ThrowsAsync(SnapshotRefreshIncompleteException.ForFailures(
                [Refreshed(committedLayerId)], [new InvalidOperationException("The second layer failed.")]));
        var attachments = Substitute.For<IImportedAttachmentStore>();
        var publication = new GeoservicesLayerPublicationService(
            NullLogger<GeoservicesLayerPublicationService>.Instance, publishing);

        var refresh = () => publication.RefreshLayersOfReplacedTableAsync(new("Host=unused", "honua_data", "parcels")
        {
            LayerIds = [committedLayerId, failedLayerId],
            ImportSource = "source-hash",
            ReplacedSourceObjectIds = objectIds,
            ImportedAttachmentStore = attachments,
            Warnings = [],
        });

        await refresh.Should().ThrowAsync<GeoservicesImportAbortedException>();
        await attachments.Received(1).RemapImportedAttachmentsAsync(
            Arg.Is<ImportedAttachmentRemap>(r => r.LayerId == committedLayerId && r.ImportSource == "source-hash" && ReferenceEquals(r.SourceObjectIds, objectIds)),
            Arg.Any<CancellationToken>());
        await attachments.Received(1).RemapImportedAttachmentsAsync(
            Arg.Is<ImportedAttachmentRemap>(r => r.LayerId == failedLayerId && r.ImportSource == "source-hash" && ReferenceEquals(r.SourceObjectIds, objectIds)),
            Arg.Any<CancellationToken>());
    }

    private static MaterializedFeatureRefreshResult Refreshed(int layerId) => new()
    {
        StorageLayerId = layerId,
        LayerName = "Parcels",
        Schema = "honua_data",
        Table = "parcels",
    };
}
