// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wmts;

[Protocol(TestProtocols.Wmts10)]
[Collection("Database")]
public sealed class WmtsTileReuseTests : IAsyncLifetime
{
    private const string GetTileQuery =
        $"SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default"
        + "&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0";

    private readonly DirectoryInfo _tileStorage = Directory.CreateTempSubdirectory("honua-wmts-reuse-");
    private readonly ReadCount _featureReads = new();
    private readonly WebAppFixture _fixture;

    public WmtsTileReuseTests()
        => _fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.PostConfigure<LocalStorageOptions>(options => options.BasePath = _tileStorage.FullName);
                services.PostConfigure<CloudStorageOptions>(options =>
                {
                    options.LocalStorage ??= new LocalStorageOptions();
                    options.LocalStorage.BasePath = _tileStorage.FullName;
                });
            })
            .DecorateService<IFeatureReader>(inner => CountingReader.Wrap(inner, _featureReads));

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        _tileStorage.Delete(recursive: true);
    }

    // protects=a repeated tile request on each classic WMTS route reuses the stored tile; fails_when=the second request reads the layer's features again or returns other bytes; no_claim=eviction, seeding, layers over connected source tables, or raster layers
    [IntegrationTheory]
    [InlineData($"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?{GetTileQuery}")]
    [InlineData($"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS/{WebAppFixture.TestOgcLayerName}/default/WebMercatorQuad/0/0/0.png")]
    [InlineData($"/ogc/services/{WebAppFixture.TestServiceId}/wmts?{GetTileQuery}")]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [Endpoint("GET /ogc/services/{serviceId}/wmts")]
    public async Task GetTile_SameTileTwice_RendersOnce(string tileUrl)
    {
        var rendered = await ReadTileAsync(tileUrl);
        var readsForOneRender = _featureReads.Value;
        readsForOneRender.Should().BePositive("the first request has no stored tile to reuse");

        var reused = await ReadTileAsync(tileUrl);

        _featureReads.Value.Should().Be(readsForOneRender);
        reused.Should().Equal(rendered);
    }

    private async Task<byte[]> ReadTileAsync(string tileUrl)
    {
        using var response = await _fixture.Client.GetAsync(tileUrl);
        var body = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(body));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        return body;
    }

    private sealed class ReadCount
    {
        private int _value;

        public int Value => Volatile.Read(ref _value);

        public void Add() => Interlocked.Increment(ref _value);
    }

#pragma warning disable CA1852 // DispatchProxy subclasses this proxy type at runtime.
    private class CountingReader : DispatchProxy
#pragma warning restore CA1852
    {
        private IFeatureReader _inner = null!;
        private ReadCount _reads = null!;

        public static IFeatureReader Wrap(IFeatureReader inner, ReadCount reads)
        {
            var proxy = Create<IFeatureReader, CountingReader>();
            var counting = (CountingReader)(object)proxy;
            counting._inner = inner;
            counting._reads = reads;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name.StartsWith("Query", StringComparison.Ordinal))
            {
                _reads.Add();
            }

            return targetMethod.Invoke(_inner, args);
        }
    }
}
