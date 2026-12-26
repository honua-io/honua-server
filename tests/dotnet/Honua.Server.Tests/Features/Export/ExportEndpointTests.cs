// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Io.Export;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Export;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class ExportEndpointTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    // One default host per class: its cases only read. Cases that replace services build their own.
    private readonly HttpClient _client = fixture.Client;

    [IntegrationTheory]
    [InlineData("gpx")]
    [InlineData("kml")]
    [InlineData("gml")]
    [InlineData("wkt")]
    [InlineData("filegdb")]
    [InlineData("flatgeobuf")]
    [InlineData("geoservicesjson")]
    [InlineData("wkb")]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_DeclaredWriterGap_RejectsBeforeLayerLookup(string format)
    {
        var registry = new CapabilityRegistry();
        var descriptor = registry.Find($"format.write.{format}");
        descriptor.Should().NotBeNull();
        descriptor!.ImplementationStatus.Should().Be(CapabilityImplementationStatus.KnownGap);
        registry.Resolve(descriptor.Id, CapabilityGateContext.Default).Enabled.Should().BeFalse();
        var response = await _client.GetAsync($"/api/v1/admin/services/nonexistent/layers/0/export?format={format}");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("detail").GetString().Should()
            .Be($"Invalid export format '{format}'. Valid formats: csv, geojson, shapefile, gpkg, geoparquet, geoparquet-1.1");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_MissingFormat_Returns400WithValidFormats()
    {
        var response = await _client.GetAsync("/api/v1/admin/services/nonexistent/layers/0/export");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("detail").GetString().Should()
            .Be("Invalid export format ''. Valid formats: csv, geojson, shapefile, gpkg, geoparquet, geoparquet-1.1");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_CsvFormat_ReturnsValidCsvWithWktGeometry()
    {
        var response = await _client.GetAsync(
            "/api/v1/admin/services/test/layers/0/export?format=csv");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/csv");
        response.Content.Headers.ContentDisposition?.FileName.Should().Contain("test_");

        var content = await response.Content.ReadAsStringAsync();
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // Must have header + data rows
        lines.Length.Should().BeGreaterThanOrEqualTo(2);

        // Header must contain WKT column
        lines[0].Should().Contain("WKT");

        // Data rows should contain POINT geometry as WKT
        lines[1].Should().Contain("POINT");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_GeoJsonFormat_ReturnsValidRfc7946FeatureCollection()
    {
        var registry = new CapabilityRegistry();
        var descriptor = registry.Find("format.write.geojson");
        descriptor.Should().NotBeNull();
        descriptor!.ImplementationStatus.Should().Be(CapabilityImplementationStatus.Served);
        registry.Resolve(descriptor.Id, CapabilityGateContext.Default).Enabled.Should().BeTrue();

        var response = await _client.GetAsync(
            "/api/v1/admin/services/test/layers/0/export?format=geojson");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/geo+json");
        response.Content.Headers.ContentDisposition?.FileName.Should().Contain("test_").And.EndWith(".geojson");
        response.Headers.GetValues("Content-Crs").Should().ContainSingle()
            .Which.Should().Be("<http://www.opengis.net/def/crs/OGC/1.3/CRS84>");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("type").GetString().Should().Be("FeatureCollection");
        root.TryGetProperty("crs", out _).Should().BeFalse();

        var features = root.GetProperty("features").EnumerateArray().ToArray();
        features.Should().NotBeEmpty();
        features[0].GetProperty("type").GetString().Should().Be("Feature");
        features[0].GetProperty("geometry").GetProperty("type").GetString().Should().Be("Point");
        features[0].GetProperty("properties").ValueKind.Should().Be(JsonValueKind.Object);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_GeoJsonFormatWithOutSr_ReportsRequestedContentCrs()
    {
        var response = await _client.GetAsync(
            "/api/v1/admin/services/test/layers/0/export?format=geojson&outSR=3857");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/geo+json");
        response.Headers.GetValues("Content-Crs").Should().ContainSingle()
            .Which.Should().Be("<http://www.opengis.net/def/crs/EPSG/0/3857>");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("type").GetString().Should().Be("FeatureCollection");
        root.GetProperty("features").GetArrayLength().Should().BeGreaterThanOrEqualTo(1);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_ShapefileFormat_ReturnsValidZipWithComponents()
    {
        var response = await _client.GetAsync(
            "/api/v1/admin/services/test/layers/0/export?format=shapefile");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/zip");

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        var entryNames = zip.Entries.Select(e => Path.GetExtension(e.Name).ToLowerInvariant()).ToList();

        // Shapefile must contain .shp, .shx, .dbf at minimum
        entryNames.Should().Contain(".shp");
        entryNames.Should().Contain(".shx");
        entryNames.Should().Contain(".dbf");

        // This assertion pointedly stopped before .prj, and the endpoint DOES
        // resolve the CRS WKT from the registry before writing (ExportEndpoints.WriteShapefile-
        // ResponseAsync). A shapefile shipped without its .prj is a CRS-less file, so a regression
        // that dropped the sidecar — or a registry lookup that started returning null — would have
        // been invisible.
        entryNames.Should().Contain(".prj", "an exported shapefile must carry its CRS sidecar");
        var prj = zip.Entries.Single(entry => entry.Name.EndsWith(".prj", StringComparison.OrdinalIgnoreCase));
        using var prjReader = new StreamReader(prj.Open());
        var prjWkt = await prjReader.ReadToEndAsync();
        prjWkt.Should().NotBeNullOrWhiteSpace("an empty .prj declares no CRS at all");
        prjWkt.Should().StartWith("GEOGCS", "the seeded layer is geographic WGS 84");
        prjWkt.Should().Contain("4326");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_GeoPackageFormat_ReturnsValidGpkg()
    {
        var response = await _client.GetAsync(
            "/api/v1/admin/services/test/layers/0/export?format=gpkg");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/geopackage+sqlite3");

        // Save to temp file and verify it's a valid SQLite/GeoPackage database
        var bytes = await response.Content.ReadAsByteArrayAsync();
        // False positive: the second segment is a generated relative filename, never absolute.
        var tempPath = Path.Join(Path.GetTempPath(), $"test-export-{Guid.NewGuid():N}.gpkg");

        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes);

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = tempPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();

            // Verify GeoPackage metadata tables exist
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM gpkg_contents WHERE data_type = 'features'";
            var count = await cmd.ExecuteScalarAsync();
            Convert.ToInt64(count, System.Globalization.CultureInfo.InvariantCulture).Should().BeGreaterOrEqualTo(1);

            // Verify feature data was written
            cmd.CommandText = "SELECT COUNT(*) FROM features";
            var featureCount = await cmd.ExecuteScalarAsync();
            Convert.ToInt64(featureCount, System.Globalization.CultureInfo.InvariantCulture).Should().BeGreaterOrEqualTo(1);

            // Two COUNT(*) queries passed on a file whose every geometry blob
            // was garbage and whose CRS was unrecorded. Assert the CRS the GeoPackage
            // specification requires in each of its three places, and decode one geometry.
            cmd.CommandText = "SELECT srs_id FROM gpkg_contents WHERE table_name = 'features'";
            Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)
                .Should().Be(4326);
            cmd.CommandText = "SELECT srs_id FROM gpkg_geometry_columns WHERE table_name = 'features'";
            Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)
                .Should().Be(4326);
            cmd.CommandText = "SELECT COUNT(*) FROM gpkg_spatial_ref_sys WHERE srs_id = 4326";
            Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)
                .Should().Be(1, "the layer's CRS must be declared in gpkg_spatial_ref_sys");

            cmd.CommandText = "SELECT geom FROM features WHERE geom IS NOT NULL LIMIT 1";
            var blob = (byte[])(await cmd.ExecuteScalarAsync())!;
            blob.Length.Should().BeGreaterThan(8);
            blob[0].Should().Be((byte)'G', "a GeoPackage geometry blob starts with the GP magic");
            blob[1].Should().Be((byte)'P');
            System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(4))
                .Should().Be(4326, "the blob header carries the geometry's SRID");
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_WithWhereClause_ReturnsFilteredFeatures()
    {
        var response = await _client.GetAsync(
            "/api/v1/admin/services/test/layers/0/export?format=csv&where=name%3D%27Test%20Feature%27");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // Should have header + filtered results (at least 1 matching feature)
        lines.Length.Should().BeGreaterThanOrEqualTo(2);

        // The content should contain the filtered feature name
        content.Should().Contain("Test Feature");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_WithBbox_ReturnsSpatiallyFilteredFeatures()
    {
        // Bbox covering the test data area around San Francisco
        var response = await _client.GetAsync(
            "/api/v1/admin/services/test/layers/0/export?format=csv&bbox=-123,37,-122,38");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // Should have header + features within the bbox
        lines.Length.Should().BeGreaterThanOrEqualTo(2);
    }

    [Trait("Category", "Integration")]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    [Theory]
    [InlineData("not-a-bbox")]
    [InlineData("-123,37,-122")]
    [InlineData("-123,37,-122,NaN")]
    [InlineData("-122,37,-123,38")]
    public async Task Export_WithInvalidBbox_Returns400ValidationError(string bbox)
    {
        var response = await _client.GetAsync(
            $"/api/v1/admin/services/test/layers/0/export?format=csv&bbox={Uri.EscapeDataString(bbox)}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("Invalid bbox parameter");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_WithOutFields_ReturnsSelectedAttributes()
    {
        var response = await _client.GetAsync(
            "/api/v1/admin/services/test/layers/0/export?format=csv&outFields=name");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // Header should only contain the requested field plus WKT
        var header = lines[0];
        header.Should().Contain("name");
        header.Should().Contain("WKT");
        // Should NOT contain other fields
        header.Should().NotContain("description");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_WithOutFields_PushesProjectionIntoStreamingQuery()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader
            .CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(0L);

        FeatureQuery? streamedQuery = null;
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore
            .StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                streamedQuery = call.ArgAt<FeatureQuery>(1);
                return EmptyFeatureStream();
            });

        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IFeatureReader>();
                services.AddSingleton(featureReader);
                services.RemoveAll<IStreamingFeatureStore>();
                services.AddSingleton(streamingStore);
            });

        await fixture.InitializeAsync();
        try
        {
            var response = await fixture.Client.GetAsync(
                "/api/v1/admin/services/test/layers/0/export?format=csv&outFields=name");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            streamedQuery.Should().NotBeNull();
            streamedQuery!.Value.OutFields.Should().NotBeNull();
            streamedQuery.Value.OutFields!.Value.Should().ContainSingle().Which.Should().Be("name");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_DirectStream_UsesQueuedExportStatementBudget()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader
            .CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(0L);

        FeatureQuery? streamedQuery = null;
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore
            .StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                streamedQuery = call.ArgAt<FeatureQuery>(1);
                return EmptyFeatureStream();
            });

        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IFeatureReader>();
                services.AddSingleton(featureReader);
                services.RemoveAll<IStreamingFeatureStore>();
                services.AddSingleton(streamingStore);
            });

        await fixture.InitializeAsync();
        try
        {
            var response = await fixture.Client.GetAsync(
                "/api/v1/admin/services/test/layers/0/export?format=csv");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            streamedQuery.Should().NotBeNull();
            streamedQuery!.Value.StatementBudget.Should().Be(JobTimeoutPolicy.LongRunning.MaxDuration);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_WithOutSR_ReprojectsCoordinates()
    {
        // Request output in Web Mercator (3857) — default data is in 4326
        var response = await _client.GetAsync(
            "/api/v1/admin/services/test/layers/0/export?format=csv&outSR=3857");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        lines.Length.Should().BeGreaterThanOrEqualTo(2);

        // Web Mercator coordinates should be large numbers (millions), not lat/lon ranges
        // WKT column should contain reprojected coordinates
        var dataLine = lines[1];
        dataLine.Should().Contain("POINT");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_InvalidFormat_Returns400()
    {
        var response = await _client.GetAsync(
            "/api/v1/admin/services/test/layers/0/export?format=invalid");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_NonExistentLayer_Returns404()
    {
        var response = await _client.GetAsync(
            "/api/v1/admin/services/test/layers/999/export?format=csv");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_AsyncProgressPersistenceFails_DoesNotQueueHeadlessBackgroundJob()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader
            .CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(50_001L);

        var progressStore = Substitute.For<IUniversalProgressStore>();
        progressStore
            .When(store => store.SetProgressAsync(
                Arg.Any<string>(),
                Arg.Any<IOperationProgress>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("Simulated progress-store failure."));

        var cloudStorage = Substitute.For<ICloudFileStorage>();
        var jobStore = new InMemoryExecutionJobStore();
        var jobQueue = Substitute.For<IJobQueue>();

        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IFeatureReader>();
                services.AddSingleton(featureReader);
                services.RemoveAll<ICloudFileStorage>();
                services.AddSingleton(cloudStorage);
                services.RemoveAll<IExportJobService>();
                services.AddSingleton<IExportJobService>(
                    new ExportJobService(progressStore, NullLogger<ExportJobService>.Instance, jobStore, jobQueue));
            });

        await fixture.InitializeAsync();
        try
        {
            var response = await fixture.Client.GetAsync(
                "/api/v1/admin/services/test/layers/0/export?format=csv");

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            (await jobStore.QueryAsync(new ExecutionJobQuery())).Items.Should().BeEmpty();
            await jobQueue.DidNotReceiveWithAnyArgs().EnqueueAsync(default!);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_AsyncSubmission_CapturesResolvedTenantAndProjection()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(50_001L);
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("tenant-export");
        var jobs = new CapturingExportJobService();
        var fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IFeatureReader>();
            services.AddSingleton(reader);
            services.RemoveAll<ITenantContext>();
            services.AddSingleton(tenant);
            services.RemoveAll<IExportJobService>();
            services.AddSingleton<IExportJobService>(jobs);
            services.RemoveAll<ICloudFileStorage>();
            services.AddSingleton(Substitute.For<ICloudFileStorage>());
        });
        await fixture.InitializeAsync();
        try
        {
            using var response = await fixture.Client.GetAsync(
                "/api/v1/admin/services/test/layers/0/export?format=csv&outFields=name");

            response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
            jobs.Job.Should().NotBeNull();
            jobs.Job!.Submitter.Should().NotBeNull();
            jobs.Job.Submitter!.TenantId.Should().Be("tenant-export");
            jobs.Job.Query.OutFields!.Value.Should().Equal("name");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private sealed class CapturingExportJobService : IExportJobService
    {
        public ExportJob? Job { get; private set; }

        public Task<string> StartAsync(ExportJob job, CancellationToken cancellationToken = default)
        {
            Job = job;
            return Task.FromResult(job.JobId);
        }
    }

    private static async IAsyncEnumerable<Feature> EmptyFeatureStream(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.CompletedTask;
        yield break;
    }
}
