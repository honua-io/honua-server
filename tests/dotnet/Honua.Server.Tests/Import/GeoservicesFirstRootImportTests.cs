// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Import;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class GeoservicesFirstRootImportTests : IAsyncLifetime
{
    public enum CatalogState
    {
        Empty,
        PublishedBeforeMetadataWasSaved,
        MetadataSaved
    }

    private const string StartRoute = "/api/v1/admin/import/geoservices/start";
    private const string JobsRoute = "/api/v1/admin/import/geoservices/jobs";
    private const string EarlierService = "Roads";
    private const string RootService = "Parcels";

    private readonly WebAppFixture _server = new WebAppFixture()
        .UseProductionMode()
        .WithTestLicense(HonuaEdition.Enterprise)
        .ConfigureServices(services => services.AddTransient(scope => new GeoServicesRestClient(
            new HttpClient(new PointLayerSource()),
            scope.GetRequiredService<ILogger<GeoServicesRestClient>>(),
            static (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }))));

    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        await PostgresJobHost.StartAsync(_server);
        _admin = _server.CreateClient(client =>
            client.DefaultRequestHeaders.Add("X-API-Key", WebAppFixture.ProductionAdminPassword));
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _server.DisposeAsync();
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/import/geoservices/start")]
    [InlineData(CatalogState.Empty)]
    [InlineData(CatalogState.PublishedBeforeMetadataWasSaved)]
    [InlineData(CatalogState.MetadataSaved)]
    public async Task Start_ImportIntoTheRootFolder_PublishesUnderThePlannedIdentity(CatalogState state)
    {
        if (state != CatalogState.Empty)
        {
            await ImportAsync($"Survey/{EarlierService}", "earlier_roads");
        }

        if (state == CatalogState.PublishedBeforeMetadataWasSaved)
        {
            await _server.Postgres.ExecuteAsync("TRUNCATE honua.metadata_v2_snapshots, honua.metadata_v2_current CASCADE");
        }

        var plannedServiceId = await ImportAsync(RootService, "root_parcels");

        var graph = await ReadGraphAsync();
        var published = graph.Services.Should().ContainSingle(service => service.Metadata.Name == RootService).Subject;
        published.Metadata.Id.Should().Be(plannedServiceId);
        MetadataV2ServicePaths.QualifiedName(graph, published).Should().Be(RootService);
        graph.Services.Any(service => service.Metadata.Name == EarlierService).Should().Be(state != CatalogState.Empty);
    }

    private async Task<string> ImportAsync(string sourcePath, string tableName)
    {
        using var started = await _admin.PostAsJsonAsync(StartRoute, new
        {
            serviceUrl = $"https://example.com/rest/services/{sourcePath}/FeatureServer",
            layerId = 0,
            tableName
        });
        var body = await started.Content.ReadAsStringAsync();
        started.StatusCode.Should().Be(HttpStatusCode.Accepted, body);
        using var job = JsonDocument.Parse(body);

        var outcome = await WaitForOutcomeAsync(job.RootElement.GetProperty("jobId").GetString()!);

        outcome.TryGetProperty("publishedLayerId", out var layerId).Should().BeTrue(outcome.GetRawText());
        layerId.ValueKind.Should().Be(JsonValueKind.Number, outcome.GetRawText());
        return job.RootElement.GetProperty("plan").GetProperty("serviceId").GetString()!;
    }

    private async Task<JsonElement> WaitForOutcomeAsync(string jobId)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        while (true)
        {
            var progress = await _admin.GetFromJsonAsync<JsonElement>($"{JobsRoute}/{jobId}", deadline.Token);
            if (progress.TryGetProperty("completedAt", out var completedAt) && completedAt.ValueKind == JsonValueKind.String)
            {
                return progress;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token);
        }
    }

    private async Task<MetadataV2Graph> ReadGraphAsync()
    {
        await using var scope = _server.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IMetadataV2GraphStore>().GetCurrentAsync()).Graph;
    }

    private sealed class PointLayerSource : HttpMessageHandler
    {
        private const string Layer = """
            {
              "id": 0, "name": "Points", "type": "Feature Layer", "geometryType": "esriGeometryPoint",
              "maxRecordCount": 10, "objectIdField": "OBJECTID", "spatialReference": { "wkid": 4326 },
              "fields": [
                { "name": "OBJECTID", "type": "esriFieldTypeOID", "nullable": false },
                { "name": "status", "type": "esriFieldTypeString", "nullable": true }
              ]
            }
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var body = uri switch
            {
                _ when !uri.AbsolutePath.EndsWith("/query", StringComparison.Ordinal) => Layer,
                _ when uri.Query.Contains("returnCountOnly=true", StringComparison.Ordinal) => """{ "count": 1 }""",
                _ when uri.Query.Contains("resultOffset=0", StringComparison.Ordinal) => Page(
                    """{ "attributes": { "OBJECTID": 1, "status": "open" }, "geometry": { "x": -157.1, "y": 21.3 } }"""),
                _ => Page(string.Empty)
            };
            return Task.FromResult<HttpResponseMessage>(new CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }

        private static string Page(string features)
            => $$"""{ "features": [{{features}}], "exceededTransferLimit": false, "spatialReference": { "wkid": 4326 } }""";
    }
}
