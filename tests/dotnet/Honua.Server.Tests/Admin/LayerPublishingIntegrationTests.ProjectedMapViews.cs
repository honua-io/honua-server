// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using SkiaSharp;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const double WebMercatorHalfWorld = 20037508.342789244;
    private const double PixelTolerance = 3;

    public static TheoryData<int, double, double> ProjectedStoragePlaces() => new()
    {
        { 26915, -93.3, 45.0 },
        { 3435, -87.6, 41.8 },
        { 2264, -78.7, 35.8 },
        { 27700, -1.5, 52.5 },
        { 2193, 175.0, -39.0 },
        { 3031, 40.0, -75.0 },
    };

    [IntegrationTheory]
    [MemberData(nameof(ProjectedStoragePlaces))]
    [Operation(Operations.Wms)]
    [Protocol(TestProtocols.Wms13, TestProtocols.OgcApiMaps)]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map")]
    public async Task ProjectedStorage_MapViewsOfEverySize_DrawTheFeatureInItsPlace(int storageSrid, double longitude, double latitude)
    {
        var layer = await PublishProjectedSquareAsync(storageSrid, SquareAround(longitude, latitude));
        var (x, y) = ToWebMercator(longitude, latitude);

        for (var zoom = 0; zoom <= 4; zoom++)
        {
            var size = 2 * WebMercatorHalfWorld / (1 << zoom);
            var west = -WebMercatorHalfWorld + (Math.Floor((x + WebMercatorHalfWorld) / size) * size);
            var south = -WebMercatorHalfWorld + (Math.Floor((y + WebMercatorHalfWorld) / size) * size);
            var view = new MapView((west, south), (west + size, south + size), 256);
            await ExpectDrawnAsync(WmsMapUrl("1.3.0", $"CRS=EPSG:3857&BBOX={view.Bbox}", view), view, (x, y));
            await ExpectDrawnAsync(WmsMapUrl("1.1.1", $"SRS=EPSG:3857&BBOX={view.Bbox}", view), view, (x, y));
        }

        var world = new MapView((-180, -90), (180, 90), 512);
        await ExpectDrawnAsync(WmsMapUrl("1.3.0", $"CRS=CRS:84&BBOX={world.Bbox}", world), world, (longitude, latitude));
        await ExpectDrawnAsync(WmsMapUrl("1.3.0", "CRS=EPSG:4326&BBOX=-90,-180,90,180", world), world, (longitude, latitude));
        await ExpectDrawnAsync(
            $"/ogc/maps/collections/{layer.StorageLayerId}/map?f=png&bbox={world.Bbox}&width=512&height=256&transparent=true",
            world,
            (longitude, latitude));
    }

    [IntegrationTheory]
    [MemberData(nameof(ProjectedStoragePlaces))]
    [Operation(Operations.Wms)]
    [Protocol(TestProtocols.Wms13, TestProtocols.MapServer)]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task ProjectedStorage_FeatureInfoOnTheWorldView_FindsTheFeatureAndNothingFarFromIt(
        int storageSrid, double longitude, double latitude)
    {
        await PublishProjectedSquareAsync(storageSrid, SquareAround(longitude, latitude));
        var view = new MapView((-180, -90), (180, 90), 512);

        (await FeatureInfoAsync(view.PixelOf((longitude, latitude)))).Should().Contain("county");
        foreach (var corner in new[] { (0d, 0d), (511d, 0d), (0d, 255d), (511d, 255d) })
        {
            (await FeatureInfoAsync(corner)).Should().Contain("\"features\":[]", $"nothing is drawn at {corner}");
        }

        var (x, y) = ToWebMercator(longitude, latitude);
        var mercator = new MapView((-WebMercatorHalfWorld, -WebMercatorHalfWorld), (WebMercatorHalfWorld, WebMercatorHalfWorld), 256);
        (await TileFeatureInfoAsync(mercator.PixelOf((x, y)))).Should().Contain("county");
        (await TileFeatureInfoAsync((0, 0))).Should().Contain("\"features\":[]");

        Task<string> FeatureInfoAsync((double I, double J) pixel) => GetOkAsync(
            $"/ogc/services/{_serviceName}/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetFeatureInfo&LAYERS={WmsLayerName}&QUERY_LAYERS={WmsLayerName}"
            + $"&STYLES=&CRS=CRS:84&BBOX={view.Bbox}&WIDTH=512&HEIGHT=256&FORMAT=image/png&INFO_FORMAT=application/json&I={(int)pixel.I}&J={(int)pixel.J}");

        Task<string> TileFeatureInfoAsync((double I, double J) pixel) => GetOkAsync(
            $"/rest/services/{_serviceName}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER={WmsLayerName}&STYLE=default"
            + "&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&INFOFORMAT=application/json"
            + $"&I={(int)pixel.I}&J={(int)pixel.J}");

        async Task<string> GetOkAsync(string url)
        {
            using var response = await _client.GetAsync(url);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"{url}: {body}");
            return body;
        }
    }

    private string WmsLayerName => $"{_serviceName}:Layer_{_tableName}";

    private string WmsMapUrl(string version, string crsAndBox, MapView view)
        => $"/ogc/services/{_serviceName}/wms?SERVICE=WMS&VERSION={version}&REQUEST=GetMap&LAYERS={WmsLayerName}&STYLES=&{crsAndBox}"
           + $"&WIDTH={view.Width}&HEIGHT=256&FORMAT=image/png&TRANSPARENT=TRUE";

    private async Task ExpectDrawnAsync(string url, MapView view, (double X, double Y) place)
    {
        using var bitmap = SKBitmap.Decode(await GetImageAsync(url));
        bitmap.Should().NotBeNull(url);
        var drawn = Enumerable.Range(0, bitmap.Width * bitmap.Height)
            .Select(index => (I: index % bitmap.Width, J: index / bitmap.Width))
            .Where(pixel => bitmap.GetPixel(pixel.I, pixel.J).Alpha > 0)
            .ToArray();
        drawn.Should().NotBeEmpty($"the feature lies inside {url}");
        var (i, j) = view.PixelOf(place);
        drawn.Average(static pixel => pixel.I + 0.5).Should().BeApproximately(i, PixelTolerance, url);
        drawn.Average(static pixel => pixel.J + 0.5).Should().BeApproximately(j, PixelTolerance, url);
    }

    private static string SquareAround(double longitude, double latitude)
    {
        const double half = 0.1;
        var (west, south, east, north) = (longitude - half, latitude - half, longitude + half, latitude + half);
        return FormattableString.Invariant(
            $"POLYGON(({west} {south},{east} {south},{east} {north},{west} {north},{west} {south}))");
    }

    private static (double X, double Y) ToWebMercator(double longitude, double latitude)
        => (longitude / 180 * WebMercatorHalfWorld,
            Math.Log(Math.Tan((Math.PI / 4) + (latitude * Math.PI / 360))) / Math.PI * WebMercatorHalfWorld);

    private readonly record struct MapView((double X, double Y) LowerLeft, (double X, double Y) UpperRight, int Width)
    {
        public string Bbox => FormattableString.Invariant($"{LowerLeft.X:R},{LowerLeft.Y:R},{UpperRight.X:R},{UpperRight.Y:R}");

        public (double I, double J) PixelOf((double X, double Y) place)
            => ((place.X - LowerLeft.X) / (UpperRight.X - LowerLeft.X) * Width, (UpperRight.Y - place.Y) / (UpperRight.Y - LowerLeft.Y) * 256);
    }
}
