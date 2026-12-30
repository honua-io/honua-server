// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcServiceMigrationScannerTests
{
    private const string CollidingWmtsCapabilities = """
        <Capabilities xmlns="http://www.opengis.net/wmts/1.0" xmlns:ows="http://www.opengis.net/ows/1.1" version="1.0.0">
          <ows:ServiceIdentification><ows:Title>Colliding WMTS</ows:Title></ows:ServiceIdentification>
          <Contents>
            <Layer>
              <ows:Identifier>道路</ows:Identifier>
              <Style><ows:Identifier>default</ows:Identifier></Style>
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
              <ResourceURL resourceType="tile" format="image/png" template="https://example.com/tiles/roads/{TileMatrix}/{TileRow}/{TileCol}.png" />
            </Layer>
            <Layer>
              <ows:Identifier>河川</ows:Identifier>
              <Style><ows:Identifier>default</ows:Identifier></Style>
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
              <ResourceURL resourceType="tile" format="image/png" template="https://example.com/tiles/rivers/{TileMatrix}/{TileRow}/{TileCol}.png" />
            </Layer>
            <Layer>
              <ows:Identifier>!!!</ows:Identifier>
              <Style><ows:Identifier>default</ows:Identifier></Style>
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
              <ResourceURL resourceType="tile" format="image/png" template="https://example.com/tiles/bang/{TileMatrix}/{TileRow}/{TileCol}.png" />
            </Layer>
            <Layer>
              <ows:Identifier>???</ows:Identifier>
              <Style><ows:Identifier>default</ows:Identifier></Style>
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
              <ResourceURL resourceType="tile" format="image/png" template="https://example.com/tiles/qmark/{TileMatrix}/{TileRow}/{TileCol}.png" />
            </Layer>
            <Layer>
              <ows:Identifier>roads:north</ows:Identifier>
              <Style><ows:Identifier>default</ows:Identifier></Style>
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
              <ResourceURL resourceType="tile" format="image/png" template="https://example.com/tiles/colon/{TileMatrix}/{TileRow}/{TileCol}.png" />
            </Layer>
            <Layer>
              <ows:Identifier>roads_north</ows:Identifier>
              <Style><ows:Identifier>default</ows:Identifier></Style>
              <TileMatrixSetLink><TileMatrixSet>WebMercatorQuad</TileMatrixSet></TileMatrixSetLink>
              <ResourceURL resourceType="tile" format="image/png" template="https://example.com/tiles/underscore/{TileMatrix}/{TileRow}/{TileCol}.png" />
            </Layer>
            <TileMatrixSet>
              <ows:Identifier>WebMercatorQuad</ows:Identifier>
            </TileMatrixSet>
          </Contents>
        </Capabilities>
        """;

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_WmtsNonAsciiAndPunctuationIdentifiers_AssignsDistinctResourceIds()
    {
        using var httpClient = new HttpClient(new StaticXmlHandler(CollidingWmtsCapabilities));
        var scanner = new OgcServiceMigrationScanner(
            httpClient,
            new NullCrsRegistry(),
            NullLogger<OgcServiceMigrationScanner>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "WMTS",
            ServiceUrl = "https://example.com/wmts",
            Version = "1.0.0",
            TimeoutSeconds = 10
        });

        artifact.Resources.Should().HaveCount(6);
        artifact.Resources.Select(static r => r.Id).Should().OnlyHaveUniqueItems();
        artifact.Resources.Select(static r => r.Name).Should().BeEquivalentTo(
            ["道路", "河川", "!!!", "???", "roads:north", "roads_north"]);

        var resourceIds = artifact.Resources.Select(static r => r.Id).ToHashSet(StringComparer.Ordinal);
        var resourceUrlDeps = artifact.ExternalDependencies
            .Where(static d => d.DependencyType == "resource-url:tile")
            .ToArray();
        resourceUrlDeps.Should().HaveCount(6);
        resourceUrlDeps.Select(static d => d.Id).Should().OnlyHaveUniqueItems();
        resourceUrlDeps.Select(static d => d.ResourceId).Should().OnlyHaveUniqueItems();
        resourceUrlDeps.Select(static d => d.ResourceId!).Should().BeSubsetOf(resourceIds);
    }

    private sealed class NullCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => new((CrsDefinition?)null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => new((CrsDefinition?)null);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => new(false);
    }

    private sealed class StaticXmlHandler(string xml) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml)
            });
    }
}
