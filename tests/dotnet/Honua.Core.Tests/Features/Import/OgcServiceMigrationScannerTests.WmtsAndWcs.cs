// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcServiceMigrationScannerTests
{
    [UnitTest]
    public async Task ScanSourceAsync_WmtsCustomTileMatrixSetWithWellKnownScaleSet_PopulatesMetadataAndPlansAutomated()
    {
        using var httpClient = new HttpClient(new DelegateHttpHandler(_ => CreateOkResponse(WmtsCustomScaleSetCapabilities)));
        var scanner = CreateStubScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "WMTS",
            ServiceUrl = "https://tiles.example.com/wmts",
            Version = "1.0.0",
            TimeoutSeconds = 10
        });

        var tms = artifact.ExternalDependencies.Should().ContainSingle(d => d.Kind == "tile-matrix-set").Subject;
        tms.Name.Should().Be("default028mm");
        tms.Metadata.Should().ContainKey("wellKnownScaleSet")
            .WhoseValue.Should().Be("urn:ogc:def:wkss:OGC:1.0:GoogleMapsCompatible");

        var plan = OgcWmtsMigrationPlanner.Plan(artifact, "service:wmts");
        plan.Entries.Should().ContainSingle(e => e.Category == "tile-set" && e.Name == "default028mm")
            .Which.AutomationStatus.Should().Be(MigrationFidelityAutomationStatuses.Automated);
    }

    [UnitTest]
    public async Task ScanSourceAsync_Wcs11Capabilities_RequestsDescribeCoverageWithIdentifiersParameter()
    {
        var requestedUris = new List<Uri>();
        using var httpClient = new HttpClient(new DelegateHttpHandler(request =>
        {
            requestedUris.Add(request.RequestUri!);
            var payload = request.RequestUri!.Query.Contains("DescribeCoverage", StringComparison.OrdinalIgnoreCase)
                ? WcsDescribeCoverage
                : Wcs11Capabilities;
            return CreateOkResponse(payload);
        }));
        var scanner = CreateStubScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "WCS",
            ServiceUrl = "https://example.com/geoserver/wcs",
            Version = "1.1.1",
            TimeoutSeconds = 10
        });

        artifact.ScanCompleteness.Status.Should().Be("complete");
        var describeUri = requestedUris.Should().ContainSingle(uri =>
            uri.Query.Contains("DescribeCoverage", StringComparison.OrdinalIgnoreCase)).Subject;
        describeUri.Query.Should().Contain("identifiers=nurc%3Atemperature");
        describeUri.Query.Should().NotContain("coverage=");
        describeUri.Query.Should().NotContain("coverageId=");
    }

    [UnitTest]
    public async Task ScanSourceAsync_WcsDescribeCoverageFailure_LogsWarningWithSanitizedUrl()
    {
        var logger = new CapturingScannerLogger();
        var failure = new HttpRequestException("upstream failure");
        using var httpClient = new HttpClient(new DelegateHttpHandler(request =>
            request.RequestUri!.Query.Contains("DescribeCoverage", StringComparison.OrdinalIgnoreCase)
                ? Task.FromException<HttpResponseMessage>(failure)
                : CreateOkResponse(WcsCapabilities)));
        var scanner = CreateStubScanner(httpClient, logger);

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "WCS",
            ServiceUrl = "https://example.com/geoserver/wcs?token=super-secret-value",
            Version = "2.0.1",
            TimeoutSeconds = 10
        });

        artifact.ScanCompleteness.Status.Should().Be("partial");
        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning &&
            entry.Exception == failure &&
            entry.Message.Contains("nurc:temperature", StringComparison.Ordinal) &&
            entry.Message.Contains("https://example.com/geoserver/wcs", StringComparison.Ordinal) &&
            !entry.Message.Contains("super-secret-value", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task ScanSourceAsync_WfsDescribeFeatureTypeLoop_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        var describeCalls = 0;
        using var httpClient = new HttpClient(new DelegateHttpHandler(request =>
        {
            if (!request.RequestUri!.Query.Contains("DescribeFeatureType", StringComparison.OrdinalIgnoreCase))
            {
                return CreateOkResponse(TwoLayerWfsCapabilities);
            }

            describeCalls++;
            cts.Cancel();
            return Task.FromException<HttpResponseMessage>(new TaskCanceledException("cancelled", null, cts.Token));
        }));
        var scanner = CreateStubScanner(httpClient);

        var act = () => scanner.ScanSourceAsync(
            new OgcServiceScanRequest
            {
                ServiceType = "WFS",
                ServiceUrl = "https://example.com/geoserver/wfs",
                Version = "2.0.0",
                TimeoutSeconds = 10
            },
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        describeCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task ScanSourceAsync_WcsDescribeCoverageLoop_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        var describeCalls = 0;
        using var httpClient = new HttpClient(new DelegateHttpHandler(request =>
        {
            if (!request.RequestUri!.Query.Contains("DescribeCoverage", StringComparison.OrdinalIgnoreCase))
            {
                return CreateOkResponse(TwoCoverageWcsCapabilities);
            }

            describeCalls++;
            cts.Cancel();
            return Task.FromException<HttpResponseMessage>(new TaskCanceledException("cancelled", null, cts.Token));
        }));
        var scanner = CreateStubScanner(httpClient);

        var act = () => scanner.ScanSourceAsync(
            new OgcServiceScanRequest
            {
                ServiceType = "WCS",
                ServiceUrl = "https://example.com/geoserver/wcs",
                Version = "2.0.1",
                TimeoutSeconds = 10
            },
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        describeCalls.Should().Be(1);
    }

    private static OgcServiceMigrationScanner CreateStubScanner(
        HttpClient httpClient,
        ILogger<OgcServiceMigrationScanner>? logger = null)
        => new(
            httpClient,
            new StubCrsRegistry(),
            logger ?? NullLogger<OgcServiceMigrationScanner>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

    private static Task<HttpResponseMessage> CreateOkResponse(string payload)
        => Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload)
        });

    private sealed class StubCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    private sealed class CapturingScannerLogger : ILogger<OgcServiceMigrationScanner>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private const string WmtsCustomScaleSetCapabilities = """
        <Capabilities xmlns="http://www.opengis.net/wmts/1.0" xmlns:ows="http://www.opengis.net/ows/1.1" version="1.0.0">
          <ows:ServiceIdentification><ows:Title>Custom Grid WMTS</ows:Title></ows:ServiceIdentification>
          <Contents>
            <Layer>
              <ows:Identifier>topp:states</ows:Identifier>
              <TileMatrixSetLink><TileMatrixSet>default028mm</TileMatrixSet></TileMatrixSetLink>
            </Layer>
            <TileMatrixSet>
              <ows:Identifier>default028mm</ows:Identifier>
              <WellKnownScaleSet>urn:ogc:def:wkss:OGC:1.0:GoogleMapsCompatible</WellKnownScaleSet>
            </TileMatrixSet>
          </Contents>
        </Capabilities>
        """;

    private const string Wcs11Capabilities = """
        <wcs:Capabilities xmlns:wcs="http://www.opengis.net/wcs/1.1.1" xmlns:ows="http://www.opengis.net/ows/1.1" version="1.1.1">
          <ows:ServiceIdentification><ows:Title>WCS 1.1 Service</ows:Title></ows:ServiceIdentification>
          <wcs:Contents>
            <wcs:CoverageSummary><wcs:Identifier>nurc:temperature</wcs:Identifier></wcs:CoverageSummary>
          </wcs:Contents>
        </wcs:Capabilities>
        """;

    private const string TwoLayerWfsCapabilities = """
        <wfs:WFS_Capabilities xmlns:wfs="http://www.opengis.net/wfs/2.0" version="2.0.0">
          <wfs:FeatureTypeList>
            <wfs:FeatureType><wfs:Name>topp:first</wfs:Name></wfs:FeatureType>
            <wfs:FeatureType><wfs:Name>topp:second</wfs:Name></wfs:FeatureType>
          </wfs:FeatureTypeList>
        </wfs:WFS_Capabilities>
        """;

    private const string TwoCoverageWcsCapabilities = """
        <wcs:Capabilities xmlns:wcs="http://www.opengis.net/wcs/2.0" version="2.0.1">
          <wcs:Contents>
            <wcs:CoverageSummary><wcs:CoverageId>cov:first</wcs:CoverageId></wcs:CoverageSummary>
            <wcs:CoverageSummary><wcs:CoverageId>cov:second</wcs:CoverageId></wcs:CoverageSummary>
          </wcs:Contents>
        </wcs:Capabilities>
        """;
}
