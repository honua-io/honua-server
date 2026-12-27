// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin.Exports;

[Collection("Unit")]
public sealed class PublicExportPublicationFilterEligibilityTests
{
    [UnitTest]
    public async Task EvaluateAsync_WithPublicationPermanentFilterAndNoFilterService_RefusesWithReasonRowFilter()
    {
        var eligibility = CreateEligibilityWithoutFilterService();
        var (service, resource, publication) = CreateBaseLayer();
        var filteredPublication = publication with
        {
            PermanentFilter = new MetadataV2PermanentFilter
            {
                Expression = "status = 'public'",
                Language = MetadataV2PermanentFilterLanguages.GeoServicesSql,
            },
        };

        var result = await eligibility.EvaluateAsync(
            new PublicExportLayer(resource, service, filteredPublication),
            CancellationToken.None);

        result.IsEligible.Should().BeFalse();
        result.Reason.Should().Be(PublicExportEligibility.ReasonRowFilter);
    }

    [UnitTest]
    public async Task EvaluateSnapshotAsync_WithStacSiblingPublicationPermanentFilterAndNoFilterService_RefusesWithReasonRowFilter()
    {
        var eligibility = CreateEligibilityWithoutFilterService();
        var (snapshot, target) = CreateStacSiblingFilteredSnapshot();

        var result = await eligibility.EvaluateSnapshotAsync(snapshot, target, CancellationToken.None);

        result.IsEligible.Should().BeFalse();
        result.Reason.Should().Be(PublicExportEligibility.ReasonRowFilter);
    }

    private static (MetadataV2GraphSnapshot Snapshot, PublicExportLayerTarget Target) CreateStacSiblingFilteredSnapshot()
    {
        var (service, resource, publication) = CreateBaseLayer();
        var filteredFeatureLayer = publication with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-feature-0", Name = "parcels" },
            LayerIndex = 0,
            PublicationType = MetadataV2LayerType.OgcCollection,
            PermanentFilter = new MetadataV2PermanentFilter
            {
                Expression = "status = 'public'",
                Language = MetadataV2PermanentFilterLanguages.GeoServicesSql,
            },
        };
        var stacCollection = publication with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-stac-0", Name = "parcels-stac" },
            LayerIndex = 0,
            PublicationType = MetadataV2LayerType.StacCollection,
            PermanentFilter = null,
        };
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Revision = 1,
                Services = [service],
                Resources = [resource],
                Publications = [filteredFeatureLayer, stacCollection],
            },
            "etag-stac",
            DateTimeOffset.UtcNow);
        return (snapshot, new PublicExportLayerTarget(service.Metadata.Id, resource.Metadata.Id, stacCollection.Metadata.Id));
    }

    [UnitTest]
    public async Task EvaluateSnapshotAsync_WithUnfilteredPublication_RemainsEligible()
    {
        var eligibility = CreateEligibilityWithoutFilterService();
        var (service, resource, publication) = CreateBaseLayer();
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Revision = 1,
                Services = [service],
                Resources = [resource],
                Publications = [publication],
            },
            "etag-open",
            DateTimeOffset.UtcNow);

        var result = await eligibility.EvaluateSnapshotAsync(
            snapshot,
            new PublicExportLayerTarget(service.Metadata.Id, resource.Metadata.Id, publication.Metadata.Id),
            CancellationToken.None);

        result.IsEligible.Should().BeTrue();
        result.Reason.Should().BeNull();
    }

    private static PublicExportEligibility CreateEligibilityWithoutFilterService()
    {
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<AccessPolicy?>(),
                Arg.Any<AccessPolicy?>(),
                Arg.Any<object?>())
            .Returns(AccessDecision.Allowed());

        var rlsSource = Substitute.For<IRowLevelSecurityFilterSource>();
        rlsSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns((SqlFragment?)null);

        var fieldMaskSource = Substitute.For<IFieldMaskSource>();
        fieldMaskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<string>.Empty);

        var services = new ServiceCollection()
            .AddSingleton(evaluator)
            .AddSingleton(rlsSource)
            .AddSingleton(fieldMaskSource)
            .BuildServiceProvider();

        return new PublicExportEligibility(
            services,
            Options.Create(new TenantIsolationOptions { Enabled = false }),
            Options.Create(new TenantContextOptions { Enabled = false }));
    }

    private static (MetadataV2Service Service, MetadataV2Object Resource, MetadataV2Layer Publication) CreateBaseLayer()
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-pub", Name = "public-svc" },
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-pub", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Hidden = false },
                new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String, Hidden = false },
            ],
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-parcels", Name = "parcels" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            LayerIndex = 0,
        };
        return (service, resource, publication);
    }
}
