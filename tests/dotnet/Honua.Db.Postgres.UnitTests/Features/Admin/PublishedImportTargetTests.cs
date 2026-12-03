// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed class PublishedImportTargetTests
{
    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void BindService_ExistingFacets_RequiresExactSelectedIdentity(bool selectedFacetChanged)
    {
        var request = Request();
        var target = request.ImportTarget!;
        var planned = new MetadataV2Service
        {
            Metadata = new() { Id = target.ServiceId!, Name = target.ServiceName, Title = "Operator title" },
            FolderId = target.FolderId,
            PublicName = target.PublicName,
            Route = "/operator/configured/FeatureServer"
        };
        var other = planned with { Metadata = planned.Metadata with { Id = "other-facet" }, ServiceType = MetadataV2ServiceType.EsriMapService };
        var graph = new MetadataV2Graph { Folders = [target.CreateFolderDefinition()!], Services = [other, planned] };
        var selected = selectedFacetChanged ? other : planned;
        var bind = () => PublishedImportTarget.BindService(graph, selected, request);

        if (selectedFacetChanged)
            bind.Should().Throw<LayerPublishingException>().Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
        else
            bind().Should().BeSameAs(planned);
    }

    [UnitTest]
    public void RequireReplacement_LayerBelongsToAnotherService_Refuses()
    {
        var request = Request();
        var graph = new MetadataV2Graph
        {
            Folders = [request.ImportTarget!.CreateFolderDefinition()!],
            Services = [new()
            {
                Metadata = new() { Id = "planned-service", Name = "parcels" }, PublicName = "Parcels", FolderId = "planned-folder"
            }],
            Publications = [new() { Metadata = new() { Id = "publication" }, ResourceId = "layer", ServiceId = "another-service" }]
        };
        var replace = () => PublishedImportTarget.RequireReplacement(graph, "layer", request, null);
        replace.Should().Throw<LayerPublishingException>().Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
    }

    [UnitTest]
    public void BindService_TargetNameOccupiedByAnotherIncarnation_Refuses()
    {
        var service = new MetadataV2Service { Metadata = new() { Id = "unrelated", Name = "parcels" } };
        var graph = new MetadataV2Graph { Services = [service] };
        var bind = () => PublishedImportTarget.BindService(graph, service, Request());
        bind.Should().Throw<LayerPublishingException>().Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
    }

    [UnitTest]
    public void BindService_ExistingServiceRemoved_RefusesRatherThanRecreatingIt()
    {
        var request = Request();
        var existing = request.ImportTarget! with { ExistingService = true };
        var bind = () => PublishedImportTarget.BindService(new(), new(), Request(existing));
        bind.Should().Throw<LayerPublishingException>().Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
    }

    [UnitTheory]
    [InlineData(true, "Survey")]
    [InlineData(false, "Renamed")]
    public void PrepareFolder_PlannedFolderDeletedOrRenamed_Refuses(bool deleted, string name)
    {
        var target = Request().ImportTarget!;
        var folder = target.CreateFolderDefinition()!;
        var graph = new MetadataV2Graph
        {
            Folders = [folder with { Deleted = deleted, Metadata = folder.Metadata with { Name = name } }]
        };
        var prepare = () => PublishedImportTarget.PrepareFolder(graph, Request(target), null);
        prepare.Should().Throw<LayerPublishingException>().Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
    }

    private static LayerPublishRequest Request(GeoservicesImportTarget? target = null)
    {
        target ??= new()
        {
            ServiceId = "planned-service",
            ServiceName = "parcels",
            PublicName = "Parcels",
            FolderId = "planned-folder",
            FolderName = "Survey"
        };
        return new()
        {
            Schema = "public",
            Table = "parcels",
            LayerName = "Parcels",
            ServiceName = target.ServiceName,
            PublicName = target.PublicName,
            FolderId = new(target.FolderId),
            ImportTarget = target,
            Namespace = target.Namespace
        };
    }
}
