// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Infrastructure.Middleware;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Startup;

// Limits enforcement reads what each endpoint declares, so a route that streams or downloads a
// file must say so in its metadata or its traffic is cut off.
public sealed class RequestLimitDeclarationTests : IDisposable
{
    private static readonly string[] StreamRoutes =
    [
        "GET /api/v{version:apiVersion}/admin/operations/streaming/alerts",
        "GET /api/v{version:apiVersion}/streaming/features",
        "GET /api/v{version:apiVersion}/streaming/jobs",
        "GET /api/v{version:apiVersion}/streaming/layers",
        "GET /mcp",
        "GET /sta/v1.1/ObservationsStream",
        "POST /geospatial.v1.FeatureService/QueryFeaturesStream",
        "POST /grpc.health.v1.Health/Watch",
        "POST /v1/spec/apply",
    ];

    private static readonly string[] DownloadRoutes =
    [
        "GET /api/geoprocessing/jobs/{jobId}/artifacts/{artifactIndex:int}/content",
        "GET /api/geoprocessing/jobs/{jobId}/attempts/{attempt:int}/weights/{artifactId}",
        "GET /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}",
        "GET /api/v1/attachments/downloads/{token}",
        "GET /api/v1/exports/{exportId}/{version}/{fileName}",
        "GET /api/v1/rasters/cog/{*artifactId}",
        "GET /api/v1/tiles/pmtiles/{*artifactId}",
        "GET /rest/services/{serviceId}/FeatureServer/{layerId:int}/{featureId:long}/attachments/{attachmentId:long}",
        "GET /ogc/processes/jobs/{jobId}/results",
        "GET /temp/{fileId}",
    ];

    private static readonly string[] FileContentTypes =
    [
        "application/geopackage", "application/gzip", "application/octet-stream", "application/vnd.apache.parquet",
        "application/vnd.pmtiles", "application/zip", "text/csv",
    ];

    // One page of features or one scene node, so the request timeout still applies whatever the format.
    private static readonly string[] BoundedResponsePatterns =
        ["/FeatureServer/{layerId:int}/query", "/collections/{collectionId}/items", "/SceneServer/layers/"];

    private readonly TestWebApplicationFactory _host = new();

    public void Dispose() => _host.Dispose();

    [UnitTest]
    public void StreamRoutes_AreDeclaredLongLived()
    {
        var routes = Routes();

        routes.Select(route => route.Name).Should().Contain(StreamRoutes);
        var undeclared = routes.Where(route => StreamRoutes.Contains(route.Name) || Streams(route.Endpoint))
            .Where(route => !HeadRequestSupport.IsLongLivedStreamEndpoint(route.Endpoint))
            .Select(route => route.Name);
        string.Join('\n', undeclared)
            .Should().BeEmpty("a stream that is not declared long-lived is cancelled by the request timeout");
    }

    [UnitTest]
    public void DownloadRoutes_AreDeclaredStreamedDownloads()
    {
        var routes = Routes();

        routes.Select(route => route.Name).Should().Contain(DownloadRoutes);
        var undeclared = routes.Where(route => DownloadRoutes.Contains(route.Name) || ProducesFile(route))
            .Where(route => route.Endpoint.Metadata.GetMetadata<StreamedDownloadEndpointMetadata>() is null)
            .Select(route => route.Name);
        string.Join('\n', undeclared)
            .Should().BeEmpty("a download that is not declared is cut off by the request timeout");
    }

    private static bool Streams(Endpoint endpoint)
        => endpoint.Metadata.GetMetadata<WebSocketEndpointMetadata>() is not null
           || endpoint.Metadata.GetMetadata<GrpcMethodMetadata>()?.Method.Type
               is MethodType.ServerStreaming or MethodType.DuplexStreaming
           || ProducedContentTypes(endpoint).Contains("text/event-stream");

    private static bool ProducesFile(Route route)
        => route.Name.StartsWith("GET ", StringComparison.Ordinal)
           && !BoundedResponsePatterns.Any(part => route.Pattern.Contains(part, StringComparison.Ordinal))
           && ProducedContentTypes(route.Endpoint).Intersect(FileContentTypes).Any();

    private static IEnumerable<string> ProducedContentTypes(Endpoint endpoint)
        => endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().SelectMany(produces => produces.ContentTypes);

    private Route[] Routes()
    {
        using var _ = _host.CreateClient();
        return _host.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .SelectMany(endpoint =>
            {
                var pattern = "/" + endpoint.RoutePattern.RawText!.TrimStart('/');
                return (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                    .Select(method => new Route(method + " " + pattern, pattern, endpoint));
            })
            .ToArray();
    }

    private sealed record Route(string Name, string Pattern, RouteEndpoint Endpoint);
}
