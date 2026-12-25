// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Honua.Protocols.Ogc.Api.Processes;
using Honua.TestKit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Honua.Server.Tests.Features.API;

public sealed class EndpointResponseMetadataTests : IDisposable
{
    private static readonly Regex RouteConstraintRegex =
        new(@"\{([^{}:]+):[^{}]+\}", RegexOptions.Compiled);

    private readonly TestWebApplicationFactory _factory = new();

    [Fact]
    [Trait("Category", "Architecture")]
    public void PortalUriDiscovery_IsTenantIndependentLikeSharingInfo()
    {
        using var _ = _factory.CreateClient();
        var endpoints = _factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToArray();

        foreach (var path in new[] { "/arcgisuris.xml", "/sharing/rest/info" })
        {
            var endpoint = endpoints.Single(endpoint => endpoint.RoutePattern.RawText == path);
            endpoint.Metadata.GetMetadata<TenantIndependentControlPlaneMetadata>().Should().NotBeNull(
                "deployment-wide discovery must accept authenticated callers without a tenant claim");
        }
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void ODataBatchEndpoint_AdvertisesJsonAndMultipartResponses()
    {
        using var _ = _factory.CreateClient();

        var contentTypes = GetSuccessContentTypes("POST", "/odata/$batch");

        contentTypes.Should().Contain("application/json");
        contentTypes.Should().Contain("multipart/mixed");
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void FeatureServerQueryEndpoints_AdvertiseAllSupportedFormats()
    {
        using var _ = _factory.CreateClient();

        var layerQueryContentTypes = new[]
        {
            "application/json",
            "application/geo+json",
            "application/x-protobuf",
            "application/vnd.flatgeobuf",
            "application/geobuf",
            "application/vnd.apache.parquet",
            "application/vnd.apache.arrow.stream"
        };

        foreach (var (method, path) in new[]
                 {
                     ("GET", "/rest/services/{serviceId}/FeatureServer/{layerId}/query"),
                     ("POST", "/rest/services/{serviceId}/FeatureServer/{layerId}/query")
                 })
        {
            var contentTypes = GetSuccessContentTypes(method, path);
            contentTypes.Should().Contain(layerQueryContentTypes, $"{method} {path} must advertise every runtime-supported response format");
        }

        var serviceQueryContentTypes = GetSuccessContentTypes("GET", "/rest/services/{serviceId}/FeatureServer/query");
        serviceQueryContentTypes.Should().Contain("application/json",
            "GET /rest/services/{serviceId}/FeatureServer/query returns a multi-layer service response that is currently JSON-only");
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void FeatureServerEditAndReplicationEndpoints_AdvertiseJsonResponsesAndErrorStatuses()
    {
        using var _ = _factory.CreateClient();

        foreach (var (method, path, expectedType) in new[]
                 {
                     ("POST", "/rest/services/{serviceId}/FeatureServer/applyEdits", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.ServiceLayerEditResult[])),
                     ("POST", "/rest/services/{serviceId}/FeatureServer/{layerId}/addFeatures", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.ApplyEditsResponse)),
                     ("POST", "/rest/services/{serviceId}/FeatureServer/{layerId}/updateFeatures", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.ApplyEditsResponse)),
                     ("POST", "/rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.ApplyEditsResponse)),
                     ("GET", "/rest/services/{serviceId}/FeatureServer/replicas", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.ReplicaSummary[])),
                     ("GET", "/rest/services/{serviceId}/FeatureServer/replicas/{replicaId}", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.ReplicaInfoResponse)),
                     ("GET", "/rest/services/{serviceId}/FeatureServer/replicas/{replicaId}/conflicts/{conflictId}", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.ReplicaConflictReceiptResponse)),
                     ("POST", "/rest/services/{serviceId}/FeatureServer/createReplica", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.CreateReplicaResponse)),
                     ("POST", "/rest/services/{serviceId}/FeatureServer/extractChanges", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.ExtractChangesResponse)),
                     ("POST", "/rest/services/{serviceId}/FeatureServer/synchronizeReplica", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.SynchronizeReplicaResponse)),
                     ("POST", "/rest/services/{serviceId}/FeatureServer/unRegisterReplica", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.SuccessResponse)),
                     ("POST", "/rest/services/{serviceId}/FeatureServer/append", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.AppendResponse)),
                     ("POST", "/rest/services/{serviceId}/FeatureServer/{layerId}/append", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.AppendResponse)),
                     ("POST", "/rest/services/{serviceId}/FeatureServer/{layerId}/calculate", typeof(Honua.Protocols.GeoServices.FeatureServer.Models.CalculateResponse))
                 })
        {
            var successMetadata = GetResponseMetadata(method, path, StatusCodes.Status200OK);
            successMetadata.Should().ContainSingle(metadata => metadata.Type == expectedType);
            successMetadata.SelectMany(metadata => metadata.ContentTypes)
                .Should().Contain("application/json", $"{method} {path} must advertise JSON responses");

            GetResponseMetadata(method, path, StatusCodes.Status400BadRequest).Should().NotBeEmpty();
            GetResponseMetadata(method, path, StatusCodes.Status404NotFound).Should().NotBeEmpty();
        }

        GetResponseMetadata("POST", "/rest/services/{serviceId}/FeatureServer/createReplica", StatusCodes.Status503ServiceUnavailable)
            .Should().NotBeEmpty();
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void ImageServerExportImageEndpoints_DeclareNoOutputCachePolicy()
    {
        using var _ = _factory.CreateClient();

        // ExportImage answers provider faults with an HTTP 200 error
        // envelope and is keyed by an ad hoc bbox, so it must stay outside the output cache;
        // with no named policy only the base policy applies, and that never stores a route.
        var exportImageEndpoints = _factory.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => (endpoint.RoutePattern.RawText ?? string.Empty)
                .EndsWith("/ImageServer/exportImage", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        exportImageEndpoints.Should().NotBeEmpty();
        foreach (var endpoint in exportImageEndpoints)
        {
            endpoint.Metadata.GetMetadata<OutputCacheAttribute>().Should().BeNull(
                $"{endpoint.RoutePattern.RawText} must not opt into a named output-cache policy");
            endpoint.Metadata.GetMetadata<IOutputCachePolicy>().Should().BeNull(
                $"{endpoint.RoutePattern.RawText} must not declare an inline output-cache policy");
        }
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void OgcProcessExecute_AdvertisesDismissedAndConflictResponses()
    {
        using var _ = _factory.CreateClient();

        const string path = "/ogc/processes/processes/{processId}/execution";
        var processCatalog = _factory.Services.GetRequiredService<IProcessCatalog>();
        var synchronousProcesses = processCatalog.ListProcesses()
            .Where(ProcessExecutionEligibility.IsJobCallable)
            .Where(process => process.SupportedExecutionModes.HasFlag(ProcessExecutionModes.Sync))
            .OrderBy(process => process.ProcessId, StringComparer.Ordinal)
            .ToArray();

        synchronousProcesses
            .Select(process => $"{process.ProcessId}:{string.Join(',', process.OutputArtifactKinds)}")
            .Should().Equal(
            [
                // conversion.geometry-format is an executable sync/async job;
                // it publishes a Scalar GeometryFormatResult document, so it joins the
                // reachable raw-output set without adding a new media type.
                "conversion.geometry-format:Scalar",
                "geometry.area:Scalar",
                "geometry.buffer:FeatureLayer",
                "geometry.centroid:FeatureLayer",
                "geometry.clip:FeatureLayer",
                "geometry.convex-hull:FeatureLayer",
                "geometry.difference:FeatureLayer",
                "geometry.dissolve:FeatureLayer",
                "geometry.intersect:FeatureLayer",
                "geometry.length:Scalar",
                "geometry.make-valid:FeatureLayer",
                "geometry.project:FeatureLayer",
                "geometry.simplify:FeatureLayer",
                "geometry.snap:FeatureLayer",
                "geometry.union:FeatureLayer"
            ], "the catalog-owned synchronous execution policy determines reachable raw outputs");

        var reachableRawContentTypes = synchronousProcesses
            .SelectMany(process => process.OutputArtifactKinds)
            .Select(ProcessEndpoints.GetDefaultOutputContentMediaType)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        reachableRawContentTypes.Should().BeEquivalentTo(["application/json", "application/geo+json"]);

        var expectedSuccessContentTypes = new HashSet<string>(reachableRawContentTypes, StringComparer.OrdinalIgnoreCase)
        {
            "application/json"
        };
        GetSuccessContentTypes("POST", path).Should().BeEquivalentTo(expectedSuccessContentTypes,
            "execute metadata must advertise document mode and only reachable raw representations");

        var environment = _factory.Services.GetRequiredService<IHostEnvironment>();
        using var openApi = JsonDocument.Parse(File.ReadAllText(Path.Join(
            environment.ContentRootPath,
            "ogc-processes-openapi.json")));
        var staticSuccessContentTypes = openApi.RootElement
            .GetProperty("paths")
            .GetProperty(path)
            .GetProperty("post")
            .GetProperty("responses")
            .GetProperty("200")
            .GetProperty("content")
            .EnumerateObject()
            .Select(property => property.Name);
        staticSuccessContentTypes.Should().BeEquivalentTo(expectedSuccessContentTypes,
            "the static OpenAPI success map must match reachable endpoint metadata");

        GetResponseMetadata("POST", path, StatusCodes.Status409Conflict).Should().NotBeEmpty();
        GetResponseMetadata("POST", path, StatusCodes.Status410Gone).Should().NotBeEmpty();
        GetResponseMetadata("POST", path, StatusCodes.Status413PayloadTooLarge).Should().NotBeEmpty();
        GetResponseMetadata("POST", path, StatusCodes.Status499ClientClosedRequest).Should().NotBeEmpty();
    }

    [Theory]
    [Trait("Category", "Architecture")]
    [InlineData("/rest/services/{serviceId}/FeatureServer/applyEdits")]
    [InlineData("/rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [InlineData("/rest/services/{serviceId}/FeatureServer/{layerId}/addFeatures")]
    [InlineData("/rest/services/{serviceId}/FeatureServer/{layerId}/updateFeatures")]
    [InlineData("/rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    [InlineData("/geospatial.v1.FeatureService/ApplyEdits")]
    [InlineData("/geospatial.v1.FeatureService/ApplyServiceEdits")]
    [InlineData("/geospatial.v1.ProcessService/SubmitJob")]
    public void EditEndpoints_LeaveAuthorizationOfTheBodyToTheHandler(string path)
    {
        using var _ = _factory.CreateClient();

        FindEndpoint("POST", path).Metadata.GetMetadata<HandlerAuthorizedEndpointMetadata>().Should().NotBeNull();
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void ODataEndpoints_PreserveAuthAndDeclaredResponseMetadata()
    {
        using var _ = _factory.CreateClient();

        foreach (var (method, path) in new[]
                 {
                     ("POST", "/odata/Features"),
                     ("POST", "/odata/Layers({layerId})/Features"),
                     ("PATCH", "/odata/Features(LayerId={layerId},ObjectId={objectId})"),
                     ("PATCH", "/odata/Layers({layerId})/Features({objectId})"),
                     ("PATCH", "/odata/Features({layerId},{objectId})"),
                     ("PUT", "/odata/Features(LayerId={layerId},ObjectId={objectId})"),
                     ("PUT", "/odata/Layers({layerId})/Features({objectId})"),
                     ("PUT", "/odata/Features({layerId},{objectId})"),
                     ("POST", "/odata/$batch")
                 })
        {
            var endpoint = FindEndpoint(method, path);
            endpoint.Metadata.GetMetadata<IAllowAnonymous>().Should().NotBeNull($"{method} {path} must keep AllowAnonymous");
            endpoint.Metadata.GetMetadata<HandlerAuthorizedEndpointMetadata>().Should().NotBeNull(
                $"{method} {path} must keep HandlerAuthorizedEndpointMetadata");
        }

        AssertProducesStatuses("GET", "/odata/$metadata", [403, 404, 406]);
        AssertProducesStatuses("POST", "/odata/Features", [201, 400, 401, 403, 404, 409, 415]);
        AssertProducesStatuses("PATCH", "/odata/Features(LayerId={layerId},ObjectId={objectId})", [200, 400, 401, 403, 404, 409, 412, 415, 423]);
        AssertProducesStatuses("PUT", "/odata/Features(LayerId={layerId},ObjectId={objectId})", [200, 400, 401, 403, 404, 409, 412, 415, 423]);
        AssertProducesStatuses("DELETE", "/odata/Features(LayerId={layerId},ObjectId={objectId})", [204, 401, 403, 404, 412, 423]);
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void OgcCoveragesEdrAndRecordsEndpoints_AdvertiseDeclaredErrorStatuses()
    {
        using var _ = _factory.CreateClient();

        foreach (var path in new[]
                 {
                     "/ogc/coverages",
                     "/ogc/coverages/conformance",
                     "/ogc/coverages/api",
                     "/ogc/coverages/openapi.json",
                     "/ogc/coverages/collections",
                     "/ogc/coverages/collections/{collectionId}",
                     "/ogc/coverages/collections/{collectionId}/schema",
                     "/ogc/coverages/collections/{collectionId}/coverage",
                     "/edr",
                     "/edr/conformance",
                     "/edr/openapi.json",
                     "/edr/collections",
                     "/edr/collections/{collectionId}",
                     "/edr/collections/{collectionId}/position",
                     "/edr/collections/{collectionId}/cube",
                     "/ogc/records/collections/{collectionId}/items/{recordId}"
                 })
        {
            AssertProducesStatuses("GET", path, [400, 406]);
        }
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void OgcTilesEndpoints_AdvertiseDeclaredResponseStatuses()
    {
        using var _ = _factory.CreateClient();

        foreach (var path in new[]
                 {
                     "/ogc/tiles",
                     "/ogc/tiles/conformance",
                     "/ogc/tiles/openapi.json",
                     "/ogc/tiles/tileMatrixSets",
                     "/ogc/tiles/tileMatrixSets/{tileMatrixSetId}",
                     "/ogc/tiles/collections",
                     "/ogc/tiles/collections/{collectionId}",
                     "/ogc/tiles/tiles",
                     "/ogc/tiles/tiles/{tileMatrixSetId}",
                     "/ogc/tiles/collections/{collectionId}/tiles",
                     "/ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}"
                 })
        {
            AssertProducesStatuses("GET", path, [400, 406]);
        }

        foreach (var tilePath in new[]
                 {
                     "/ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}",
                     "/ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}"
                 })
        {
            AssertProducesStatuses("GET", tilePath, [200, 204, 400, 401, 403, 404, 406]);
        }
    }

    [Fact]
    [Trait("Category", "Architecture")]
    public void StacEndpoints_AdvertiseDeclaredResponseStatuses()
    {
        using var _ = _factory.CreateClient();

        AssertProducesStatuses("GET", "/stac/collections", [400, 404]);
        AssertProducesStatuses("GET", "/stac/collections/{collectionId}", [400, 401, 403, 404, 409]);
        AssertProducesStatuses("GET", "/stac/queryables", [400, 404]);
        AssertProducesStatuses("GET", "/stac/collections/{collectionId}/queryables", [400, 401, 403, 404, 409]);
        AssertProducesStatuses("GET", "/stac/collections/{collectionId}/items", [400, 401, 403, 404]);
        AssertProducesStatuses("GET", "/stac/collections/{collectionId}/items/{itemId}", [401, 403, 404, 409]);
        AssertProducesStatuses("GET", "/stac/search", [400, 403, 409]);
        AssertProducesStatuses("POST", "/stac/search", [400, 403, 409]);
    }

    public void Dispose()
    {
        _factory.Dispose();
    }

    private HashSet<string> GetSuccessContentTypes(string method, string path)
        => GetResponseMetadata(method, path, StatusCodes.Status200OK)
            .SelectMany(metadata => metadata.ContentTypes)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private void AssertProducesStatuses(string method, string path, int[] expectedStatuses)
    {
        var advertised = FindEndpoint(method, path).Metadata
            .OfType<IProducesResponseTypeMetadata>()
            .Select(metadata => metadata.StatusCode)
            .ToHashSet();

        foreach (var status in expectedStatuses)
        {
            advertised.Should().Contain(status, $"{method} {path} must advertise HTTP {status}");
        }
    }

    private IProducesResponseTypeMetadata[] GetResponseMetadata(string method, string path, int statusCode)
        => FindEndpoint(method, path).Metadata
            .OfType<IProducesResponseTypeMetadata>()
            .Where(metadata => metadata.StatusCode == statusCode)
            .ToArray();

    private RouteEndpoint FindEndpoint(string method, string path)
    {
        var matches = _factory.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint =>
            {
                var httpMethods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
                return httpMethods != null
                    && httpMethods.Contains(method, StringComparer.OrdinalIgnoreCase)
                    && string.Equals(NormalizePath(endpoint.RoutePattern.RawText ?? string.Empty), path, StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();

        matches.Should().ContainSingle($"expected unique endpoint {method} {path}");
        return matches[0];
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        var normalized = RouteConstraintRegex.Replace(path, "{$1}");
        return normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
    }
}
