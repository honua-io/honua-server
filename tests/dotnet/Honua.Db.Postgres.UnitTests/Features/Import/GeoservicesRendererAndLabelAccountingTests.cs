// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoservicesRendererAndLabelAccountingTests
{
    private const string ServiceUrl = "https://example.com/arcgis/rest/services/Styling/FeatureServer";
    private const string FirstLayerId = "resource:Styling:layer:0";
    private const string SecondLayerId = "resource:Styling:layer:1";

    [Fact]
    public async Task ScannedService_WithLargeUniqueValueAndClassBreaksRenderers_EscalatesToManualReview()
    {
        var uniqueInfos = string.Join(",", Enumerable.Range(0, 12).Select(i => $$"""{"value":"C{{i}}"}"""));
        var breakInfos = string.Join(",", Enumerable.Range(0, 11).Select(i => $$"""{"classMaxValue":{{(i + 1) * 10}}}"""));
        var responses = CreateServiceResponses(
            ("Zones", $$"""{"renderer":{"type":"uniqueValue","field1":"ZONE","uniqueValueInfos":[{{uniqueInfos}}]}}"""),
            ("Density", $$"""{"renderer":{"type":"classBreaks","field":"DENS","classBreakInfos":[{{breakInfos}}]}}"""));

        var (inventory, manifest) = await ScanAndTranslateAsync(responses);

        inventory.Styles.Single(style => style.Id == "renderer:Styling:0")
            .Metadata.Should().Contain("uniqueValueInfoCount", "12");
        inventory.Styles.Single(style => style.Id == "renderer:Styling:1")
            .Metadata.Should().Contain("classBreakInfoCount", "11");

        var uniqueDiagnostic = GetSingleRendererDiagnostic(manifest, FirstLayerId);
        uniqueDiagnostic.CategoryCount.Should().Be(12);
        uniqueDiagnostic.Classification.Should().Be(MigrationManifestRendererClassifications.ManualReview);
        uniqueDiagnostic.SuggestedTargetStyleId.Should().BeNull();
        uniqueDiagnostic.Reason.Should().Contain("12 categories");

        var breaksDiagnostic = GetSingleRendererDiagnostic(manifest, SecondLayerId);
        breaksDiagnostic.CategoryCount.Should().Be(11);
        breaksDiagnostic.Classification.Should().Be(MigrationManifestRendererClassifications.ManualReview);
        breaksDiagnostic.SuggestedTargetStyleId.Should().BeNull();
        breaksDiagnostic.Reason.Should().Contain("11 breaks");
    }

    [Fact]
    public async Task ScannedService_WithSimpleRendererComplexExpression_DetectsComplexExpressionAndClassifiesAsAssisted()
    {
        var responses = CreateServiceResponses(
            ("Parcels", """{"renderer":{"type":"simple","valueExpression":"$feature.POP / $feature.AREA"}}"""),
            ("Markers", """{"renderer":{"type":"simple","visualVariables":[{"type":"sizeInfo","valueExpression":"$feature.MAG * 2"}]}}"""));

        var (inventory, manifest) = await ScanAndTranslateAsync(responses);

        inventory.Styles.Single(style => style.Id == "renderer:Styling:0")
            .Metadata.Should().Contain("hasComplexExpression", "true");
        inventory.Styles.Single(style => style.Id == "renderer:Styling:1")
            .Metadata.Should().Contain("hasComplexExpression", "true");

        var valueExprDiagnostic = GetSingleRendererDiagnostic(manifest, FirstLayerId);
        valueExprDiagnostic.Classification.Should().Be(MigrationManifestRendererClassifications.Assisted);
        valueExprDiagnostic.Reason.Should().Contain("complex expression");

        var visualVarDiagnostic = GetSingleRendererDiagnostic(manifest, SecondLayerId);
        visualVarDiagnostic.Classification.Should().Be(MigrationManifestRendererClassifications.Assisted);
        visualVarDiagnostic.Reason.Should().Contain("complex expression");
    }

    [Fact]
    public async Task ScannedService_WithLabelClassesAndUnsupportedScriptingEngine_AccountsLabelClassesAndBlocks()
    {
        var responses = CreateServiceResponses(
            ("Roads", """
                {
                  "renderer":{"type":"simple"},
                  "labelingInfo":[
                    {"labelExpression":"[NAME]"},
                    {"labelExpressionInfo":{"expression":"$feature.NAME + ' (' + $feature.ID + ')'"}},
                    {"labelExpression":"[NAME] & vbCrLf & [STATUS]","expressionEngine":"VBScript"}
                  ]
                }
                """));

        var (_, manifest) = await ScanAndTranslateAsync(responses);

        var labelDiagnostics = manifest.TargetResources
            .Single(resource => resource.SourceResourceId == FirstLayerId)
            .LabelClassDiagnostics;
        labelDiagnostics.Should().HaveCount(3);
        labelDiagnostics[0].Classification.Should().Be(MigrationManifestLabelClassClassifications.Automated);
        labelDiagnostics[1].ExpressionEngine.Should().Be("Arcade");
        labelDiagnostics[1].Classification.Should().Be(MigrationManifestLabelClassClassifications.Assisted);
        labelDiagnostics[2].ExpressionEngine.Should().Be("VBScript");
        labelDiagnostics[2].Classification.Should().Be(MigrationManifestLabelClassClassifications.Unsupported);

        var report = MigrationServiceConstructAccountant.Account(
            manifest,
            [new MigrationConstructSelection { SourceResourceId = FirstLayerId, TargetTable = "public.roads" }]);

        report.IsBlocking.Should().BeTrue();
        report.Differences.Should().Contain(difference =>
            difference.Code == MigrationFidelityDifferenceCodes.ConstructUnsupported &&
            difference.Severity == MigrationFidelityDifferenceSeverities.Blocking &&
            difference.Subject == "renderer:Styling:0:label-class:2" &&
            difference.Actual!.Contains("expression-engine:VBScript", StringComparison.Ordinal));
        report.Entries.Should().Contain(entry =>
            entry.SourceId == "renderer:Styling:0:label-class:0" &&
            entry.Disposition == MigrationConstructDispositions.Migrated);
        report.Entries.Should().Contain(entry =>
            entry.SourceId == "renderer:Styling:0:label-class:1" &&
            entry.Disposition == MigrationConstructDispositions.Review);
        report.Entries.Should().Contain(entry =>
            entry.SourceId == "renderer:Styling:0:label-class:2" &&
            entry.Disposition == MigrationConstructDispositions.Blocker);
    }

    private static MigrationManifestRendererDiagnostic GetSingleRendererDiagnostic(
        MigrationManifestArtifact manifest,
        string sourceResourceId)
        => manifest.TargetResources
            .Single(resource => resource.SourceResourceId == sourceResourceId)
            .RendererDiagnostics.Should().ContainSingle().Subject;

    private static Dictionary<string, string> CreateServiceResponses(params (string Name, string DrawingInfoJson)[] layers)
    {
        var layerEntries = string.Join(",", layers.Select((layer, id) => $$"""{"id":{{id}},"name":"{{layer.Name}}"}"""));
        var responses = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/arcgis/rest/services/Styling/FeatureServer?f=json"] = $$"""
                {"currentVersion":11.2,"serviceDescription":"Styling","capabilities":"Query","layers":[{{layerEntries}}]}
                """
        };

        for (var id = 0; id < layers.Length; id++)
        {
            var (name, drawingInfoJson) = layers[id];
            responses[$"/arcgis/rest/services/Styling/FeatureServer/{id}?f=json"] = $$"""
                {"id":{{id}},"name":"{{name}}","geometryType":"esriGeometryPolygon","capabilities":"Query",
                 "spatialReference":{"wkid":3857},"drawingInfo":{{drawingInfoJson}},
                 "fields":[{"name":"OBJECTID","type":"esriFieldTypeOID"},{"name":"NAME","type":"esriFieldTypeString"}]}
                """;
            responses[$"/arcgis/rest/services/Styling/FeatureServer/{id}/query?where=1%3D1&returnCountOnly=true&f=json"] =
                """{"count":10}""";
        }

        return responses;
    }

    private static async Task<(MigrationSourceInventoryArtifact Inventory, MigrationManifestArtifact Manifest)>
        ScanAndTranslateAsync(IReadOnlyDictionary<string, string> responses)
    {
        using var handler = new FixtureHttpHandler(responses);
        using var httpClient = new HttpClient(handler);
        var restClient = new GeoServicesRestClient(
            httpClient,
            NullLogger<GeoServicesRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var service = new GeoservicesImportService(
            restClient,
            new UnusedConnectionProvider(),
            new WebMercatorCrsRegistry(),
            new GeoServicesConstructCapabilityRegistry(GeoServicesConstructCapabilityRegistry.BuiltInDescriptors),
            NullLogger<GeoservicesImportService>.Instance,
            new GeoservicesLayerPublicationService(NullLogger<GeoservicesLayerPublicationService>.Instance));

        var inventory = await service.ScanSourceAsync(new GeoservicesDiscoveryRequest
        {
            ServiceUrl = ServiceUrl,
            TimeoutSeconds = 5
        });

        inventory.ScanCompleteness.Warnings.Should().NotContain(
            warning => warning.StartsWith("Failed to scan", StringComparison.Ordinal));
        return (inventory, MigrationManifestTranslator.Translate(inventory));
    }

    private sealed class FixtureHttpHandler(IReadOnlyDictionary<string, string> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty;
            if (!responses.TryGetValue(pathAndQuery, out var body))
            {
                throw new InvalidOperationException($"Fixture has no response for {pathAndQuery}.");
            }

            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class WebMercatorCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(srid == 3857
                ? new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/3857", 3857, AxisOrder.EastNorth, false)
                : null);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(srid == 3857);
    }

    private sealed class UnusedConnectionProvider : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => throw new NotSupportedException();

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
