// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed class PublishedServiceOrganizationTests
{
    [UnitTest]
    public void Apply_NewService_UsesPublicLeafForDisplayDefaults()
    {
        var graph = Graph();
        var defaults = Service() with
        {
            Metadata = Service().Metadata with { Title = "internal-parcels", Description = "Honua service 'internal-parcels'" },
            Route = "/rest/services/internal-parcels/FeatureServer"
        };
        var service = PublishedServiceOrganization.Apply(graph, defaults, Request("folder", "Parcels"));
        service.Metadata.Name.Should().Be("internal-parcels");
        service.Metadata.Title.Should().Be("Parcels");
        service.Metadata.Description.Should().NotContain("internal-parcels");
        service.Route.Should().Be(defaults.Route);
        service.FolderId.Should().Be("folder");
        service.EffectivePublicName.Should().Be("Parcels");
    }

    [UnitTest]
    public void Apply_NewServiceWithAuthoredMetadata_PreservesDisplayTextAndProtocolRoute()
    {
        var authored = Service() with { Route = "/ogc/features" };
        var published = PublishedServiceOrganization.Apply(Graph(), authored, Request("folder", "Parcels"));
        published.Metadata.Title.Should().Be(authored.Metadata.Title);
        published.Metadata.Description.Should().Be(authored.Metadata.Description);
        published.Route.Should().Be(authored.Route);
    }

    [UnitTest]
    public void Apply_ExistingServiceWithOmittedFolder_PreservesMembershipAndMetadata()
    {
        var existing = Service() with { FolderId = "folder", PublicName = "Parcels", Route = "/ogc/features" };
        var graph = Graph() with { Services = [existing] };
        var applied = PublishedServiceOrganization.Apply(graph, existing, Request());
        applied.Should().Be(existing);
    }

    [UnitTest]
    public void Apply_ExistingFolderServiceWithExplicitRoot_RejectsImplicitMove()
    {
        var existing = Service() with { FolderId = "folder", PublicName = "Parcels" };
        var graph = Graph() with { Services = [existing] };
        var apply = () => PublishedServiceOrganization.Apply(graph, existing, Request(null, "Parcels"));
        apply.Should().Throw<LayerPublishingException>().Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
    }

    [UnitTest]
    public void Apply_NewServiceInOtherTenantFolder_Rejects()
    {
        var service = Service() with { Metadata = Service().Metadata with { Tenant = "other" } };
        var apply = () => PublishedServiceOrganization.Apply(Graph(), service, Request("folder", "Parcels"));
        apply.Should().Throw<LayerPublishingException>();
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("FeatureServer")]
    [InlineData("Utilities")]
    [InlineData("a/b")]
    public void Apply_InvalidRootPublicLeaf_RejectsRatherThanUsingLogicalFallback(string leaf)
    {
        var publish = () => PublishedServiceOrganization.Apply(Graph(), Service(), Request(null, leaf));
        publish.Should().Throw<LayerPublishingException>().Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Validation);
    }

    [UnitTheory]
    [InlineData("Kona Parcels")]
    [InlineData("Kailua-Kona Parcels \u02bbOhana")]
    [InlineData("Kona\u2019s parcels")]
    public void RequirePublicNameForNewService_NonIdentifierName_StatesTheRuleBeforePublishing(string serviceName)
    {
        var publish = () => PublishedServiceOrganization.RequirePublicNameForNewService(Graph(), serviceName, Request());

        publish.Should().Throw<LayerPublishingException>()
            .Which.Message.Should().StartWith("This service name is not allowed:").And.Contain("ASCII letters, digits, '_' and '-'");
        PublishedServiceOrganization.NewServiceNameProblem(Graph(), serviceName, publicName: null)
            .Should().Contain("ASCII letters, digits, '_' and '-'");
    }

    [UnitTest]
    public void NewServiceNameProblem_ExistingServiceOrValidName_ReportsNothing()
    {
        var legacy = Service() with { Metadata = Service().Metadata with { Name = "Legacy Parcels" } };
        var graph = Graph() with { Services = [legacy] };

        PublishedServiceOrganization.NewServiceNameProblem(graph, "legacy parcels", publicName: null).Should().BeNull();
        PublishedServiceOrganization.NewServiceNameProblem(Graph(), "Kona_Parcels-2", publicName: null).Should().BeNull();
        PublishedServiceOrganization.NewServiceNameProblem(Graph(), "Utilities", publicName: null).Should().BeNull();
        PublishedServiceOrganization.NewServiceNameProblem(Graph(), "MapServer", publicName: null).Should().NotBeNull();
        PublishedServiceOrganization.NewServiceNameProblem(Graph(), "Kona Parcels", publicName: "Kona_Parcels").Should().BeNull();
    }

    [UnitTheory]
    [InlineData("internal-parcels")]
    [InlineData("INTERNAL-PARCELS")]
    [InlineData("service")]
    public void RequireNewService_ExistingServiceNameOrInternalId_ThrowsConflict(string serviceName)
    {
        var graph = Graph() with { Services = [Service()] };
        var request = new LayerPublishRequest
        {
            Schema = "public",
            Table = "parcels",
            LayerName = "Parcels",
            RequireNewService = true
        };

        var check = () => PublishedServiceOrganization.RequireNewService(graph, serviceName, request);

        check.Should().Throw<LayerPublishingException>()
            .Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
    }

    [UnitTest]
    public void RequireNewService_NewServiceOrFlagOff_AllowsPublish()
    {
        var graph = Graph() with { Services = [Service()] };
        var requireNew = new LayerPublishRequest
        {
            Schema = "public",
            Table = "parcels",
            LayerName = "Parcels",
            RequireNewService = true
        };

        var checkNew = () => PublishedServiceOrganization.RequireNewService(graph, "brand-new", requireNew);
        var checkDefault = () => PublishedServiceOrganization.RequireNewService(graph, "internal-parcels", Request());

        checkNew.Should().NotThrow();
        checkDefault.Should().NotThrow();
    }

    private static MetadataV2Graph Graph() => new()
    {
        Folders = [new() { Metadata = new() { Id = "folder", Name = "Survey" } }]
    };

    private static MetadataV2Service Service() => new()
    {
        Metadata = new() { Id = "service", Name = "internal-parcels", Title = "Custom title", Description = "Custom description" }
    };

    private static LayerPublishRequest Request() => new() { Schema = "public", Table = "parcels", LayerName = "Parcels" };

    private static LayerPublishRequest Request(string? folder, string leaf) => new()
    {
        Schema = "public",
        Table = "parcels",
        LayerName = "Parcels",
        FolderId = new(folder),
        PublicName = leaf
    };
}
