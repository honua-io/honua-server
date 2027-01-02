// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Middleware;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Infrastructure.Middleware;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class RequestTelemetryClassifierTests
{
    [Theory]
    [InlineData("/rest/services/test/FeatureServer", HonuaTelemetry.Protocols.FeatureServer)]
    [InlineData("/rest/services/test/MapServer", HonuaTelemetry.Protocols.MapServer)]
    [InlineData("/rest/services/test/MapServer/WMS", HonuaTelemetry.Protocols.OgcMaps)]
    [InlineData("/rest/services/test/MapServer/WMTS", HonuaTelemetry.Protocols.OgcTiles)]
    [InlineData("/rest/services/test/ImageServer", HonuaTelemetry.Protocols.ImageServer)]
    [InlineData("/rest/services/Utilities/Geometry/GeometryServer", HonuaTelemetry.Protocols.GeometryService)]
    [InlineData("/rest/services/Routing/NAServer/Route/solve", HonuaTelemetry.Protocols.NAServer)]
    [InlineData("/rest/services/TestService/GPServer", HonuaTelemetry.Protocols.GPServer)]
    [InlineData("/rest/services/Utilities/PrintingTools/GPServer/Export Web Map Task", HonuaTelemetry.Protocols.PrintingTools)]
    [InlineData("/ogc/features", HonuaTelemetry.Protocols.OgcFeatures)]
    [InlineData("/ogc/maps", HonuaTelemetry.Protocols.OgcMaps)]
    [InlineData("/ogc/coverages", HonuaTelemetry.Protocols.OgcCoverages)]
    [InlineData("/ogc/tiles", HonuaTelemetry.Protocols.OgcTiles)]
    [InlineData("/ogc/processes", HonuaTelemetry.Protocols.OgcProcesses)]
    [InlineData("/ogc/records", HonuaTelemetry.Protocols.OgcRecords)]
    [InlineData("/ogc/geovolumes/collections", HonuaTelemetry.Protocols.OgcGeoVolumes)]
    [InlineData("/ogc/services/test/wms", HonuaTelemetry.Protocols.OgcMaps)]
    [InlineData("/wfs", HonuaTelemetry.Protocols.Wfs20)]
    [InlineData("/ogc/services/test/wcs", HonuaTelemetry.Protocols.Wcs20)]
    [InlineData("/ogc/wcs/test", HonuaTelemetry.Protocols.Wcs20)]
    [InlineData("/rest/services/0/ImageServer/WCS", HonuaTelemetry.Protocols.Wcs20)]
    [InlineData("/stac", HonuaTelemetry.Protocols.Stac)]
    [InlineData("/stac/search", HonuaTelemetry.Protocols.Stac)]
    [InlineData("/terrain/0/tile.json", HonuaTelemetry.Protocols.Terrain)]
    [InlineData("/terrain/0/0/0/0.png", HonuaTelemetry.Protocols.Terrain)]
    [InlineData("/terrain/0/layer.json", HonuaTelemetry.Protocols.Terrain)]
    [InlineData("/terrain/0/0/0/0.terrain", HonuaTelemetry.Protocols.Terrain)]
    [InlineData("/scenes/nvidia-construction/tileset.json", "Scene-3DTiles")]
    [InlineData("/scenes/nvidia-construction/tiles/structure.b3dm", "Scene-3DTiles")]
    [InlineData("/scenes/nvidia-construction/exports/openusd/stage.usda", "openusd")]
    [InlineData("/api/v1/tiles/pmtiles/world/42/WebMercatorQuad.pmtiles", HonuaTelemetry.Protocols.PMTiles)]
    [InlineData("/api/v1/tiles/pmtiles/abcdef", HonuaTelemetry.Protocols.PMTiles)]
    [InlineData("/api/v1/routing", HonuaTelemetry.Protocols.NAServer)]
    [InlineData("/api/v1/routing/route", HonuaTelemetry.Protocols.NAServer)]
    [InlineData("/api/v1/routing/travel-time-areas", HonuaTelemetry.Protocols.NAServer)]
    [InlineData("/sta/v1.1/Things", HonuaTelemetry.Protocols.SensorThings)]
    [InlineData("/sta/v1.1/Observations", HonuaTelemetry.Protocols.SensorThings)]
    [InlineData("/edr", HonuaTelemetry.Protocols.OgcEdr)]
    [InlineData("/edr/collections/weather/position", HonuaTelemetry.Protocols.OgcEdr)]
    [InlineData("/edr/collections/weather/cube", HonuaTelemetry.Protocols.OgcEdr)]
    [InlineData("/rest/services/world/GeocodeServer", HonuaTelemetry.Protocols.GeocodeServer)]
    [InlineData("/rest/services/world/GeocodeServer/findAddressCandidates", HonuaTelemetry.Protocols.GeocodeServer)]
    [InlineData("/rest/services/GeocodeServer/reverseGeocode", HonuaTelemetry.Protocols.GeocodeServer)]
    [InlineData("/static/world/0,0,5/600x400.png", HonuaTelemetry.Protocols.StaticMap)]
    [InlineData("/static/world/bbox/-10,-10,10,10/600x400.png", HonuaTelemetry.Protocols.StaticMap)]
    [InlineData("/elevation/dem/value", HonuaTelemetry.Protocols.Elevation)]
    [InlineData("/elevation/dem/viewshed", HonuaTelemetry.Protocols.Elevation)]
    [InlineData("/ogc/wms", HonuaTelemetry.Protocols.OgcMaps)]
    [InlineData("/ogc/wmts", HonuaTelemetry.Protocols.OgcTiles)]
    [InlineData("/ogc/styles", HonuaTelemetry.Protocols.OgcStyles)]
    [InlineData("/ogc/styles/night/metadata", HonuaTelemetry.Protocols.OgcStyles)]
    [InlineData("/rest/services/parcels/VersionManagementServer", HonuaTelemetry.Protocols.VersionManagementServer)]
    [InlineData("/rest/services/parcels/VersionManagementServer/versions/1/reconcile", HonuaTelemetry.Protocols.VersionManagementServer)]
    [InlineData("/rest/services/city/SceneServer", HonuaTelemetry.Protocols.SceneServer)]
    [InlineData("/rest/services/city/SceneServer/layers/0/nodes/1/geometries/0", HonuaTelemetry.Protocols.SceneServer)]
    public void ResolveProtocol_KnownSurface_ReturnsExpectedProtocol(string path, string expectedProtocol)
    {
        RequestTelemetryClassifier.ResolveProtocol(new PathString(path)).Should().Be(expectedProtocol);
    }

    [Theory]
    [InlineData("/wfs2")]
    [InlineData("/wcs2")]
    [InlineData("/ogc/tilesets")]
    [InlineData("/ogc/mapsheet")]
    [InlineData("/ogc/coveragesx")]
    [InlineData("/ogc/processes2")]
    [InlineData("/ogc/records2")]
    [InlineData("/ogc/featuresx")]
    [InlineData("/ogc/wcsx/test")]
    [InlineData("/collectionsx")]
    [InlineData("/odatax")]
    [InlineData("/stacx")]
    [InlineData("/stax")]
    [InlineData("/status")]
    [InlineData("/edrx")]
    [InlineData("/staticx")]
    [InlineData("/elevationx")]
    [InlineData("/api/v1/routingx")]
    [InlineData("/ogc/wmsx")]
    [InlineData("/ogc/wmtsx")]
    [InlineData("/rest/services/world/GeocodeServerx")]
    [InlineData("/ogc/stylesx")]
    [InlineData("/rest/services/world/VersionManagementServerx")]
    [InlineData("/rest/services/world/SceneServerx")]
    public void ResolveProtocol_PrefixWithoutSegmentBoundary_ReturnsNull(string path)
    {
        RequestTelemetryClassifier.ResolveProtocol(new PathString(path)).Should().BeNull();
    }

    [Theory]
    [InlineData("/wfs2")]
    [InlineData("/wcs2")]
    [InlineData("/ogc/tilesets")]
    [InlineData("/ogc/mapsheet")]
    [InlineData("/ogc/coveragesx")]
    [InlineData("/ogc/processes2")]
    [InlineData("/ogc/records2")]
    [InlineData("/ogc/featuresx")]
    [InlineData("/ogc/wcsx/test")]
    [InlineData("/odatax")]
    [InlineData("/stacx")]
    [InlineData("/staticx")]
    [InlineData("/elevationx")]
    [InlineData("/api/v1/routingx")]
    [InlineData("/ogc/wmsx")]
    [InlineData("/ogc/wmtsx")]
    public void ResolveOperation_PrefixWithoutSegmentBoundary_ReturnsNull(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;

        RequestTelemetryClassifier.ResolveOperation(context).Should().BeNull();
    }

    [Theory]
    [InlineData("/rest/services/test/MapServer/export", "export")]
    [InlineData("/rest/services/test/MapServer/identify", "identify")]
    [InlineData("/rest/services/test/ImageServer/exportImage", "exportImage")]
    [InlineData("/rest/services/test/ImageServer/computeStatisticsHistograms", "computeStatisticsHistograms")]
    [InlineData("/rest/services/Utilities/Geometry/GeometryServer/buffer", "buffer")]
    [InlineData("/rest/services/Utilities/Geometry/GeometryServer/areasAndLengths", "areasAndLengths")]
    [InlineData("/rest/services/Utilities/Geometry/GeometryServer/lengths", "lengths")]
    [InlineData("/rest/services/Utilities/Geometry/GeometryServer/densify", "densify")]
    [InlineData("/rest/services/Utilities/Geometry/GeometryServer/trimExtend", "trimExtend")]
    [InlineData("/rest/services/Utilities/Geometry/GeometryServer/fromGeoCoordinateString", "fromGeoCoordinateString")]
    [InlineData("/rest/services/Utilities/Geometry/GeometryServer", "metadata")]
    [InlineData("/rest/services/Routing/NAServer/Route/solve", "solveRoute")]
    [InlineData("/rest/services/Routing/NAServer/ServiceArea/solveServiceArea", "solveServiceArea")]
    [InlineData("/rest/services/Routing/NAServer/ClosestFacility/solveClosestFacility", "solveClosestFacility")]
    [InlineData("/rest/services/TestService/GPServer/geometry.buffer/submitJob", "submitJob")]
    [InlineData("/rest/services/TestService/GPServer/geometry.buffer/jobs/abc123", "jobStatus")]
    [InlineData("/rest/services/TestService/GPServer/geometry.buffer/jobs/abc123/results/outputFeatureLayer", "jobResult")]
    [InlineData("/rest/services/TestService/GPServer/geometry.buffer/jobs/abc123/cancel", "cancelJob")]
    [InlineData("/rest/services/TestService/GPServer/geometry.buffer/execute", "unknown")]
    [InlineData("/rest/services/Utilities/PrintingTools/GPServer/Export Web Map Task/execute", "execute")]
    [InlineData("/rest/services/Utilities/PrintingTools/GPServer/Export Web Map Task/jobs/abc123/results/Output_File", "jobResult")]
    [InlineData("/rest/services/Utilities/PrintingTools/GPServer/Get Layout Templates Info Task/execute", "getLayoutTemplatesInfo")]
    [InlineData("/rest/services/test/FeatureServer/0/calculate", "edit")]
    [InlineData("/rest/services/test/FeatureServer/0/queryClusters", "queryClusters")]
    [InlineData("/rest/services/test/FeatureServer/0/spatialJoin", "spatialJoin")]
    [InlineData("/rest/services/test/FeatureServer/0/queryBufferAggregate", "queryBufferAggregate")]
    [InlineData("/rest/services/test/FeatureServer/0/queryDensity", "queryDensity")]
    [InlineData("/rest/services/test/FeatureServer/queryDomains", "queryDomains")]
    [InlineData("/rest/services/test/FeatureServer/replicas/abc123", "replicaInfo")]
    [InlineData("/rest/services/test/FeatureServer/replicas/abc123/conflicts/conflict-1", "replicaConflictReceipt")]
    [InlineData("/ogc/features/collections/1/clusters", "queryClusters")]
    [InlineData("/ogc/features/collections/1/spatialJoin", "spatialJoin")]
    [InlineData("/ogc/features/collections/1/bufferAggregate", "queryBufferAggregate")]
    [InlineData("/ogc/features/collections/1/density", "queryDensity")]
    [InlineData("/ogc/features/collections/1/spatial-join", "spatialJoin")]
    [InlineData("/ogc/features/collections/1/buffer-aggregate", "queryBufferAggregate")]
    [InlineData("/ogc/features/collections/1/aggregate", "aggregate")]
    [InlineData("/ogc/features/query", "items")]
    [InlineData("/ogc/features/query/", "items")]
    [InlineData("/api/v1/routing", "serviceInfo")]
    [InlineData("/api/v1/routing/route", "solveRoute")]
    [InlineData("/api/v1/routing/travel-time-areas", "solveTravelTimeAreas")]
    [InlineData("/ogc/coverages", "landing")]
    [InlineData("/ogc/coverages/conformance", "conformance")]
    [InlineData("/ogc/coverages/openapi.json", "api")]
    [InlineData("/ogc/coverages/collections", "collections")]
    [InlineData("/ogc/coverages/collections/1", "collection")]
    [InlineData("/ogc/coverages/collections/1/schema", "schema")]
    [InlineData("/ogc/coverages/collections/1/coverage", "coverage")]
    [InlineData("/ogc/processes/processes/honua-geoprocessing/execution", "execute")]
    [InlineData("/ogc/processes/jobs/abc123/results", "jobResults")]
    [InlineData("/stac", "catalog")]
    [InlineData("/stac/collections", "collections")]
    [InlineData("/stac/collections/1", "collection")]
    [InlineData("/stac/collections/1/items", "items")]
    [InlineData("/stac/collections/1/items/abc", "item")]
    [InlineData("/stac/search", "search.get")]
    [InlineData("/terrain/0/tile.json", "terrain.metadata")]
    [InlineData("/terrain/0/0/0/0.png", "terrain.tile")]
    [InlineData("/terrain/0/layer.json", "terrain.metadata")]
    [InlineData("/terrain/0/0/0/0.terrain", "terrain.tile")]
    [InlineData("/scenes/nvidia-construction/tileset.json", "scene.tileset")]
    [InlineData("/scenes/nvidia-construction/access-envelope", "scene.access-envelope")]
    [InlineData("/scenes/nvidia-construction/tiles/structure.b3dm", "scene.asset")]
    [InlineData("/scenes/nvidia-construction/exports/openusd/stage.usda", "scene.openusd.manifest")]
    [InlineData("/ogc/features/collections/roads", "collection")]
    [InlineData("/ogc/features/collections/roads/h3", "queryH3")]
    [InlineData("/ogc/features/collections/roads/agents", "agents")]
    [InlineData("/ogc/features/collections/roads/items/api", "feature")]
    [InlineData("/ogc/features/collections/roads/items/openapi.json", "feature")]
    [InlineData("/ogc/features/collections/roads/items/conformance", "feature")]
    [InlineData("/ogc/features/collections/roads/items/collections", "feature")]
    [InlineData("/ogc/features/collections/roads/items/h3", "feature")]
    [InlineData("/ogc/features/collections/roads/items/agents", "feature")]
    [InlineData("/collections", "collections")]
    [InlineData("/collections/roads", "collection")]
    [InlineData("/collections/roads/agents", "agents")]
    [InlineData("/collections/roads/items", "query")]
    [InlineData("/collections/roads/items/42", "feature")]
    [InlineData("/collections/roads/items/api", "feature")]
    [InlineData("/collections/roads/queryables", "queryables")]
    [InlineData("/ogc/records", "landing")]
    [InlineData("/ogc/records/conformance", "conformance")]
    [InlineData("/ogc/records/openapi.json", "api")]
    [InlineData("/ogc/records/collections", "collections")]
    [InlineData("/ogc/records/collections/catalog", "collection")]
    [InlineData("/ogc/records/collections/catalog/items", "items")]
    [InlineData("/ogc/records/collections/catalog/items/rec-1", "item")]
    [InlineData("/ogc/records/collections/catalog/items/api", "item")]
    [InlineData("/ogc/records/collections/catalog/items/conformance", "item")]
    [InlineData("/ogc/records/collections/catalog/items/collections", "item")]
    [InlineData("/ogc/geovolumes", "landing")]
    [InlineData("/ogc/geovolumes/conformance", "conformance")]
    [InlineData("/ogc/geovolumes/openapi.json", "api")]
    [InlineData("/ogc/geovolumes/collections", "collections")]
    [InlineData("/ogc/geovolumes/collections/city", "collection")]
    [InlineData("/sta/v1.1", "service_document")]
    [InlineData("/sta/v1.1/Things", "query")]
    [InlineData("/edr", "landing")]
    [InlineData("/edr/conformance", "conformance")]
    [InlineData("/edr/openapi.json", "api")]
    [InlineData("/edr/collections", "collections")]
    [InlineData("/edr/collections/weather", "collection")]
    [InlineData("/edr/collections/api", "collection")]
    [InlineData("/edr/collections/weather/position", "position")]
    [InlineData("/edr/collections/weather/cube", "cube")]
    [InlineData("/rest/services/world/GeocodeServer", "metadata")]
    [InlineData("/rest/services/world/GeocodeServer/findAddressCandidates", "findAddressCandidates")]
    [InlineData("/rest/services/world/GeocodeServer/reverseGeocode", "reverseGeocode")]
    [InlineData("/rest/services/world/GeocodeServer/suggest", "suggest")]
    [InlineData("/rest/services/world/GeocodeServer/geocodeAddresses", "geocodeAddresses")]
    [InlineData("/static/world/0,0,5/600x400.png", "render")]
    [InlineData("/static/world/bbox/-10,-10,10,10/600x400.png", "render")]
    [InlineData("/elevation/dem/value", "elevation.value")]
    [InlineData("/elevation/dem/profile", "elevation.profile")]
    [InlineData("/elevation/dem/line-of-sight", "elevation.line-of-sight")]
    [InlineData("/elevation/dem/viewshed", "elevation.viewshed")]
    [InlineData("/elevation/dem/sun-shadow", "elevation.sun-shadow")]
    [InlineData("/elevation/dem/slice", "elevation.slice")]
    [InlineData("/elevation/dem/other", "unknown")]
    [InlineData("/ogc/wms", "wms")]
    [InlineData("/ogc/wmts", "wmts")]
    [InlineData("/ogc/features/schemas/honua-ogcapi-features.xsd", "schema")]
    [InlineData("/sta/v1.1/ObservationsStream", "stream")]
    [InlineData("/ogc/styles", "style.list")]
    [InlineData("/ogc/styles/conformance", "conformance")]
    [InlineData("/ogc/styles/openapi.json", "api")]
    [InlineData("/ogc/styles/night", "style.get")]
    [InlineData("/ogc/styles/night/impact", "style.impact")]
    [InlineData("/ogc/styles/night/metadata", "style.metadata")]
    [InlineData("/rest/services/parcels/VersionManagementServer", "metadata")]
    [InlineData("/rest/services/parcels/VersionManagementServer/versions", "version.versions")]
    [InlineData("/rest/services/parcels/VersionManagementServer/versionInfos", "version.versionInfos")]
    [InlineData("/rest/services/parcels/VersionManagementServer/versions/1", "version.info")]
    [InlineData("/rest/services/parcels/VersionManagementServer/versions/1/inspectConflicts", "version.inspectConflicts")]
    [InlineData("/rest/services/parcels/VersionManagementServer/versions/1/jobs/2", "version.jobStatus")]
    [InlineData("/rest/services/city/SceneServer", "metadata")]
    [InlineData("/rest/services/city/SceneServer/layers/0", "metadata")]
    [InlineData("/rest/services/city/SceneServer/layers/0/nodepages/1", "scene.nodepage")]
    [InlineData("/rest/services/city/SceneServer/layers/0/nodes/1/geometries/0", "scene.geometry")]
    [InlineData("/rest/services/city/SceneServer/layers/0/nodes/1/textures/0", "scene.texture")]
    [InlineData("/rest/services/city/SceneServer/layers/0/nodes/1/attributes/f_0/0", "scene.attribute")]
    public void ResolveOperation_KnownSurface_ReturnsExpectedOperation(string path, string expectedOperation)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be(expectedOperation);
    }

    [Theory]
    [InlineData("POST", "/ogc/styles", "style.create")]
    [InlineData("PUT", "/ogc/styles/night", "style.update")]
    [InlineData("DELETE", "/ogc/styles/night", "style.delete")]
    [InlineData("POST", "/rest/services/parcels/VersionManagementServer/create", "version.create")]
    [InlineData("POST", "/rest/services/parcels/VersionManagementServer/versions/1/reconcile", "version.reconcile")]
    [InlineData("POST", "/rest/services/parcels/VersionManagementServer/versions/1/POST", "version.post")]
    [InlineData("POST", "/rest/services/parcels/VersionManagementServer/versions/1/differences", "version.differences")]
    public void ResolveOperation_WriteMethod_ReturnsExpectedOperation(string method, string path, string expectedOperation)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be(expectedOperation);
    }

    [Fact]
    public void ResolveOperation_PMTilesProxyGet_ReturnsRange()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/v1/tiles/pmtiles/world/42/WebMercatorQuad.pmtiles";

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be("pmtiles.range");
    }

    [Fact]
    public void ResolveOperation_PMTilesProxyHead_ReturnsHead()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Head;
        context.Request.Path = "/api/v1/tiles/pmtiles/world/42/WebMercatorQuad.pmtiles";

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be("pmtiles.head");
    }

    [Fact]
    public void ResolveOperation_StacSearchPost_ReturnsSearchPost()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/stac/search";

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be("search.post");
    }

    [Fact]
    public void ResolveOperation_MapServerWmtsRequest_UsesRequestName()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/rest/services/test/MapServer/WMTS";
        context.Request.QueryString = new QueryString("?SERVICE=WMTS&REQUEST=GetCapabilities");

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be("wmts.getcapabilities");
    }

    [Fact]
    public void ResolveOperation_OgcServiceWmsRequest_UsesRequestName()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/ogc/services/test/wms";
        context.Request.QueryString = new QueryString("?SERVICE=WMS&REQUEST=GetMap");

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be("wms.getmap");
    }

    [Fact]
    public void ResolveOperation_WfsRequest_UsesRequestName()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/wfs";
        context.Request.QueryString = new QueryString("?service=WFS&request=GetFeature");

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be("wfs.getfeature");
    }

    [Fact]
    public void ResolveOperation_WcsRequest_UsesRequestName()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/rest/services/0/ImageServer/WCS";
        context.Request.QueryString = new QueryString("?service=WCS&request=GetCoverage");

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be("wcs.getcoverage");
    }

    [UnitTheory]
    [InlineData("/wfs", "wfs")]
    [InlineData("/ogc/services/test/wms", "wms")]
    [InlineData("/rest/services/test/MapServer/WMTS", "wmts")]
    [InlineData("/rest/services/0/ImageServer/WCS", "wcs")]
    public void SRV_INF_018_UnknownRequestValue_HasBoundedOperationLabel(string path, string prefix)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString("?REQUEST=callerControlledValue");

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be(prefix + ".unsupported");
    }

    [Theory]
    [InlineData("$apply", "aggregate")]
    [InlineData("apply", "aggregate")]
    [InlineData("$search", "search")]
    [InlineData("search", "search")]
    public void ResolveOperation_ODataQueryOptionOperation_UsesSystemQueryOption(string optionName, string expectedOperation)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/odata/Features(0)";
        context.Request.QueryString = new QueryString($"?{optionName}=test");

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be(expectedOperation);
    }

    [Fact]
    public void ResolveOperation_EndpointProvidedOperation_UsesContextItem()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/wfs";
        context.Items[RequestTelemetryClassifier.OperationItemKey] = "wfs.transaction";

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be("wfs.transaction");
    }

    [UnitTest]
    public void ResolveOperation_SensorThingsPostObservation_ReturnsCreate()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/sta/v1.1/Observations";

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be("create");
    }
}
