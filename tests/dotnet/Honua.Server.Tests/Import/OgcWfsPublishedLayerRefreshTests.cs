// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class OgcWfsPublishedLayerRefreshTests
{
    private readonly string _operationalSchema = $"wfs_refresh_{Guid.NewGuid():N}";

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/ogc-wfs/start")]
    public async Task ImportFeaturesAsync_OverwriteOfAPublishedTable_ServesTheNewRows()
    {
        using var source = new GrowingWfsSource();
        await using var fixture = FixtureReading(source);
        await fixture.InitializeAsync();
        await fixture.Postgres.CreateSchemaUnderLockAsync(_operationalSchema);
        try
        {
            await ImportAsync(fixture);
            var layerId = await PublishCitiesAsync(fixture);
            (await CountServedFeaturesAsync(fixture, layerId)).Should().Be(1);

            await ImportAsync(fixture);

            (await CountServedFeaturesAsync(fixture, layerId)).Should().Be(2, "the layer serves the rows the import committed");
        }
        finally
        {
            await fixture.Postgres.DropSchemaAsync(_operationalSchema);
        }
    }

    private WebAppFixture FixtureReading(HttpMessageHandler source)
    {
        var scanner = Substitute.For<IOgcServiceMigrationScanner>();
        scanner.ScanSourceAsync(Arg.Any<OgcServiceScanRequest>(), Arg.Any<CancellationToken>()).Returns(CitiesInventory());
        return new WebAppFixture().ReplaceService(scanner).ConfigureServices(services =>
        {
            services.AddSingleton(new PostgresSchemaConfiguration(
                PostgresSchemaConfiguration.DefaultMetadataSchema, _operationalSchema, [_operationalSchema, "public"]));
            services.AddHttpClient(OgcWfsImportService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => source);
        });
    }

    private async Task ImportAsync(WebAppFixture fixture)
    {
        using var scope = fixture.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IOgcWfsImportService>().ImportFeaturesAsync(new OgcWfsImportRequest
        {
            ServiceUrl = "https://example.com/wfs",
            TargetSchema = _operationalSchema,
            ApplyMode = true,
            AllowUnsafeLocalUrls = true,
            OverwriteExisting = true
        });
        result.Success.Should().BeTrue($"{result.ErrorMessage} {string.Join("; ", result.FeatureTypes.SelectMany(type => type.Warnings))}");
    }

    private async Task<int> PublishCitiesAsync(WebAppFixture fixture)
    {
        using var scope = fixture.Services.CreateScope();
        var layer = await scope.ServiceProvider.GetRequiredService<ILayerPublishingService>().PublishLayerAsync(
            new NpgsqlConnectionStringBuilder(fixture.Postgres.ConnectionString) { SearchPath = fixture.CurrentSchema + ",public" }.ConnectionString,
            new LayerPublishRequest
            {
                Schema = _operationalSchema,
                Table = "wfs_cities",
                LayerName = "Cities",
                GeometryColumn = "geom",
                PrimaryKey = "honua_objectid",
                Srid = 4326,
                Fields = ["honua_objectid", "name"],
                ServiceName = "cities_" + Guid.NewGuid().ToString("N"),
                Enabled = true
            });
        return layer.StorageLayerId;
    }

    private static async Task<long> CountServedFeaturesAsync(WebAppFixture fixture, int layerId)
    {
        await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM features WHERE layer_id = @layerId", connection);
        command.Parameters.AddWithValue("layerId", layerId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static MigrationSourceInventoryArtifact CitiesInventory() => new()
    {
        SourceKind = "ogc-wfs",
        Source = new MigrationSourceIdentity
        {
            DisplayName = "Demo WFS",
            BaseUrl = "https://example.com/wfs",
            ServiceType = "WFS",
            Version = "2.0.0"
        },
        AuthPosture = new MigrationInventoryAuthPosture { Mode = "anonymous" },
        ScanCompleteness = new MigrationInventoryCompleteness { Status = "complete" },
        Summary = new MigrationInventorySummary { ResourceCount = 1 },
        OverallCompatibility = new MigrationCompatibilityAssessment { Level = "compatible", Reason = "Ready." },
        Resources =
        [
            new MigrationInventoryResource
            {
                Id = "feature-type:demo:cities",
                ContainerId = "namespace:demo",
                Kind = "feature-type",
                Name = "demo:cities",
                GeometryType = "Point",
                SpatialReferences =
                    [new MigrationSpatialReferenceInfo { Role = "geometry", SourceValue = "EPSG:4326", Srid = 4326, IsGeographic = true }],
                Fields = [new MigrationInventoryField { Name = "name", FieldType = "xsd:string" }],
                Compatibility = new MigrationCompatibilityAssessment { Level = "compatible", Reason = "Ready." }
            }
        ]
    };

    // Holds one more feature each time it is read.
    private sealed class GrowingWfsSource : HttpMessageHandler
    {
        private int _reads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref _reads);
            var features = Enumerable.Range(1, count).Select(id =>
                $$"""{ "type": "Feature", "geometry": { "type": "Point", "coordinates": [{{id}}, {{id}}] }, "properties": { "name": "City {{id}}" } }""");
            return Task.FromResult<HttpResponseMessage>(new CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""{ "type": "FeatureCollection", "numberMatched": {{count}}, "features": [{{string.Join(",", features)}}] }""",
                    Encoding.UTF8,
                    "application/geo+json")
            });
        }
    }
}
