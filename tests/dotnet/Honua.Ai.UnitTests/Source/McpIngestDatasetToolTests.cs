// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Reports;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpIngestDatasetToolTests
{
    private static readonly Guid CatalogConnectionId = Guid.Parse("6f1c2b8e-3d4a-4f5b-9c6d-7e8f9a0b1c2d");

    private const string GeoJsonData =
        """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[-97.74,30.27]},"properties":{"name":"Capitol"}}]}""";

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_IngestGeoJson_ReturnsPublishChainingTriple()
    {
        var importService = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        importService.ImportFileAsync(Arg.Do<ImportRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<ImportResult>(
                """{"success":true,"tableName":"landmarks","format":0,"featureCount":1,"detectedSrid":4326,"sourceSrid":4326,"storedSrid":4326,"physicalTableName":"imported_landmarks","schema":"honua_data"}""",
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!);

        var response = await DispatchAsync(
            BuildServices(importService),
            $$"""{"format":"geojson","data":{{JsonSerializer.Serialize(GeoJsonData)}},"datasetName":"landmarks"}""");

        var structured = AssertToolSucceeded(response);
        structured.GetProperty("success").GetBoolean().Should().BeTrue();
        structured.GetProperty("datasetName").GetString().Should().Be("landmarks");
        structured.GetProperty("rowCount").GetInt32().Should().Be(1);
        structured.GetProperty("schema").GetString().Should().Be("honua_data");
        structured.GetProperty("table").GetString().Should().Be("imported_landmarks");
        structured.GetProperty("srid").GetInt32().Should().Be(4326);
        structured.GetProperty("geometryColumn").GetString().Should().Be("geometry");
        structured.GetProperty("primaryKey").GetString().Should().Be("id");
        // No registered secure connection matches in this composition: the field
        // is omitted (null values are not written) and a warning explains why.
        structured.TryGetProperty("connectionId", out _).Should().BeFalse();
        structured.GetProperty("warnings").EnumerateArray()
            .Should().Contain(w => w.GetString()!.Contains("connectionId"));

        captured.Should().NotBeNull();
        captured!.SourceSrid.Should().BeNull();
        captured.FileName.Should().Be("landmarks.geojson");
        captured.TableName.Should().Be("landmarks");
        ((object?)captured.TargetSrid).Should().BeNull();
        captured.CsvOptions.Should().BeNull();

    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_IngestWithRejectedRow_ReportsFailedRowCount()
    {
        var importService = Substitute.For<IFileImportService>();
        importService.ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateSuccess(
                "sites",
                SupportedFileFormat.Csv,
                featureCount: 2,
                detectedSrid: 4326,
                warnings: ["1 feature(s) were skipped."],
                physicalTableName: "imported_sites",
                schema: "honua_data") with
            {
                FailedFeatureCount = 1
            });

        var response = await DispatchAsync(
            BuildServices(importService),
            """
            {"format":"csv","data":"name,lon,lat\nA,1,1\nB,2,2\nC,3,95\n","datasetName":"sites","longitudeColumn":"lon","latitudeColumn":"lat"}
            """);

        var structured = AssertToolSucceeded(response);
        structured.GetProperty("rowCount").GetInt32().Should().Be(2);
        structured.GetProperty("failedRowCount").GetInt32().Should().Be(1);
        structured.GetProperty("warnings").GetArrayLength().Should().BeGreaterThan(0);
    }

    [UnitTheory]
    [InlineData("geojson", 2193, null, 2193)]
    [InlineData("geojson", 2193, 4326, 4326)]
    [InlineData("csv", 2193, null, 2193)]
    [InlineData("csv", 2193, 4326, 4326)]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ProjectedInput_ReturnsStoredTargetSridForPublication(
        string format, int sourceSrid, int? targetSrid, int storedSrid)
    {
        var importService = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        importService.ImportFileAsync(Arg.Do<ImportRequest>(request => captured = request), Arg.Any<CancellationToken>())
            .Returns(call => JsonSerializer.Deserialize<ImportResult>(
                $$"""{"success":true,"tableName":"projected","format":0,"featureCount":1,"detectedSrid":{{sourceSrid}},"sourceSrid":{{sourceSrid}},"storedSrid":{{storedSrid}},"reprojected":{{(storedSrid != sourceSrid).ToString().ToLowerInvariant()}},"physicalTableName":"imported_projected","schema":"honua_data"}""",
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!);
        var data = format == "csv"
            ? "id,wkt\n1,POINT (1000 0)\n"
            : """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[1000,0]},"properties":{"id":1}}]}""";
        var arguments = JsonSerializer.Serialize(new { format, data, datasetName = "projected", sourceSrid, targetSrid });

        var structured = AssertToolSucceeded(await DispatchAsync(BuildServices(importService), arguments));

        structured.GetProperty("success").GetBoolean().Should().BeTrue();
        structured.GetProperty("srid").GetInt32().Should().Be(storedSrid);
        structured.GetProperty("sourceSrid").GetInt32().Should().Be(sourceSrid);
        structured.GetProperty("storedSrid").GetInt32().Should().Be(storedSrid);
        structured.GetProperty("reprojected").GetBoolean().Should().Be(storedSrid != sourceSrid);
        captured.Should().NotBeNull();
        captured!.SourceSrid.Should().Be(sourceSrid);
        captured.TargetSrid.Should().Be(targetSrid);
        structured.GetProperty("table").GetString().Should().Be("imported_projected");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_UndeclaredCsv_LeavesSourceResolutionToCanonicalImporter()
    {
        var importer = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        importer.ImportFileAsync(Arg.Do<ImportRequest>(request => captured = request), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateFailure("unknown", SupportedFileFormat.Csv, "A source SRID is required.",
                errorCode: ImportValidationErrorCodes.SourceSridRequired));
        var structured = AssertToolFailed(await DispatchAsync(BuildServices(importer),
            """{"format":"csv","data":"geometry\\nPOINT(1 2)\\n","datasetName":"unknown"}"""));
        structured.GetProperty("success").GetBoolean().Should().BeFalse();
        structured.GetProperty("errorCode").GetString().Should().Be(ImportValidationErrorCodes.SourceSridRequired);
        captured!.SourceSrid.Should().BeNull();
        ((object?)captured.TargetSrid).Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_IngestCsv_ResolvesConnectionIdWhenARegisteredConnectionMatchesTheCatalog()
    {
        var importService = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        importService.ImportFileAsync(Arg.Do<ImportRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateSuccess(
                "stops",
                SupportedFileFormat.Csv,
                featureCount: 2,
                detectedSrid: 4326,
                physicalTableName: "imported_stops",
                schema: "honua_data"));

        var resolver = Substitute.For<ISecureConnectionResolver>();
        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetActiveConnectionsAsync(Arg.Any<CancellationToken>())
            .Returns((IEnumerable<DataConnection>)[
                new() { Name = "other-db", Provider = "postgis", IsActive = true },
                new() { Name = "catalog", Provider = "postgis", IsActive = true, ConnectionId = CatalogConnectionId }
            ]);
        resolver.ResolveConnectionStringAsync("other-db", Arg.Any<CancellationToken>())
            .Returns("Host=elsewhere;Database=other");
        resolver.ResolveConnectionStringAsync("catalog", Arg.Any<CancellationToken>())
            .Returns("Database=honua;Host=localhost"); // segment order differs on purpose
        var matcher = Substitute.For<ICatalogConnectionIdentityMatcher>();
        matcher.IsMatch("postgis", "Host=localhost;Database=honua", "Host=elsewhere;Database=other")
            .Returns(false);
        matcher.IsMatch("postgis", "Host=localhost;Database=honua", "Database=honua;Host=localhost")
            .Returns(true);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua"
        }).Build();

        var response = await DispatchAsync(
            BuildServices(importService, resolver: resolver, registry: registry, matcher: matcher, configuration: configuration),
            $$"""
            {"format":"csv","data":"name,lon,lat\nA,-97.7,30.2\nB,-97.8,30.3\n","datasetName":"stops","longitudeColumn":"lon","latitudeColumn":"lat"}
            """);

        var structured = AssertToolSucceeded(response);
        structured.GetProperty("success").GetBoolean().Should().BeTrue();
        structured.GetProperty("connectionId").GetString().Should().Be(CatalogConnectionId.ToString("D"));

        captured!.CsvOptions.Should().NotBeNull();
        captured.CsvOptions!.LongitudeColumn.Should().Be("lon");
        captured.CsvOptions.LatitudeColumn.Should().Be("lat");
        captured.CsvOptions.AddressColumn.Should().BeNull();
        captured.CsvOptions.AddressGeocoder.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_IngestWithAmbiguousCatalogRegistrations_LeavesConnectionHintUnset()
    {
        var importService = Substitute.For<IFileImportService>();
        importService.ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateSuccess(
                "stops", SupportedFileFormat.Csv, featureCount: 1, detectedSrid: 4326,
                physicalTableName: "imported_stops", schema: "honua_data"));
        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetActiveConnectionsAsync(Arg.Any<CancellationToken>())
            .Returns((IEnumerable<DataConnection>)[
                new() { Name = "catalog-a", Provider = "postgis", IsActive = true },
                new() { Name = "catalog-b", Provider = "postgis", IsActive = true }
            ]);
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("Host=localhost;Database=honua;Username=owner");
        var matcher = Substitute.For<ICatalogConnectionIdentityMatcher>();
        matcher.IsMatch(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua;Username=owner"
        }).Build();

        var response = await DispatchAsync(
            BuildServices(importService, resolver: resolver, registry: registry, matcher: matcher, configuration: configuration),
            """{"format":"csv","data":"name,lon,lat\nA,-97.7,30.2\n","datasetName":"stops"}""");

        var structured = AssertToolSucceeded(response);
        structured.GetProperty("success").GetBoolean().Should().BeTrue();
        structured.TryGetProperty("connectionId", out _).Should().BeFalse();
        structured.GetProperty("warnings").EnumerateArray()
            .Should().Contain(w => w.GetString()!.Contains("More than one registered", StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_Ingest_IgnoresInactiveOrUnresolvableRegistrations()
    {
        var importService = Substitute.For<IFileImportService>();
        importService.ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateSuccess(
                "stops", SupportedFileFormat.Csv, featureCount: 1, detectedSrid: 4326,
                physicalTableName: "imported_stops", schema: "honua_data"));
        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetActiveConnectionsAsync(Arg.Any<CancellationToken>())
            .Returns((IEnumerable<DataConnection>)[
                new() { Name = "inactive", Provider = "postgis", IsActive = false },
                new() { Name = "broken", Provider = "postgis", IsActive = true },
                new() { Name = "catalog", Provider = "postgis", IsActive = true, ConnectionId = CatalogConnectionId }
            ]);
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("broken", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string>(new InvalidOperationException("secret unavailable")));
        resolver.ResolveConnectionStringAsync("catalog", Arg.Any<CancellationToken>())
            .Returns("Host=localhost;Database=honua;Username=owner");
        var matcher = Substitute.For<ICatalogConnectionIdentityMatcher>();
        matcher.IsMatch(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua;Username=owner"
        }).Build();

        var response = await DispatchAsync(
            BuildServices(importService, resolver: resolver, registry: registry, matcher: matcher, configuration: configuration),
            """{"format":"csv","data":"name,lon,lat\nA,-97.7,30.2\n","datasetName":"stops"}""");

        var structured = AssertToolSucceeded(response);
        structured.GetProperty("connectionId").GetString().Should().Be(CatalogConnectionId.ToString("D"));
        await resolver.DidNotReceive().ResolveConnectionStringAsync("inactive", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_Ingest_CatalogScanCancellationPropagates()
    {
        var importService = Substitute.For<IFileImportService>();
        importService.ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateSuccess(
                "stops", SupportedFileFormat.Csv, featureCount: 1, detectedSrid: 4326,
                physicalTableName: "imported_stops", schema: "honua_data"));
        using var cancellation = new CancellationTokenSource();
        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetActiveConnectionsAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            cancellation.Cancel();
            return Task.FromCanceled<IEnumerable<DataConnection>>(cancellation.Token);
        });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua;Username=owner"
        }).Build();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DispatchAsync(
            BuildServices(importService,
                resolver: Substitute.For<ISecureConnectionResolver>(),
                registry: registry,
                matcher: Substitute.For<ICatalogConnectionIdentityMatcher>(),
                configuration: configuration),
            """{"format":"csv","data":"name,lon,lat\nA,-97.7,30.2\n","datasetName":"stops"}""",
            cancellation.Token));
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_IngestCsvWithAddressColumn_WiresTheCanonicalGeocoderIntoTheSharedPipeline()
    {
        var importService = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        importService.ImportFileAsync(Arg.Do<ImportRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateSuccess(
                "offices",
                SupportedFileFormat.Csv,
                featureCount: 2,
                detectedSrid: 4326,
                physicalTableName: "imported_offices",
                schema: "honua_data") with
            {
                // One row failed to geocode: the shared pipeline surfaces it per-row.
                ValidationErrors =
                [
                    ImportValidationIssue.Create(
                        ImportValidationErrorCodes.AddressGeocodeFailed,
                        "Address 'nowhere' could not be geocoded; the row was imported without geometry.",
                        featureIndex: 1)
                ]
            });

        var coordinator = Substitute.For<IGeocodeCoordinatorService>();
        coordinator.ForwardGeocodeAsync(
                Arg.Is<ForwardGeocodeRequest>(r => r.Query == "1100 Congress Ave" && r.MaxResults == 1 && r.SpatialReferenceWkid == 4326),
                null,
                true,
                Arg.Any<CancellationToken>())
            .Returns(GeocodeResults.Success<IReadOnlyList<GeocodeCandidate>>(
            [
                new GeocodeCandidate("1100 Congress Ave, Austin, TX", -97.7404, 30.2747, 98.5, new Dictionary<string, string?>())
            ], "mock"));

        var response = await DispatchAsync(
            BuildServices(
                importService,
                coordinator: coordinator,
                license: ActiveLicense(IngestDatasetTool.GeocodeEntitlementKey)),
            """
            {"format":"csv","data":"name,address\nCapitol,1100 Congress Ave\nBad,nowhere\n","datasetName":"offices","addressColumn":"address"}
            """);

        var structured = AssertToolSucceeded(response);
        structured.GetProperty("success").GetBoolean().Should().BeTrue();
        var rowError = structured.GetProperty("rowErrors").EnumerateArray().Should().ContainSingle().Subject;
        rowError.GetProperty("row").GetInt32().Should().Be(2);
        rowError.GetProperty("code").GetString().Should().Be(ImportValidationErrorCodes.AddressGeocodeFailed);
        rowError.GetProperty("message").GetString().Should().Contain("nowhere");

        // The tool must hand the shared pipeline a working geocoder hook bound to
        // the canonical coordinator, capped at the batch limit.
        captured!.CsvOptions.Should().NotBeNull();
        captured.SourceSrid.Should().Be(4326);
        ((object?)captured.TargetSrid).Should().BeNull();
        captured.CsvOptions!.AddressColumn.Should().Be("address");
        captured.CsvOptions.MaxGeocodedRows.Should().Be(100);
        captured.CsvOptions.AddressGeocoder.Should().NotBeNull();
        var resolved = await captured.CsvOptions.AddressGeocoder!("1100 Congress Ave", CancellationToken.None);
        resolved.Should().NotBeNull();
        resolved!.Longitude.Should().BeApproximately(-97.7404, 1e-6);
        resolved.Latitude.Should().BeApproximately(30.2747, 1e-6);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_IngestAddressColumnWithProjectedSourceSrid_GeocodesInWgs84()
    {
        var importService = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        importService.ImportFileAsync(Arg.Do<ImportRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateSuccess(
                "offices", SupportedFileFormat.Csv, featureCount: 1, detectedSrid: 4326, physicalTableName: "imported_offices", schema: "honua_data"));
        var coordinator = Substitute.For<IGeocodeCoordinatorService>();
        coordinator.ForwardGeocodeAsync(Arg.Any<ForwardGeocodeRequest>(), null, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<ForwardGeocodeRequest>().SpatialReferenceWkid == 4326
                ? GeocodeResults.Success<IReadOnlyList<GeocodeCandidate>>(
                    [new GeocodeCandidate("1 Centre St, New York, NY", -74.0037, 40.7130, 99, new Dictionary<string, string?>())], "mock")
                : GeocodeResults.Failure<IReadOnlyList<GeocodeCandidate>>("Only EPSG:4326 is supported.", "mock"));

        var response = await DispatchAsync(
            BuildServices(importService, coordinator: coordinator, license: ActiveLicense(IngestDatasetTool.GeocodeEntitlementKey)),
            """
            {"format":"csv","data":"name,address\nHall,1 Centre St\n","datasetName":"offices","addressColumn":"address","sourceSrid":2263}
            """);

        AssertToolSucceeded(response);
        var resolved = await captured!.CsvOptions!.AddressGeocoder!("1 Centre St", CancellationToken.None);
        resolved.Should().NotBeNull();
        resolved!.Longitude.Should().BeApproximately(-74.0037, 1e-6);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_IngestOversizeInlineData_ReturnsInvalidArgumentPointingAtUrlImport()
    {
        var oversize = new string('x', IngestDatasetTool.MaxInlineDataBytes + 1);
        var response = await DispatchAsync(
            BuildServices(Substitute.For<IFileImportService>()),
            $$"""{"format":"csv","data":{{JsonSerializer.Serialize(oversize)}},"datasetName":"big"}""");

        var structured = AssertToolFailed(response);
        structured.GetProperty("code").GetString().Should().Be("invalid_argument");
        structured.GetProperty("message").GetString().Should()
            .Contain("honua_admin_import_upload_url").And.Contain("inline cap");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("""{"format":"shapefile","data":"x","datasetName":"d"}""", "format")]
    [InlineData("""{"format":"csv","data":"a,b\n1,2\n","datasetName":"1bad name"}""", "datasetName")]
    [InlineData("""{"format":"csv","data":"a,b\n1,2\n","datasetName":"d","longitudeColumn":"a"}""", "together")]
    [InlineData("""{"format":"csv","data":"a,b\n1,2\n","datasetName":"d","addressColumn":"a","longitudeColumn":"a","latitudeColumn":"b"}""", "mutually exclusive")]
    [InlineData("""{"format":"geojson","data":"{}","datasetName":"d","addressColumn":"a"}""", "CSV")]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_IngestInvalidArguments_ReturnInvalidArgument(string argumentsJson, string expectedFragment)
    {
        var response = await DispatchAsync(BuildServices(Substitute.For<IFileImportService>()), argumentsJson);

        var structured = AssertToolFailed(response);
        structured.GetProperty("code").GetString().Should().Be("invalid_argument");
        structured.GetProperty("message").GetString().Should().Contain(expectedFragment);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_IngestInvalidCsv_ReturnsStructuredFailureWithImportError()
    {
        var importService = Substitute.For<IFileImportService>();
        importService.ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateFailure(
                "broken",
                SupportedFileFormat.Csv,
                "No features found in file"));

        var response = await DispatchAsync(
            BuildServices(importService),
            """{"format":"csv","data":"not really csv","datasetName":"broken"}""");

        var structured = AssertToolFailed(response);
        structured.GetProperty("success").GetBoolean().Should().BeFalse();
        structured.GetProperty("errorMessage").GetString().Should().Contain("No features");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_AgentIngest_FilesProposalWithoutCallingImportService()
    {
        var importService = Substitute.For<IFileImportService>();

        var response = await DispatchAsAgentAsync(
            BuildServices(importService),
            $$"""{"format":"geojson","data":{{JsonSerializer.Serialize(GeoJsonData)}},"datasetName":"landmarks"}""");

        AssertProposal(response);
        await importService.DidNotReceive().ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_McpRouteCallerWithoutExplicitAgentRole_FilesProposal()
    {
        var importService = Substitute.For<IFileImportService>();
        var context = McpTestFactory.AuthenticatedHttpContext();
        context.Request.Path = "/mcp";
        context.RequestServices = BuildServices(importService);

        var response = await DispatchAsync(
            context,
            $$"""{"format":"geojson","data":{{JsonSerializer.Serialize(GeoJsonData)}},"datasetName":"landmarks"}""",
            CancellationToken.None);

        AssertProposal(response);
        await importService.DidNotReceive().ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData("", ImportLoadMode.CreateOnly, "createOnly")]
    [InlineData(",\"loadMode\":\"append\"", ImportLoadMode.Append, "append")]
    [InlineData(",\"loadMode\":\"replace\"", ImportLoadMode.Replace, "replace")]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_HumanIngest_ChangesAnExistingTableOnlyWhenTheLoadModeSaysSo(
        string loadModeArgument, ImportLoadMode expected, string reportedMode)
    {
        var importService = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        var targetExisted = expected != ImportLoadMode.CreateOnly;
        importService.ImportFileAsync(Arg.Do<ImportRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateSuccess("landmarks", SupportedFileFormat.GeoJson, 1) with
            {
                TargetChange = new ImportTargetChange { LoadMode = expected, TargetExisted = targetExisted, RowsBefore = 5, RowsAfter = 6 },
            });

        var structured = AssertToolSucceeded(await DispatchAsync(
            BuildServices(importService),
            $$"""{"format":"geojson","data":{{JsonSerializer.Serialize(GeoJsonData)}},"datasetName":"landmarks"{{loadModeArgument}}}"""));

        captured!.LoadMode.Should().Be(expected);
        structured.GetProperty("loadMode").GetString().Should().Be(reportedMode);
        structured.GetProperty("targetExisted").GetBoolean().Should().Be(targetExisted);
        structured.GetProperty("rowsBefore").GetInt64().Should().Be(5);
        structured.GetProperty("rowsAfter").GetInt64().Should().Be(6);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_IngestCsvOptionProblem_SurfacesAsInvalidArgument()
    {
        // The shared pipeline reports option problems (missing column, geocode row
        // cap) as import.csv_options_invalid; the tool re-shapes those into a
        // structured invalid_argument so the agent fixes the call.
        var importService = Substitute.For<IFileImportService>();
        importService.ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateFailure(
                "stops",
                SupportedFileFormat.Csv,
                "CSV header does not contain the requested longitude column 'lng_deg'.",
                errorCode: ImportValidationErrorCodes.CsvOptionsInvalid));

        var response = await DispatchAsync(
            BuildServices(importService),
            """{"format":"csv","data":"a,b\n1,2\n","datasetName":"stops","longitudeColumn":"lng_deg","latitudeColumn":"b"}""");

        var structured = AssertToolFailed(response);
        structured.GetProperty("code").GetString().Should().Be("invalid_argument");
        structured.GetProperty("message").GetString().Should().Contain("lng_deg");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_IngestAddressColumn_WithoutEntitlementOrGeocoder_ReturnsFailedPrecondition()
    {
        // No geocoding coordinator in the composition.
        var withoutGeocoder = await DispatchAsync(
            BuildServices(Substitute.For<IFileImportService>()),
            """{"format":"csv","data":"a\nb\n","datasetName":"d","addressColumn":"a"}""");
        var noGeocoder = AssertToolFailed(withoutGeocoder);
        noGeocoder.GetProperty("code").GetString().Should().Be("failed_precondition");
        noGeocoder.GetProperty("message").GetString().Should().Contain("geocoding is not available");

        // Coordinator present but the batch entitlement is inactive.
        var withoutEntitlement = await DispatchAsync(
            BuildServices(
                Substitute.For<IFileImportService>(),
                coordinator: Substitute.For<IGeocodeCoordinatorService>(),
                license: InactiveLicense(IngestDatasetTool.GeocodeEntitlementKey)),
            """{"format":"csv","data":"a\nb\n","datasetName":"d","addressColumn":"a"}""");
        var noEntitlement = AssertToolFailed(withoutEntitlement);
        noEntitlement.GetProperty("code").GetString().Should().Be("failed_precondition");
        noEntitlement.GetProperty("message").GetString().Should()
            .Contain("'addressColumn'").And
            .Contain("Enterprise").And
            .Contain(IngestDatasetTool.GeocodeEntitlementKey).And
            .Contain("longitudeColumn");
    }

    [UnitTest]
    public void Describe_StatesTheEditionThatAddressColumnRequires()
    {
        var descriptor = new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance).Describe();

        descriptor.Description.Should().Contain("addressColumn requires the Enterprise edition");
        FeatureCatalog.All.Single(feature => feature.Key == IngestDatasetTool.GeocodeEntitlementKey)
            .MinimumEdition.Should().Be(HonuaEdition.Enterprise, "the description and refusal name this edition");
    }

    [UnitTest]
    public void Describe_TellsAgentsThatIngestionWaitsForOneHumanApproval()
    {
        var descriptor = new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance).Describe();

        descriptor.Description.Should()
            .Contain("nothing is written until one person approves it").And
            .Contain("honua://proposals/{proposalId}").And
            .NotContain("Re-ingesting the same datasetName replaces it.");
    }

    [UnitTest]
    public void Describe_TeachesThePublishChainAndFormats()
    {
        var descriptor = new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance).Describe();

        descriptor.Name.Should().Be("honua_ingest_dataset");
        descriptor.Description.Should()
            .Contain("honua_publish_service").And
            .Contain("honua_geocode_addresses").And
            .Contain("FeatureCollection").And
            .Contain("header row").And
            .Contain("lon/lat").And
            .Contain("EPSG:4326").And
            .Contain("honua_admin_import_upload_url");
        descriptor.OutputSchema.Should().NotBeNull();
        descriptor.Annotations!.ReadOnlyHint.Should().BeFalse();
        descriptor.Annotations.DestructiveHint.Should().BeTrue();
        descriptor.Annotations.IdempotentHint.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApprovedAgentIngest_AuditsTheAgentAsActorAndTheApprover()
    {
        const string AgentActor = "ApiKey:api-key:2b7c5a1e-0d4f-4c3a-9e8b-6f1d2c3b4a59";
        var importService = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        importService.ImportFileAsync(Arg.Do<ImportRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new ImportResult { Success = true, TableName = "landmarks", Format = SupportedFileFormat.GeoJson, FeatureCount = 1 });
        var approverContext = McpTestFactory.AuthenticatedHttpContext("approving-admin");
        approverContext.RequestServices = BuildServices(importService);

        using (McpApprovedToolCall.BeginApprovedReplay(
                   approverContext, new OperationApprovalCoverage("proposal-1", "opinst-1", "plan-hash"), AgentActor))
        {
            await new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance).InvokeAsync(
                approverContext,
                Json($$"""{"format":"geojson","data":{{JsonSerializer.Serialize(GeoJsonData)}},"datasetName":"landmarks"}"""),
                CancellationToken.None);
        }

        var audit = ImportAuditRecord.Finished(captured!, FinishedReport());
        audit.Actor.Should().Be(AgentActor);
        audit.ActorType.Should().Be(AuditActorType.ApiKey);
        var approver = CanonicalSecurityActor.Resolve(approverContext.User)!.ActorId;
        JsonNode.Parse(audit.Details)![ImportAuditRecord.ApprovedByDetail]!.GetValue<string>().Should().Be(approver);
        McpApprovedToolCall.ReplayedProposer(approverContext).Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_DirectIngest_AuditsTheCallerAsActor()
    {
        var importService = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        importService.ImportFileAsync(Arg.Do<ImportRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new ImportResult { Success = true, TableName = "landmarks", Format = SupportedFileFormat.GeoJson, FeatureCount = 1 });
        var context = McpTestFactory.AuthenticatedHttpContext("operator");
        context.RequestServices = BuildServices(importService);

        await DispatchAsync(
            context,
            $$"""{"format":"geojson","data":{{JsonSerializer.Serialize(GeoJsonData)}},"datasetName":"landmarks"}""",
            CancellationToken.None);

        var audit = ImportAuditRecord.Finished(captured!, FinishedReport());
        audit.Actor.Should().Be(CanonicalSecurityActor.Resolve(context.User)!.ActorId);
        audit.Actor.Should().NotBe(AuditEvent.AnonymousActor);
        JsonNode.Parse(audit.Details)![ImportAuditRecord.ApprovedByDetail].Should().BeNull();
    }

    private static ImportReport FinishedReport() => new()
    {
        ReportId = "report-1",
        Dataset = new ImportReportDataset { Table = "landmarks" },
        SourceName = "landmarks.geojson",
        SourceKind = "mcp-inline",
        LoadMode = "create-only",
        Outcome = ImportReportOutcomes.Succeeded,
        StartedAt = DateTimeOffset.UnixEpoch,
        FinishedAt = DateTimeOffset.UnixEpoch,
        RowsStored = 1,
    };

    private static JsonElement AssertToolSucceeded(McpJsonRpcResponse? response)
    {
        response.Should().NotBeNull();
        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        return result.GetProperty("structuredContent");
    }

    private static JsonElement AssertToolFailed(McpJsonRpcResponse? response)
    {
        response.Should().NotBeNull();
        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        return result.GetProperty("structuredContent");
    }

    private static ServiceProvider BuildServices(
        IFileImportService importService,
        IGeocodeCoordinatorService? coordinator = null,
        ILicenseEntitlementService? license = null,
        ISecureConnectionResolver? resolver = null,
        ISecureConnectionRegistry? registry = null,
        ICatalogConnectionIdentityMatcher? matcher = null,
        IConfiguration? configuration = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(importService);
        services.AddSingleton(ProposalInvokerStub.Create());
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object?>(),
                Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        services.AddSingleton(authorization);
        services.AddSingleton(license ?? ActiveLicense(IngestDatasetTool.GeocodeEntitlementKey));
        if (coordinator is not null)
        {
            services.AddSingleton(coordinator);
        }

        if (resolver is not null)
        {
            services.AddSingleton(resolver);
        }

        if (registry is not null)
        {
            services.AddSingleton(registry);
        }

        if (matcher is not null)
        {
            services.AddSingleton(matcher);
        }

        if (configuration is not null)
        {
            services.AddSingleton(configuration);
        }

        return services.BuildServiceProvider();
    }

    private Task<McpJsonRpcResponse?> DispatchAsync(
        ServiceProvider services,
        string argumentsJson,
        CancellationToken cancellationToken = default)
    {
        var context = McpTestFactory.AuthenticatedHttpContext();
        context.RequestServices = services;
        return DispatchAsync(context, argumentsJson, cancellationToken);
    }

    private Task<McpJsonRpcResponse?> DispatchAsAgentAsync(ServiceProvider services, string argumentsJson)
    {
        var context = McpTestFactory.AuthenticatedHttpContext();
        ((ClaimsIdentity)context.User.Identity!).AddClaim(new Claim(ClaimTypes.Role, AgentApprovalRule.AgentRole));
        context.RequestServices = services;
        return DispatchAsync(context, argumentsJson, CancellationToken.None);
    }

    // The context carries the request services the tool resolves.
    private static void AssertProposal(McpJsonRpcResponse? response)
    {
        var result = response!.Result!.Value;
        (result.TryGetProperty("isError", out var isError) && isError.GetBoolean()).Should().BeFalse(result.GetRawText());
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("status").GetString().Should().Be("AwaitingApproval");
        structured.GetProperty("proposalId").GetString().Should().Be(ProposalInvokerStub.ProposalId);
    }

    private static async Task<McpJsonRpcResponse?> DispatchAsync(
        HttpContext context,
        string argumentsJson,
        CancellationToken cancellationToken)
    {
        var surface = new McpDataAccessSurface(
            [new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance)],
            [],
            NullLogger<McpDataAccessSurface>.Instance);

        return await surface.DispatchAsync(
            context,
            new McpJsonRpcRequest
            {
                JsonRpc = "2.0",
                Id = Json("\"ingest-1\""),
                Method = "tools/call",
                Params = Json($$"""
                    {"name":"{{IngestDatasetTool.ToolName}}","arguments":{{argumentsJson}}}
                    """)
            },
            cancellationToken);
    }

    private static ILicenseEntitlementService ActiveLicense(string entitlementKey)
    {
        var license = Substitute.For<ILicenseEntitlementService>();
        license.CheckEntitlement(entitlementKey)
            .Returns(new LicenseEntitlementDecision(
                entitlementKey,
                true,
                HonuaEdition.Enterprise,
                LicenseValidationState.Valid,
                HonuaEdition.Enterprise,
                string.Empty));
        license.CheckEntitlement(GeocodeTool.FailoverEntitlementKey)
            .Returns(new LicenseEntitlementDecision(
                GeocodeTool.FailoverEntitlementKey,
                true,
                HonuaEdition.Enterprise,
                LicenseValidationState.Valid,
                HonuaEdition.Pro,
                string.Empty));
        return license;
    }

    private static ILicenseEntitlementService InactiveLicense(string entitlementKey)
    {
        var license = Substitute.For<ILicenseEntitlementService>();
        license.CheckEntitlement(entitlementKey)
            .Returns(new LicenseEntitlementDecision(
                entitlementKey,
                false,
                HonuaEdition.Community,
                LicenseValidationState.NoLicenseConfigured,
                HonuaEdition.Enterprise,
                $"{entitlementKey} requires an active Enterprise entitlement."));
        return license;
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
