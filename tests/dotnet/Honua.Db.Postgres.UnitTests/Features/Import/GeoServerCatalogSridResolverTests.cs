// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Migration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoServerCatalogSridResolverTests
{
    [Theory]
    [InlineData(900913, 3857)]
    [InlineData(102100, 3857)]
    [InlineData(4326, 4326)]
    public void ResolveWorkspaceSrid_NormalizesRequestedWebMercatorAliases(int requestedSrid, int expectedSrid)
    {
        var resolved = GeoServerCatalogSridResolver.ResolveWorkspaceSrid([], "demo", requestedSrid);

        resolved.Should().Be(expectedSrid);
    }

    [Theory]
    [InlineData(900913, 3857)]
    [InlineData(102113, 3857)]
    [InlineData(4326, 4326)]
    public void ResolveLayerGroupSrid_NormalizesRequestedWebMercatorAliases(int requestedSrid, int expectedSrid)
    {
        var group = new GeoServerLayerGroupInfo
        {
            Name = "transport",
            WorkspaceName = "demo"
        };

        var resolved = GeoServerCatalogSridResolver.ResolveLayerGroupSrid(group, [], requestedSrid);

        resolved.Should().Be(expectedSrid);
    }

    [Fact]
    public void ResolveSrid_Legacy900913_NormalizesTo3857()
    {
        GeoServerCatalogSridResolver.ResolveSrid("EPSG:900913").Should().Be(3857);
        GeoServerCatalogSridResolver.ResolveSrid("EPSG:4326").Should().Be(4326);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task GeoServerImport_NonPositiveTimeout_ThrowsBeforeDiscovery(int timeoutSeconds)
    {
        using var httpClient = new HttpClient(new UnusedHandler());
        var restClient = new GeoServerRestClient(
            httpClient,
            NullLogger<GeoServerRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var service = new GeoServerImportService(
            restClient,
            Mock.Of<IDatabaseConnectionProvider>(MockBehavior.Strict),
            Mock.Of<ICrsRegistry>(MockBehavior.Strict),
            NullLogger<GeoServerImportService>.Instance);

        var act = () => service.ImportConfigurationAsync(new GeoServerImportRequest
        {
            GeoServerRestUrl = "https://example.com/geoserver/rest",
            TargetHonuaUrl = "https://target.example.com",
            RequestTimeoutSeconds = timeoutSeconds
        });

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*RequestTimeoutSeconds*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task OgcWfsImport_NonPositiveTimeout_ThrowsBeforeScan(int timeoutSeconds)
    {
        using var httpClient = new HttpClient(new UnusedHandler());
        var service = new OgcWfsImportService(
            Mock.Of<IOgcServiceMigrationScanner>(MockBehavior.Strict),
            Mock.Of<IAdoNetDatabaseConnectionProvider>(MockBehavior.Strict),
            httpClient,
            NullLogger<OgcWfsImportService>.Instance);

        var act = () => service.ImportFeaturesAsync(new OgcWfsImportRequest
        {
            ServiceUrl = "https://example.com/wfs",
            RequestTimeoutSeconds = timeoutSeconds
        });

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*RequestTimeoutSeconds*");
    }

    private sealed class UnusedHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("No HTTP call should be made for an invalid timeout.");
    }
}
