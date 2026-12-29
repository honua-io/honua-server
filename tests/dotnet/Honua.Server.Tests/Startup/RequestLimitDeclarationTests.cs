// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Caching;
using Honua.Infrastructure.Middleware;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Startup;

// Limits enforcement reads what each endpoint declares, so a route that streams, downloads a file or
// takes a large write must say so in its metadata or its traffic is cut off.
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
        "GET /scenes/{sceneId}/copc",
        "GET /scenes/{sceneId}/{*assetPath}",
        "GET /temp/{fileId}",
    ];

    private static readonly string[] LargeWriteRoutes =
    [
        "POST /geospatial.v1.FeatureService/ApplyEdits",
        "POST /geospatial.v1.FeatureService/ApplyServiceEdits",
        "POST /geospatial.v1.FeatureService/UploadAttachment",
        "POST /geospatial.v1.FeatureService/UploadAttachmentChunk",
        "POST /geospatial.v1.ProcessService/ExecutePlan",
        "POST /geospatial.v1.ProcessService/SubmitJob",
        "POST /mcp",
        "POST /rest/services/{serviceId}/FeatureServer/append",
        "POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica",
        "POST /rest/services/{serviceId}/FeatureServer/{layerId:int}/append",
        "POST /rest/services/{serviceId}/FeatureServer/{layerId:int}/applyEdits",
        "POST /wfs",
    ];

    // Routes whose requests fit the read-only ceiling: sign-in, computation parameters and small commands.
    private static readonly string[] ReviewedSmallBodyRoutes =
    [
        "POST /api/geoprocessing/jobs/{jobId}/attempts/{attempt}/capability",
        "POST /api/v{version:apiVersion}/admin/auth/bearer",
        "POST /api/v{version:apiVersion}/admin/auth/logout",
        "POST /api/v{version:apiVersion}/admin/auth/password-token",
        "POST /api/v{version:apiVersion}/admin/auth/providers/{providerKey}/authorize-url",
        "POST /api/v{version:apiVersion}/admin/auth/providers/{providerKey}/token",
        "POST /api/v{version:apiVersion}/console/share/embed/{token}/redeem",
        "POST /api/v{version:apiVersion}/embed/analytics",
        "POST /api/v{version:apiVersion}/routing/route",
        "POST /api/v{version:apiVersion}/routing/travel-time-areas",
        "POST /csp-violation-report",
        "POST /elevation/{datasetId}/line-of-sight",
        "POST /elevation/{datasetId}/slice",
        "POST /elevation/{datasetId}/sun-shadow",
        "POST /elevation/{datasetId}/viewshed",
        "POST /geospatial.v1.ElevationService/GetElevation",
        "POST /geospatial.v1.ElevationService/GetElevationProfile",
        "POST /geospatial.v1.ProcessService/CancelJob",
        "POST /geospatial.v1.ProcessService/GetJob",
        "POST /geospatial.v1.ProcessService/GetJobResult",
        "POST /geospatial.v1.SceneService/GetScene",
        "POST /geospatial.v1.SceneService/ListScenes",
        "POST /geospatial.v1.SceneService/ResolveScene",
        "POST /geospatial.v1.TileService/GetTile",
        "POST /geospatial.v1.TileService/StreamTiles",
        "POST /grpc.health.v1.Health/Check",
        "POST /grpc.health.v1.Health/Watch",
        "POST /oauth/token",
        "POST /ogc/features/collections/{collectionId}/aggregate",
        "POST /ogc/features/collections/{collectionId}/buffer-aggregate",
        "POST /ogc/features/collections/{collectionId}/clusters",
        "POST /ogc/features/collections/{collectionId}/density",
        "POST /ogc/features/collections/{collectionId}/spatial-join",
        "POST /ogc/features/query",
        "POST /rest/services/{id:int}/ImageServer/jobs/{jobId}/cancel",
        "POST /rest/services/{serviceId:regex(^(?!\\d+$).+$)}/ImageServer/jobs/{jobId}/cancel",
        "POST /rest/services/{serviceId}/FeatureServer/createReplica",
        "POST /rest/services/{serviceId}/FeatureServer/extractChanges",
        "POST /rest/services/{serviceId}/FeatureServer/sharedTemplates/add",
        "POST /rest/services/{serviceId}/FeatureServer/sharedTemplates/delete",
        "POST /rest/services/{serviceId}/FeatureServer/sharedTemplates/update",
        "POST /rest/services/{serviceId}/FeatureServer/unRegisterReplica",
        "POST /rest/services/{serviceId}/FeatureServer/{layerId:int}/metadata/update",
        "POST /rest/services/{serviceId}/FeatureServer/{layerId:int}/queryBufferAggregate",
        "POST /rest/services/{serviceId}/FeatureServer/{layerId:int}/queryClusters",
        "POST /rest/services/{serviceId}/FeatureServer/{layerId:int}/queryDensity",
        "POST /rest/services/{serviceId}/FeatureServer/{layerId:int}/spatialJoin",
        "POST /rest/services/{serviceId}/MapServer/jobs/{jobId}/cancel",
        "POST /rest/services/{serviceId}/NAServer/ClosestFacility/solveClosestFacility",
        "POST /rest/services/{serviceId}/NAServer/LocationAllocation/solveLocationAllocation",
        "POST /rest/services/{serviceId}/NAServer/ODCostMatrix/solveODCostMatrix",
        "POST /rest/services/{serviceId}/VersionManagementServer/create",
        "POST /rest/services/{serviceId}/VersionManagementServer/delete",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/alter",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/delete",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/differences",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/purgeLock",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/resolveConflicts",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/restoreRows",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/startEditing",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/startReading",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/stopEditing",
        "POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/stopReading",
        "POST /saml/acs",
        "POST /saml/slo",
        "POST /scenes/{sceneId}/access-envelope",
        "POST /services/Utilities/PrintingTools/GPServer",
        "POST /services/{serviceId}/GPServer",
        "POST /services/{serviceId}/ImageServer",
        "POST /sharing/rest/community/createGroup",
        "POST /sharing/rest/community/groups/{groupId}/addUsers",
        "POST /sharing/rest/community/groups/{groupId}/delete",
        "POST /sharing/rest/community/groups/{groupId}/removeUsers",
        "POST /sharing/rest/content/items/{itemId}/share",
        "POST /sharing/rest/content/items/{itemId}/unshare",
        "POST /sharing/rest/oauth2/revoke",
        "POST /sharing/rest/oauth2/token",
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

    [UnitTest]
    public async Task LargeWriteRoutes_AcceptMoreThanTheReadOnlyCeiling()
    {
        var routes = Routes();
        routes.Select(route => route.Name).Should().Contain(LargeWriteRoutes);

        var capped = new List<string>();
        foreach (var route in routes.Where(route => LargeWriteRoutes.Contains(route.Name)))
        {
            if (await ResolveCeilingAsync(route) <= new LimitsOptions().Query.MaxReadOnlyPayloadSize)
            {
                capped.Add(route.Name);
            }
        }

        capped.Should().BeEmpty();
    }

    [UnitTest]
    public async Task CustomCodeArtifactUpload_AcceptsItsDocumentedArtifactSize()
    {
        var upload = Routes().Single(route =>
            route.Name == "PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}");

        (await ResolveCeilingAsync(upload)).Should().Be(64L * 1024 * 1024);
    }

    [UnitTest]
    public async Task WriteRoutes_OnTheReadOnlyCeiling_AreReviewed()
    {
        var routes = Routes();
        var readPatterns = routes
            .Where(route => route.Name.StartsWith("GET ", StringComparison.Ordinal))
            .Select(route => route.Pattern)
            .ToHashSet(StringComparer.Ordinal);

        var capped = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var route in routes.Where(route => AcceptsWriteBody(route) && !readPatterns.Contains(route.Pattern)))
        {
            if (await ResolveCeilingAsync(route) <= new LimitsOptions().Query.MaxReadOnlyPayloadSize)
            {
                capped.Add(route.Name);
            }
        }

        capped.Should().BeEquivalentTo(
            ReviewedSmallBodyRoutes,
            "a write route without edit or upload metadata is limited to the read-only ceiling, so it must be "
            + "declared or reviewed as a small request. Currently limited:\n{0}",
            string.Join('\n', capped));
    }

    private static bool AcceptsWriteBody(Route route)
        => (route.Name.StartsWith("POST ", StringComparison.Ordinal)
            || route.Name.StartsWith("PUT ", StringComparison.Ordinal)
            || route.Name.StartsWith("PATCH ", StringComparison.Ordinal))
           && route.Endpoint.Metadata.GetMetadata<ReadOnlyRequestMetadata>() is null;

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

    private static async Task<long?> ResolveCeilingAsync(Route route)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = route.Name[..route.Name.IndexOf(' ', StringComparison.Ordinal)];
        context.Request.Path = route.Pattern;
        context.SetEndpoint(route.Endpoint);
        var bodyLimit = new BodyLimitFeature();
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(bodyLimit);
        var middleware = new LimitsEnforcementMiddleware(
            _ => Task.CompletedTask,
            NullLogger<LimitsEnforcementMiddleware>.Instance,
            Options.Create(new LimitsOptions()));

        await middleware.InvokeAsync(context);

        return bodyLimit.MaxRequestBodySize;
    }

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

    private sealed class BodyLimitFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;

        public long? MaxRequestBodySize { get; set; }
    }
}
