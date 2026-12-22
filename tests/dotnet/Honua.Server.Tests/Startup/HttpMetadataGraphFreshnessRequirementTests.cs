// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Caching;
using Honua.Server.Startup;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Startup;

// A read-only POST (query, search) uses the polled configuration generation like a GET; writes and admin
// requests read the current generation from the database.
public sealed class HttpMetadataGraphFreshnessRequirementTests
{
    private static readonly EndpointMetadataCollection ReadOnlyEndpointMetadata = new(ReadOnlyRequestMetadata.Instance);

    private static readonly string[] ReadOnlyPostRoutes =
    [
        "/rest/services/{serviceId}/FeatureServer/{layerId:int}/query",
        "/rest/services/{serviceId}/FeatureServer/query",
        "/rest/services/{serviceId}/MapServer/{layerId:int}/query",
        "/rest/services/{serviceId}/MapServer/query",
        "/stac/search",
        "/sharing/rest/search",
    ];

    private static readonly string[] AnonymousShareResolutionRoutes =
    [
        "GET /api/v{version:apiVersion}/console/share/link/{token}",
        "GET /api/v{version:apiVersion}/console/share/content/{id}",
        "POST /api/v{version:apiVersion}/console/share/embed/{token}/redeem",
    ];

    private static readonly string[] AnonymousOpenDataRoutes =
    [
        "GET /api/v{version:apiVersion}/open-data/datasets",
        "GET /api/v{version:apiVersion}/open-data/datasets/{id}",
        "GET /api/v{version:apiVersion}/open-data/datasets/{id}/data.json",
        "GET /api/v{version:apiVersion}/open-data/datasets/{id}/schema.org",
        "GET /api/v{version:apiVersion}/open-data/stac",
        "GET /api/v{version:apiVersion}/open-data/stac/collections/{collectionId}",
        "GET /api/v{version:apiVersion}/open-data/stac/collections/{collectionId}/items/{itemId}",
    ];

    [UnitTest]
    public void NoRequest_RequiresCurrentRevision()
        => Requirement(context: null).RequireCurrentRevision.Should().BeTrue();

    [UnitTest]
    public void Get_UsesRecentSnapshot()
        => Requirement(Request(HttpMethods.Get, "/rest/services/parcels/FeatureServer/0/query"))
            .RequireCurrentRevision.Should().BeFalse();

    [UnitTest]
    public void UnmarkedPost_RequiresCurrentRevision()
        => Requirement(Request(HttpMethods.Post, "/rest/services/parcels/FeatureServer/0/applyEdits"))
            .RequireCurrentRevision.Should().BeTrue();

    [UnitTest]
    public void ReadOnlyPost_UsesRecentSnapshot()
        => Requirement(Request(HttpMethods.Post, "/rest/services/parcels/FeatureServer/0/query", ReadOnlyEndpointMetadata))
            .RequireCurrentRevision.Should().BeFalse();

    [UnitTest]
    public void ReadOnlyMarker_DoesNotRelaxOtherWriteMethods()
        => Requirement(Request(HttpMethods.Put, "/rest/services/parcels/FeatureServer/0/query", ReadOnlyEndpointMetadata))
            .RequireCurrentRevision.Should().BeTrue();

    [UnitTest]
    public void ReadOnlyPostOnAdminPath_RequiresCurrentRevision()
        => Requirement(Request(HttpMethods.Post, "/api/admin/services/query", ReadOnlyEndpointMetadata))
            .RequireCurrentRevision.Should().BeTrue();

    [UnitTest]
    public void CurrentConfigurationMarkedGet_RequiresCurrentRevision()
        => Requirement(Request(HttpMethods.Get, "/api/v1/console/share/link/token",
                new EndpointMetadataCollection(CurrentConfigurationRequiredMetadata.Instance)))
            .RequireCurrentRevision.Should().BeTrue();

    [UnitTest]
    public void RouteTable_MarksEveryAnonymousShareResolutionRoute()
    {
        using var host = new TestWebApplicationFactory();
        using var _ = host.CreateClient();
        var marked = host.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<CurrentConfigurationRequiredMetadata>() is not null)
            .Select(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single()
                + " /" + endpoint.RoutePattern.RawText!.TrimStart('/'))
            .ToArray();

        marked.Should().Contain(AnonymousShareResolutionRoutes);
    }

    [UnitTest]
    public void RouteTable_MarksEveryAnonymousOpenDataRoute()
    {
        using var host = new TestWebApplicationFactory();
        using var _ = host.CreateClient();
        var marked = host.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<CurrentConfigurationRequiredMetadata>() is not null)
            .Select(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single()
                + " /" + endpoint.RoutePattern.RawText!.TrimStart('/'))
            .ToArray();

        marked.Should().Contain(AnonymousOpenDataRoutes);
    }

    [UnitTest]
    public void RouteTable_MarksQueryAndSearchPostsOnly()
    {
        using var host = new TestWebApplicationFactory();
        using var _ = host.CreateClient();
        var endpoints = host.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .ToArray();

        var marked = endpoints
            .Where(endpoint => endpoint.Metadata.GetMetadata<ReadOnlyRequestMetadata>() is not null)
            .ToArray();
        var markedPatterns = marked.Select(endpoint => "/" + endpoint.RoutePattern.RawText!.TrimStart('/')).ToArray();

        markedPatterns.Should().Contain(ReadOnlyPostRoutes);
        markedPatterns.Count(pattern => pattern.EndsWith("/ImageServer/query", StringComparison.Ordinal))
            .Should().Be(2, "both image catalog POST queries (by id and by service name) are marked");
        marked.Should().OnlyContain(endpoint =>
            endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.SequenceEqual(new[] { HttpMethods.Post }),
            "the marker only relaxes POST");
        markedPatterns.Should().NotContain(pattern => pattern.Contains("admin", StringComparison.OrdinalIgnoreCase));
    }

    private static HttpMetadataGraphFreshnessRequirement Requirement(HttpContext? context)
        => new(new HttpContextAccessor { HttpContext = context });

    private static DefaultHttpContext Request(string method, string path, EndpointMetadataCollection? metadata = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, metadata ?? EndpointMetadataCollection.Empty, "test"));
        return context;
    }
}
