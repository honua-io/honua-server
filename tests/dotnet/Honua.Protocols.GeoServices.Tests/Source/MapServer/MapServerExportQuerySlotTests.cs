// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Infrastructure.Rendering;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection("Database.GeoServicesMapServer")]
[Protocol(TestProtocols.MapServer)]
public sealed class MapServerExportQuerySlotTests : IAsyncLifetime
{
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromSeconds(3);
    private const string ExportUrl =
        $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export" +
        "?bbox=-180,-90,180,90&bboxSR=4326&imageSR=4326&size=64,64&format=png&transparent=true&f=image";
    private const string TileUrl =
        $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/tile/1/0/0";
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        _fixture.ConfigureServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton(_ => new QueryConcurrencyGate(new ConnectionLimits
            {
                MaxConcurrentQueries = 1,
                ConnectionAcquisitionTimeoutSeconds = (int)AdmissionTimeout.TotalSeconds
            })));
            services.Replace(ServiceDescriptor.Scoped<IDatabaseConnectionProvider>(Gated));
            services.Replace(ServiceDescriptor.Scoped<IAdoNetDatabaseConnectionProvider>(Gated));
            services.Replace(ServiceDescriptor.Scoped<IPrimaryDatabaseConnectionProvider>(Gated));

            static CachingDatabaseConnectionProvider Gated(IServiceProvider provider)
                => provider.GetRequiredService<CachingDatabaseConnectionProvider>();
        });
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData(ExportUrl)]
    [InlineData(TileUrl)]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapRender_QuerySlotRefused_Returns503WithRetryAfterWithoutHoldingRenderSlot(string url)
    {
        using var client = _fixture.CreateClient();
        var gate = _fixture.Services.GetRequiredService<HeavyWorkAdmissionGate>();

        await using var scope = _fixture.Services.CreateAsyncScope();
        await using (await scope.ServiceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>()
            .OpenConnectionAsync(CancellationToken.None))
        {
            using var refused = await client.GetAsync(url);
            var body = await refused.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(body);
            json.RootElement.GetProperty("error").GetProperty("code").GetInt32()
                .Should().Be((int)HttpStatusCode.ServiceUnavailable, body);
            refused.Headers.RetryAfter!.Delta.Should().Be(AdmissionTimeout);
            refused.Headers.GetValues("Honua-Retryable").Should().Contain("true");
            gate.ActiveOperations.Should().Be(0);
            gate.WaitingOperations.Should().Be(0);
        }

        using var recovered = await client.GetAsync(url);
        recovered.StatusCode.Should().Be(HttpStatusCode.OK);
        recovered.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }
}
