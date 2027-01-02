// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed class OgcApiFeaturesMigrationScannerTruncationAndTimeoutTests
{
    [UnitTest]
    public async Task ScanSourceAsync_MoreThanMaxCollections_ReportsTruncationAndOmittedCount()
    {
        var collectionIds = Enumerable.Range(1, 105)
            .Select(static i => string.Create(CultureInfo.InvariantCulture, $"layer-{i:D3}"))
            .ToArray();
        using var handler = new MultiCollectionOgcHandler(collectionIds);
        using var client = new HttpClient(handler);
        var scanner = CreateScanner(client, new ManualTimeProvider());

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/ogcapi/"
        });

        artifact.Resources.Should().HaveCount(100);
        artifact.ScanCompleteness.Status.Should().Be("partial");
        artifact.ScanCompleteness.Warnings.Should().Contain(w =>
            w.Contains("(100)", StringComparison.Ordinal)
            && w.Contains("5 of 105", StringComparison.Ordinal));
        artifact.ScanCompleteness.MissingArtifacts.Should().Contain("collections:truncated:5");
        artifact.OverallCompatibility.Level.Should().Be("partial");
    }

    [UnitTest]
    public async Task ScanSourceAsync_MidScanTimeout_StopsWithoutFalseVerdictsAndReportsTimeout()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        using var handler = new MultiCollectionOgcHandler(
            ["c1", "c2", "c3"],
            onRequest: (path, token) =>
            {
                if (path.Contains("/collections/c2/", StringComparison.Ordinal))
                {
                    clock.Advance(TimeSpan.FromSeconds(31));
                    token.ThrowIfCancellationRequested();
                }

                return null;
            });
        using var client = new HttpClient(handler);
        var scanner = CreateScanner(client, clock);

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/ogcapi/",
            TimeoutSeconds = 30
        });

        artifact.Resources.Select(static r => r.Name).Should().Equal("c1");
        artifact.Resources.Single().Compatibility.Level.Should().Be("compatible");
        artifact.ScanCompleteness.Status.Should().Be("partial");
        artifact.ScanCompleteness.Warnings.Should().Contain(w =>
            w.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            && w.Contains("1 of 3", StringComparison.Ordinal));
        artifact.ScanCompleteness.MissingArtifacts.Should().Contain("collections:timed-out");
        artifact.OverallCompatibility.ManualSteps.Should().Contain(step => step.Contains("maxCollections", StringComparison.Ordinal));
        artifact.ScanCompleteness.MissingArtifacts.Should().Contain("collection:c2");
        artifact.ScanCompleteness.MissingArtifacts.Should().Contain("collection:c3");
        artifact.OverallCompatibility.Level.Should().Be("partial");
        handler.RequestedPaths.Should().NotContain(path => path.Contains("/collections/c3/", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task ScanSourceAsync_PerRequestItemsProbeTimeout_ReportsTimeoutWarning()
    {
        using var handler = new MultiCollectionOgcHandler(
            ["roads"],
            onRequest: (path, _) => path.Contains("/items", StringComparison.Ordinal)
                ? throw new TaskCanceledException("simulated per-request http timeout")
                : null);
        using var client = new HttpClient(handler);
        var scanner = CreateScanner(client, new ManualTimeProvider());

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/ogcapi/"
        });

        artifact.Resources.Should().ContainSingle(r => r.Name == "roads");
        artifact.ScanCompleteness.Status.Should().Be("partial");
        artifact.ScanCompleteness.Warnings.Should().Contain(w =>
            w.Contains("Timed out", StringComparison.OrdinalIgnoreCase)
            && w.Contains("roads", StringComparison.Ordinal));
        artifact.ScanCompleteness.MissingArtifacts.Should().Contain("items:roads");
        artifact.OverallCompatibility.ManualSteps.Should().Contain(step => step.Contains("answers faster", StringComparison.Ordinal));
        artifact.OverallCompatibility.ManualSteps.Should().NotContain(step => step.Contains("maxCollections", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task ScanSourceAsync_CollectionsWithinLimitAndTimeout_ReportsCompleteAndCompatible()
    {
        using var handler = new MultiCollectionOgcHandler(["alpha", "bravo"]);
        using var client = new HttpClient(handler);
        var scanner = CreateScanner(client, new ManualTimeProvider());

        var artifact = await scanner.ScanSourceAsync(new OgcApiFeaturesScanRequest
        {
            ServiceUrl = "https://demo.example/ogcapi/"
        });

        artifact.Resources.Select(static r => r.Name).Should().Equal("alpha", "bravo");
        artifact.ScanCompleteness.Status.Should().Be("complete");
        artifact.ScanCompleteness.Warnings.Should().BeEmpty();
        artifact.ScanCompleteness.MissingArtifacts.Should().BeEmpty();
        artifact.OverallCompatibility.Level.Should().Be("compatible");
    }

    private static OgcApiFeaturesMigrationScanner CreateScanner(HttpClient client, TimeProvider clock)
        => new(
            client,
            NullLogger<OgcApiFeaturesMigrationScanner>.Instance,
            static (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }))
        {
            TimeProvider = clock
        };

    private sealed class MultiCollectionOgcHandler(
        string[] collectionIds,
        Func<string, CancellationToken, HttpResponseMessage?>? onRequest = null) : HttpMessageHandler
    {
        public List<string> RequestedPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            RequestedPaths.Add(path);
            if (onRequest?.Invoke(path, cancellationToken) is { } overrideResponse)
            {
                return Task.FromResult(overrideResponse);
            }

            var json = ResolveJson(path);
            return Task.FromResult<HttpResponseMessage>(json is null
                ? new CallerOwnedHttpResponseMessage(HttpStatusCode.NotFound)
                : new CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
        }

        private const string LandingJson = """
            {
              "title": "Demo OGC",
              "links": [
                { "rel": "conformance", "href": "https://demo.example/ogcapi/conformance", "type": "application/json" },
                { "rel": "data", "href": "https://demo.example/ogcapi/collections", "type": "application/json" }
              ]
            }
            """;

        private const string ConformanceJson = """
            {
              "conformsTo": [
                "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core",
                "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/geojson"
              ]
            }
            """;

        private const string SchemaJson = """{ "type": "object", "properties": { "name": { "type": "string" } } }""";

        private const string ItemsJson = """
            {
              "type": "FeatureCollection",
              "numberMatched": 1,
              "links": [{ "rel": "next", "href": "https://demo.example/ogcapi/next", "type": "application/geo+json" }],
              "features": [{ "type": "Feature", "id": "1", "geometry": { "type": "Point", "coordinates": [0, 0] }, "properties": { "name": "a" } }]
            }
            """;

        private string? ResolveJson(string path) => path switch
        {
            "/ogcapi/" => LandingJson,
            "/ogcapi/conformance" => ConformanceJson,
            "/ogcapi/collections" => BuildCollectionsJson(),
            _ when path.EndsWith("/queryables", StringComparison.Ordinal) || path.EndsWith("/schema", StringComparison.Ordinal) => SchemaJson,
            _ when path.Contains("/items", StringComparison.Ordinal) => ItemsJson,
            _ => null
        };

        private string BuildCollectionsJson()
        {
            var entries = collectionIds.Select(static id => $$"""
                {
                  "id": "{{id}}",
                  "title": "{{id}}",
                  "storageCrs": "http://www.opengis.net/def/crs/OGC/1.3/CRS84",
                  "crs": ["http://www.opengis.net/def/crs/EPSG/0/4326"],
                  "links": [
                    { "rel": "items", "href": "https://demo.example/ogcapi/collections/{{id}}/items", "type": "application/geo+json" },
                    { "rel": "queryables", "href": "https://demo.example/ogcapi/collections/{{id}}/queryables", "type": "application/schema+json" },
                    { "rel": "describedby", "href": "https://demo.example/ogcapi/collections/{{id}}/schema", "type": "application/schema+json" }
                  ]
                }
                """);
            return $"{{\"collections\":[{string.Join(",", entries)}]}}";
        }
    }
}
