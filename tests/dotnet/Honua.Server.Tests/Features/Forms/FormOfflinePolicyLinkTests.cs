// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Forms;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Forms;

[Protocol(TestProtocols.Admin)]
public sealed class FormOfflinePolicyLinkTests
{
    [UnitTest]
    [Operation(Operations.Configuration)]
    [Endpoint("GET /api/v1/forms/{formId}/offline-policy")]
    public void OfflinePolicyLinks_UseTheConfiguredPublicBaseUrl_NotTheHostHeader()
    {
        var context = PolicyRequest("https://maps.example.com/gis");

        var link = FormOfflinePolicyService.Absolute(context, "/api/v1/fieldcollection/changes");

        link.Should().Be("https://maps.example.com/gis/api/v1/fieldcollection/changes");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    [Endpoint("GET /api/v1/forms/{formId}/offline-policy")]
    public void OfflinePolicyLinks_WithoutAPublicBaseUrl_NeverUseTheHostHeader()
    {
        var context = PolicyRequest(publicBaseUrl: null);

        var link = FormOfflinePolicyService.Absolute(context, "/api/v1/fieldcollection/changes");

        link.Should().EndWith("/api/v1/fieldcollection/changes");
        link.Should().NotContain("forged.example.net");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    [Endpoint("GET /api/v1/forms/{formId}/offline-policy")]
    public void OfflinePolicyLinks_WithoutAPublicBaseUrl_KeepThePathBase()
    {
        var context = PolicyRequest(publicBaseUrl: null);
        context.Request.PathBase = "/gis";

        var link = FormOfflinePolicyService.Absolute(context, "/api/v1/fieldcollection/changes");

        link.Should().Be("https://localhost/gis/api/v1/fieldcollection/changes");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    [Endpoint("GET /api/v1/forms/{formId}/offline-policy")]
    public async Task ReplicaLinks_ResolveFolderAndPublicNameFromGraph()
    {
        var graph = new MetadataV2Graph
        {
            Folders = [new MetadataV2Folder { Metadata = new MetadataV2ObjectMetadata { Id = "fld-ops", Name = "ops" } }],
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "svc-internal", Name = "internal_parcels" },
                    FolderId = "fld-ops",
                    PublicName = "parcels_public",
                }
            ]
        };
        var provider = Substitute.For<IMetadataV2GraphProvider>();
        provider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(graph, "\"etag\"", DateTimeOffset.UtcNow));
        var context = PolicyRequest("https://maps.example.com", provider);

        var servicePath = await FormOfflinePolicyService.ResolveServicePathAsync(context, "svc-internal");
        var links = new List<Honua.Core.Features.Forms.Packages.FormLink>();
        FormOfflinePolicyService.AddReplicaLinks(context, servicePath, links);

        servicePath.Should().Be("/rest/services/ops/parcels_public");
        links.Should().Contain(l => l.Rel == "create-replica" && l.Href == "https://maps.example.com/rest/services/ops/parcels_public/FeatureServer/createReplica");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    [Endpoint("GET /api/v1/forms/{formId}/offline-policy")]
    public async Task ReplicaLinks_FallbackEscapesSegmentsWithoutEscapingSlash()
    {
        var context = PolicyRequest("https://maps.example.com");

        var servicePath = await FormOfflinePolicyService.ResolveServicePathAsync(context, "ops/field assets");
        var links = new List<Honua.Core.Features.Forms.Packages.FormLink>();
        FormOfflinePolicyService.AddReplicaLinks(context, servicePath, links);

        servicePath.Should().Be("/rest/services/ops/field%20assets");
        links.Should().Contain(l => l.Rel == "synchronize-replica" && l.Href == "https://maps.example.com/rest/services/ops/field%20assets/FeatureServer/synchronizeReplica");
    }

    private static DefaultHttpContext PolicyRequest(string? publicBaseUrl, IMetadataV2GraphProvider? graphProvider = null)
    {
        var settings = new Dictionary<string, string?> { ["Public:BaseUrl"] = publicBaseUrl };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration);
        if (graphProvider is not null)
        {
            services.AddSingleton(graphProvider);
        }

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("forged.example.net");
        return context;
    }
}
