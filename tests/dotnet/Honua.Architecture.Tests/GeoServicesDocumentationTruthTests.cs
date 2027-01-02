// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;

namespace Honua.Architecture.Tests;

public sealed class GeoServicesDocumentationTruthTests
{
    [ArchitectureTest]
    public void ParityDocs_DoNotAdvertiseRejectedExportParameters()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var parity = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "reference", "compatibility", "geoservices-parity.md"));
        var judgment = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "gis", "data", "geoservices-parity-judgment.json"));

        parity.Should().Contain("png/png8/png24/png32/jpg/jpeg").And.NotContain("png/png8/png24/png32/jpg/gif");
        parity.Should().Contain("Explicit `noData` overrides, and `pixelType` values other than `UNKNOWN` or the service's own pixel type, return 501");
        judgment.Should().Contain("every other explicit conversion type returns 501");
        judgment.Should().Contain("\"name\": \"noData, noDataInterpretation\"");
        judgment.Should().NotContain("\"name\": \"bandIds, noData, noDataInterpretation\"");
    }

    [ArchitectureTest]
    public void GeometryAndCatalogClaims_MatchDescriptorsAndKnownCaveats()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var parity = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "reference", "compatibility", "geoservices-parity.md"));
        var judgment = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "gis", "data", "geoservices-parity-judgment.json"));

        parity.Should().Contain("it intentionally omits `currentVersion`");
        parity.Should().Contain("Known parameter-level caveats:").And.NotContain("caveats (the complete list)");
        parity.Should().Contain("`trimExtend.extendHow`").And.Contain("`offset.simplifyResult`");
        parity.Should().Contain("Only `/rest/info` advertises the compatibility value `currentVersion: 10.8`");
        judgment.Should().Contain("currentVersion is intentionally omitted");
        judgment.Should().Contain("trimExtend extendHow applies only its flags 8 and 16; offset simplifyResult");
    }

    [ArchitectureTest]
    public void MigrationGuide_DescribesImplementedAndGatedSurfaces()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var protocol = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "reference", "protocols", "geoservices-rest.md"));
        var migration = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "guides", "migrate", "geoservices-apps-and-sdks.md"));

        protocol.Should().Contain("`queryContingentValues` is implemented");
        protocol.Should().Contain("experimental capability `serve.i3s-scene`");
        protocol.Should().Contain("routes return 404 until `versioning.branch` is enabled");
        migration.Should().Contain("MapServer WMTS supports WebMercatorQuad, WorldCRS84Quad");
        migration.Should().Contain("Incremental Postgres change tracking");
        var desktopGuide = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "guides", "connect", "geoservices-desktop-clients.md"));
        desktopGuide.Should().Contain("run the `PortalCompat.generateToken` example").And.NotContain("command above");
        desktopGuide.Should().Contain("default is 404 until experimental capability `serve.i3s-scene` is enabled");
    }

    [ArchitectureTest]
    public void ProtocolReference_DescribesNaServerSolversAndGpContextContract()
    {
        // The protocol reference must describe every served NAServer solver with the
        // HTTP methods actually registered, and keep the VersionManagementServer
        // 404-by-default caveat. Route and ServiceArea have GET routes; if another solver
        // gains one, this fails so the docs are updated with it. The GP guide and
        // parity judgment must state how `context` and failed sync runs behave.
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var protocol = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "reference", "protocols", "geoservices-rest.md"));
        var parity = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "reference", "compatibility", "geoservices-parity.md"));
        var guide = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "guides", "query-analyze", "run-geoprocessing.md"));
        var judgment = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "gis", "data", "geoservices-parity-judgment.json"));

        var naServerSolveRoutes = Honua.Server.EndpointRegistry.All
            .Where(endpoint => endpoint.Path.Contains("/NAServer/", StringComparison.Ordinal)
                && endpoint.Path.Contains("/solve", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        naServerSolveRoutes.Where(endpoint => endpoint.Method == "POST").Select(endpoint => endpoint.Path)
            .Should().BeEquivalentTo(
                "/rest/services/{serviceId}/NAServer/Route/solve",
                "/rest/services/{serviceId}/NAServer/ServiceArea/solveServiceArea",
                "/rest/services/{serviceId}/NAServer/ClosestFacility/solveClosestFacility",
                "/rest/services/{serviceId}/NAServer/ODCostMatrix/solveODCostMatrix",
                "/rest/services/{serviceId}/NAServer/LocationAllocation/solveLocationAllocation");
        naServerSolveRoutes.Where(endpoint => endpoint.Method == "GET").Select(endpoint => endpoint.Path)
            .Should().Equal(
                [
                    "/rest/services/{serviceId}/NAServer/Route/solve",
                    "/rest/services/{serviceId}/NAServer/ServiceArea/solveServiceArea"
                ],
                "the NAServer docs describe Route and ServiceArea solves over GET");

        protocol.Should().Contain(
            "Route and ServiceArea solves are available over GET and POST; ClosestFacility, ODCostMatrix, and LocationAllocation solves are POST-only");
        parity.Should().Contain("`Route/solve` accepts GET query parameters or POST form parameters");
        judgment.Should().NotContain("All five NAServer solve operations accept GET");
        protocol.Should().Contain("Experimental and off by default; routes return 404 until `versioning.branch` is enabled.");
        guide.Should().Contain("`context.outSR` behaves like `env:outSR`");
        guide.Should().Contain("Processing-CRS overrides (`env:processSR`, `context.processSR`, and SOAP `cartographicCoordinateSystem`) are rejected before execution or job submission");
        guide.Should().Contain("`error.code=400` over HTTP 200; SOAP returns an HTTP 400 fault");
        guide.Should().Contain("returns the GeoServices error envelope");
        judgment.Should().Contain("context.outSR maps to env:outSR");
        judgment.Should().Contain("nonempty env:processSR or context.processSR are rejected before execution or job submission (GeoServices error.code=400 over HTTP 200)");
        judgment.Should().NotContain("env:processSR is accepted and preserved");
        judgment.Should().NotContain("env:processSR is validated and preserved");
        judgment.Should().Contain("instead of an empty results list (#4034)");
    }

    [ArchitectureTest]
    public void ParityData_LayerApplyEditsControls_MatchTheServedContract()
    {
        // The parity data once called every GSR applyEdits control "ignored" while the server
        // answered 400 for them. Each control's disposition is pinned here and proven on the wire by
        // FeatureServerEndpointTests: ApplyEdits_NoOpEsriClientControl_IsAcceptedAndEditApplies (ignored),
        // ApplyEdits_UnsupportedEsriControl_IsRejectedInsteadOfDropped (rejected), and
        // ApplyEdits_ReturnEditMomentTrue_ReportsWhenEditsWereApplied (returnEditMoment implemented).
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["adds"] = "implemented",
            ["updates"] = "implemented",
            ["deletes"] = "implemented",
            ["rollbackOnFailure"] = "implemented",
            ["returnEditMoment"] = "implemented",
            ["useGlobalIds"] = "implemented",
            ["gdbVersion"] = "rejected",
            ["sessionID"] = "ignored",
            ["trueCurveClient"] = "ignored",
            ["usePreviousEditMoment"] = "ignored",
            ["timeReferenceUnknownClient"] = "ignored",
            ["returnEditResults"] = "ignored",
            ["attachments"] = "rejected",
            ["assetMaps"] = "rejected",
            ["async"] = "rejected",
            ["useUniqueIds"] = "rejected",
            ["editsUploadId"] = "rejected",
            ["editsUploadFormat"] = "rejected",
            ["datumTransformation"] = "rejected",
        };

        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        foreach (var file in new[] { "geoservices-parity-judgment.json", "geoservices-rest-parity.json" })
        {
            using var document = System.Text.Json.JsonDocument.Parse(
                File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "gis", "data", file)));
            var rows = FindProperty(document.RootElement, "layerApplyEdits");
            rows.Should().NotBeNull($"{file} must classify the layer applyEdits parameters");

            var actual = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in rows!.Value.EnumerateArray())
            {
                var status = row.GetProperty("status").GetString()!;
                foreach (var name in row.GetProperty("name").GetString()!.Split(',', StringSplitOptions.TrimEntries))
                {
                    actual.Add(name, status);
                }
            }

            actual.Should().BeEquivalentTo(expected, $"{file} must describe the applyEdits controls the server serves");
        }

        // The public compatibility guide must tell clients the same thing as the parity data.
        var guide = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "reference", "compatibility", "geoservices-parity.md"));
        guide.Should().Contain("`returnEditMoment=true` adds `editMoment`");
        guide.Should().Contain("`returnEditResults` are accepted on\nthe query string or in the body and have no effect");
        guide.Should().Contain("so\nan edit is never silently dropped");
        guide.Should().NotContain("`returnEditMoment`, and `attachments` are rejected")
            .And.NotContain("are silently ignored. queryRelatedRecords");
    }

    [ArchitectureTest]
    public void ParityData_RestInfoAndVectorTileGlyphClaims_MatchRuntimeBehavior()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var parity = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "reference", "compatibility", "geoservices-parity.md"));
        var styleMaps = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "guides", "style", "style-maps.md"));
        var glyphRanges = ReadBundledGlyphRangePhrase(root);

        foreach (var file in new[] { "geoservices-parity-judgment.json", "geoservices-rest-parity.json" })
        {
            var text = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "gis", "data", file));
            text.Should().NotContain("/rest/info always reports isTokenBasedSecurity=false and omits tokenServicesUrl");
            text.Should().NotContain("tokenServicesUrl is absent from the response type entirely");
            text.Should().NotContain("without reprojecting them while labelling the result with the service SR");
            text.Should().NotContain("Basic Latin and Latin-1 only");
            text.Should().NotContain("Basic Latin and Latin-1 text only");
            text.Should().NotContain("other fontstacks return 404");
            text.Should().NotContain("all other ranges return 404");
            text.Should().NotContain("malformed ranges return 404");
            text.Should().Contain("Authentication:PortalToken:Enabled");
            text.Should().Contain("VectorTileServerExtentResolver and GeoServicesExtentUnion");
            text.Should().Contain("returns HTTP 200 with an empty glyph stack");
            text.Should().Contain("HTTP 200 with a GeoServices JSON error envelope (code 404)");
            text.Should().Contain(glyphRanges);

            AssertRestInfoImplemented(text);
        }

        parity.Should().NotContain("Basic Latin and Latin-1 only");
        parity.Should().NotContain("Any fontstack naming a common sans-serif family");
        parity.Should().NotContain("other fontstacks return HTTP 200 with a GeoServices JSON error envelope (code 404)");
        parity.Should().Contain("for any non-blank fontstack up to 1024 characters");
        parity.Should().Contain($"ranges {glyphRanges}");
        styleMaps.Should().NotContain("(Basic Latin and Latin-1)");
        styleMaps.Should().Contain($"ranges {glyphRanges}");
    }

    [ArchitectureTest]
    public void ParityData_ImageServerAndVersionSessionClaims_MatchRuntimeBehavior()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var parity = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "reference", "compatibility", "geoservices-parity.md"));

        foreach (var file in new[] { "geoservices-parity-judgment.json", "geoservices-rest-parity.json" })
        {
            var text = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "gis", "data", file));
            text.Should().NotContain("Footprint geometry is NOT reprojected");
            text.Should().NotContain("per-field projection, ordering, and pixel-size hints are not yet honoured");
            text.Should().NotContain("Filters catalog items in-memory against raster footprints at envelope granularity.");
            text.Should().NotContain("non-envelope geometry/spatialRel predicates are not yet honoured");
            text.Should().NotContain("applies WHERE/objectIds filters in-memory");
            text.Should().NotContain("JPEG/TIFF, reprojection, advanced interpolation, renderingRule, bandIds, noData, time, and mosaicRule combinations are rejected explicitly");
            text.Should().NotContain("Coordinate-selected Zarr exportImage currently emits native-CRS grayscale PNG with nearest-neighbor sampling only");
            text.Should().NotContain("start/stop Reading/Editing are stateless acknowledgements with no session token");
            text.Should().NotContain("Stateless acknowledgements: Honua holds no");
            text.Should().NotContain("stateless read/edit session limitation still applies");
            text.Should().NotContain("Start calls return the session id");
            text.Should().Contain("Reprojects footprint geometry and the aggregate extent into outSR");
            text.Should().Contain("Parses, validates, and applies field projection (OBJECTID is always retained) and ordering before pagination.");
            text.Should().Contain("ST_Intersects, ST_Contains, ST_Within, or ST_Overlaps");
            text.Should().Contain("esriSpatialRelContains");
            text.Should().Contain("pushes objectIds, spatial, and time filters to the provider");
            text.Should().Contain("Supports PNG, JPEG, and TIFF output, reprojection via imageSR/bboxSR");
            text.Should().Contain("Durable leased multi-reader / single-writer sessions stored in honua.version_sessions");
            text.Should().Contain("read sessions on DEFAULT return only a moment and store no session");
        }

        parity.Should().NotContain("This first slice requires `format=png`, `interpolation=RSP_NearestNeighbor`");
        parity.Should().NotContain("Filters run in-memory at footprint-envelope granularity.");
        parity.Should().NotContain(", transformed registered-Zarr slice output (");
        parity.Should().Contain("supports PNG, JPEG, and TIFF output, reprojection via `bboxSR`/`imageSR`");
        parity.Should().Contain("transformed WCS registered-Zarr slice output (");
        parity.Should().Contain("while `where` and `orderByFields` finish in memory");
    }

    [ArchitectureTest]
    public void ImageServerQueryPushdownTimeAndZarrExportDocs_MatchRuntimeBehavior()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var cloudNative = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "reference", "protocols", "cloud-native-formats.md"));

        foreach (var file in new[] { "geoservices-parity-judgment.json", "geoservices-rest-parity.json" })
        {
            var text = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "gis", "data", file));
            text.Should().NotContain("Spatial WHERE pushdown to the database and pixelSize are not yet honoured");
            text.Should().NotContain("spatial WHERE pushdown is not yet supported");
            text.Should().NotContain("via exportImage and classic WCS GetCoverage");
            text.Should().NotContain("Accepts a single ISO 8601 instant and filters the catalog to rasters");
            text.Should().Contain("Attribute WHERE pushdown to the database and pixelSize are not yet honoured");
            text.Should().Contain("attribute WHERE pushdown is not yet supported (spatial predicates are pushed down separately)");
            text.Should().Contain("a single instant or a start,end window");
            text.Should().Contain("Accepts a single epoch-millisecond or ISO 8601 instant or a start,end window");
            text.Should().Contain("transformed multidimensional/Zarr slice exports (reprojection, JPEG/TIFF, interpolation, renderingRule) via exportImage\"");
        }

        cloudNative.Should().NotContain("for the native-CRS grayscale PNG combination");
        cloudNative.Should().NotContain("unsupported format, reprojection, interpolation, and raster-function combinations are rejected explicitly");
        cloudNative.Should().Contain("supporting PNG, JPEG, and TIFF output, reprojection via `bboxSR`/`imageSR`");
        cloudNative.Should().Contain("Classic WCS `GetCoverage` uses the same bounded native-CRS PNG slice reader");
    }

    private static string ReadBundledGlyphRangePhrase(string root)
    {
        var glyphDir = ArchitectureTestHelpers.CombinePath(root, "src", "Honua.Hosting", "Features", "Rendering", "Glyphs");
        var ranges = Directory.GetFiles(glyphDir, "*.pbf")
            .Select(static path => Path.GetFileNameWithoutExtension(path)!)
            .OrderBy(static name => int.Parse(name.Split('-')[0], System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        return $"{string.Join(", ", ranges[..^1])}, and {ranges[^1]}";
    }

    private static void AssertRestInfoImplemented(string text)
    {
        using var document = System.Text.Json.JsonDocument.Parse(text);
        var catalog = document.RootElement.GetProperty("services").EnumerateArray()
            .Single(service => service.GetProperty("id").GetString() == "geoservices-catalog");
        var operations = catalog.GetProperty("operations");
        var restInfo = operations.ValueKind == System.Text.Json.JsonValueKind.Array
            ? operations.EnumerateArray().Single(op => op.GetProperty("name").GetString() == "REST Info")
            : operations.GetProperty("implemented").EnumerateArray().Single(op => op.GetProperty("name").GetString() == "REST Info");
        restInfo.GetProperty("status").GetString().Should().Be("implemented");
    }

    [ArchitectureTest]
    public void ParityAndEditingDocs_DescribeDatumGdbVersionLocksAndReconcile()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var parity = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "reference", "compatibility", "geoservices-parity.md"));
        var editing = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "reference", "compatibility", "editing-parity-conformance.md"));

        parity.Should().NotContain("`gdbVersion`/`datumTransformation` are accepted for client compatibility and ignored.");
        parity.Should().Contain("`datumTransformation` is resolved against the transformation catalog, applied through `ST_TransformPipeline`");
        parity.Should().NotContain("`gdbVersion` and\n`datumTransformation` are rejected with 400");
        parity.Should().Contain("`gdbVersion` resolves to a branch version context");
        parity.Should().Contain("while `datumTransformation` is rejected with 400");
        parity.Should().NotContain("Reserved for lock-aware providers; the default edit path produces no locks yet.");
        parity.Should().Contain("Returned when another editor holds an active collaborative feature lease; see [feature locks](../collaboration/feature-locks.md).");

        editing.Should().NotContain("reserved for lock-aware providers");
        editing.Should().Contain("returned on collaborative feature-lease conflicts; see [feature locks](../collaboration/feature-locks.md)");
        editing.Should().NotContain("byAttribute mode pending");
        editing.Should().NotContain("withPost auto-post pending");
        editing.Should().NotContain("resolution echo + byAttribute pending");
        editing.Should().Contain("`byAttribute` is also implemented and is the default");
        editing.Should().Contain("Supported inline via `withPost=true`");
        editing.Should().Contain("Partial (resolution echo pending #2135)");
    }

    private static System.Text.Json.JsonElement? FindProperty(System.Text.Json.JsonElement element, string name)
    {
        switch (element.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals(name))
                    {
                        return property.Value;
                    }

                    if (FindProperty(property.Value, name) is { } nested)
                    {
                        return nested;
                    }
                }

                break;
            case System.Text.Json.JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (FindProperty(item, name) is { } nested)
                    {
                        return nested;
                    }
                }

                break;
        }

        return null;
    }
}
