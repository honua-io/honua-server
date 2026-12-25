// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Server.Tests.Features.OperationsToolset;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.ProductionMode;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.HealthCheck)]
public sealed class ProductionModeFindingsTests : IAsyncLifetime
{
    private const string SceneId = "campus";
    private const string Table = "parks";

    private readonly string _sceneRoot = Directory.CreateDirectory(Path.Join(AppContext.BaseDirectory, $"scene-{Guid.NewGuid():N}")).FullName;
    private readonly WebAppFixture _fixture;

    public ProductionModeFindingsTests()
        => _fixture = new WebAppFixture()
            .UseProductionMode()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("Licensing:Mode", "Disabled");
                // Scenes are the only static objects, and serving them is opt-in.
                builder.UseSetting("Capabilities:Experimental:serve.3d-tiles-scene:Enabled", "true");
            })
            .OverrideConfiguration(new Dictionary<string, string?>
            {
                ["Scenes:Datasets:0:Id"] = SceneId,
                ["Scenes:Datasets:0:Name"] = "Campus",
                ["Scenes:Datasets:0:AssetRoot"] = _sceneRoot,
            })
            .ReplaceService<ICdnInvalidator>(new AcceptingCdn());

    public async Task InitializeAsync()
    {
        await File.WriteAllTextAsync(Path.Join(_sceneRoot, "tileset.json"),
            """{"asset":{"version":"1.1"},"geometricError":1,"root":{"boundingVolume":{"sphere":[0,0,0,1]},"geometricError":0}}""");
        await _fixture.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        Directory.Delete(_sceneRoot, recursive: true);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [Endpoint("GET /scenes/{sceneId}/tileset.json")]
    public async Task DefaultsBehindACdn_AfterServingEveryKindOfResponse_HaveNoOpenFinding()
    {
        var layerId = await PublishPublicLayerAsync();

        await ReadThroughTheCdnAsync($"/rest/services/{Table}/FeatureServer?f=json");
        await ReadThroughTheCdnAsync($"/rest/services/{Table}/FeatureServer/0/query?where=1%3D1&f=json");
        await ReadThroughTheCdnAsync($"/tiles/{layerId}/0/0/0.mvt");
        await ReadThroughTheCdnAsync($"/scenes/{SceneId}/tileset.json");

        using var scope = _fixture.Services.CreateScope();
        var findings = await scope.ServiceProvider.GetRequiredService<IOpsFindingsService>().EvaluateAsync();
        findings.Select(finding => $"{finding.Rule} {finding.Subject.WorkloadId}: {finding.Explanation}").Should().BeEmpty();
    }

    private async Task ReadThroughTheCdnAsync(string path)
    {
        using var anonymous = _fixture.CreateClient();
        using var response = await anonymous.GetAsync(path);

        response.IsSuccessStatusCode.Should().BeTrue("{0} answered {1}: {2}", path, response.StatusCode, await response.Content.ReadAsStringAsync());
        response.Headers.CacheControl!.SharedMaxAge.Should().NotBeNull("the CDN may keep {0}", path);
    }

    private async Task<int> PublishPublicLayerAsync()
    {
        await _fixture.Postgres.ApplyGlobalSeedSqlAsync($"""
            CREATE TABLE public.{Table} (id integer PRIMARY KEY, name text, geom geometry(Point, 4326));
            INSERT INTO public.{Table} VALUES (1, 'Riverside', ST_SetSRID(ST_MakePoint(10, 20), 4326));
            """);
        var connection = await CatalogPublishConnection.CreateAsync(_fixture, nameof(ProductionModeFindingsTests), searchPath: null);
        using var admin = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", WebAppFixture.ProductionAdminPassword));
        using var published = await admin.PostAsJsonAsync($"/api/v1/admin/connections/{connection}/layers", new
        {
            schema = "public",
            table = Table,
            layerName = "Parks",
            serviceName = Table,
            geometryColumn = "geom",
            geometryType = "Point",
            srid = 4326,
            primaryKey = "id",
            fields = new[] { "id", "name" },
        });
        var body = await published.Content.ReadAsStringAsync();
        published.IsSuccessStatusCode.Should().BeTrue(body);
        using var granted = await admin.PutAsJsonAsync($"/api/v1/admin/services/{Table}/access-policy", new { allowAnonymous = true });
        granted.IsSuccessStatusCode.Should().BeTrue(await granted.Content.ReadAsStringAsync());

        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("data").GetProperty("storageLayerId").GetInt32();
    }

    private sealed class AcceptingCdn : ICdnInvalidator
    {
        public Task<CdnInvalidationResult> InvalidateAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
            => Task.FromResult(new CdnInvalidationResult(CdnInvalidationOutcome.Submitted, "accepted"));
    }
}
