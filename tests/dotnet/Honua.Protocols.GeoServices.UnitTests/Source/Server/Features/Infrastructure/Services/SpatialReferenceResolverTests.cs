// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Server.Tests.Features.Infrastructure.Services;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SpatialReferenceResolverTests
{
    private readonly FakeCrsDetectionService _crsDetectionService = new();
    private readonly FakeCrsRegistry _crsRegistry = new();
    private readonly SpatialReferenceResolver _resolver;

    public SpatialReferenceResolverTests()
    {
        _resolver = new SpatialReferenceResolver(_crsDetectionService, _crsRegistry);
    }

    [Fact]
    public async Task ResolveSridAsync_JsonLatestWkid_ReturnsLatestWkid()
    {
        var srid = await _resolver.ResolveSridAsync("""{"latestWkid":3857}""", null);

        srid.Should().Be(3857);
    }

    [Fact]
    public async Task ResolveSridAsync_JsonName_ReturnsEpsgCode()
    {
        _crsDetectionService.EpsgLookup["EPSG:4326"] = 4326;

        var srid = await _resolver.ResolveSridAsync("""{"name":"EPSG:4326"}""", null);

        srid.Should().Be(4326);
    }

    [Fact]
    public async Task ResolveSridAsync_JsonWkt_ReturnsDetectedSrid()
    {
        _crsDetectionService.WktResult = 3857;

        var srid = await _resolver.ResolveSridAsync("""{"wkt":"GEOGCRS[\"WGS 84\"]"}""", null);

        srid.Should().Be(3857);
    }

    [Fact]
    public async Task ParseSridAsync_WktString_ForwardsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        _crsDetectionService.WktResult = 4326;

        var srid = await _resolver.ParseSridAsync("GEOGCS[\"WGS 84\"]", cts.Token);

        srid.Should().Be(4326);
        _crsDetectionService.LastCancellationToken.Should().Be(cts.Token);
    }

    [Fact]
    public async Task ResolveSridAsync_WktInGeometrySpatialReference_ForwardsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        _crsDetectionService.WktResult = 3857;
        var spatialRef = new GeoServicesSpatialReference { Wkt = "PROJCRS[\"WGS 84 / Pseudo-Mercator\"]" };

        var srid = await _resolver.ResolveSridAsync(null, spatialRef, cts.Token);

        srid.Should().Be(3857);
        _crsDetectionService.LastCancellationToken.Should().Be(cts.Token);
    }

    [Fact]
    public async Task ParseSridAsync_WktString_RespectsAlreadyCancelledToken()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await _resolver.ParseSridAsync("GEOGCS[\"WGS 84\"]", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("""GEOGCS["WGS 84"]; DROP TABLE spatial_ref_sys--""")]
    [InlineData("""{"wkt":"WGS84'; DROP TABLE spatial_ref_sys--"}""")]
    [InlineData("""{"wkt":"GEOGCS[\"WGS 84\"]; DROP TABLE spatial_ref_sys--"}""")]
    public async Task ResolveSridAsync_HostileWktInjection_ReturnsNull(string raw)
    {
        _crsDetectionService.WktResult = 4326;

        var srid = await _resolver.ResolveSridAsync(raw, null);

        srid.Should().BeNull();
    }

    [Theory]
    [InlineData("Côte D'Ivoire")]
    [InlineData("Name; remark -- text")]
    [InlineData("WGS 84' OR '1'='1")]
    [InlineData("Name [with] brackets and \"\"quotes\"\"")]
    public async Task ResolveSridAsync_QuotedWktPunctuation_ReturnsDetectedSrid(string name)
    {
        _crsDetectionService.WktResult = 4326;
        var wkt = $"GEOGCS[\"{name}\",AUTHORITY[\"EPSG\",\"4326\"]]";

        (await _resolver.ResolveSridAsync(wkt, null)).Should().Be(4326);
        (await _resolver.ResolveSridAsync(System.Text.Json.JsonSerializer.Serialize(new { wkt }), null))
            .Should().Be(4326);
        (await _resolver.ResolveSridAsync(null, new GeoServicesSpatialReference { Wkt = wkt }))
            .Should().Be(4326);
    }

    [Theory]
    [InlineData("""GEOGCS["Name",;AUTHORITY["EPSG","4326"]]""")]
    [InlineData("""GEOGCS["Name",'AUTHORITY["EPSG","4326"]]""")]
    [InlineData("""GEOGCS["Name",--AUTHORITY["EPSG","4326"]]""")]
    [InlineData("""GEOGCS["Unclosed]""")]
    [InlineData("""GEOGCS["Name"]]""")]
    [InlineData("GEOGCS[\"Null\0Name\"]")]
    public void IsStructurallyValidWkt_InvalidStructure_ReturnsFalse(string wkt)
    {
        SpatialReferenceResolver.IsStructurallyValidWkt(wkt).Should().BeFalse();
    }

    [Theory]
    [InlineData("NAD27 [base]")]
    [InlineData("NAD27 \"\"quoted]\"\"")]
    public async Task ResolveGeodeticBaseSridAsync_QuotedBrackets_ReturnsBaseAuthority(string name)
    {
        _crsRegistry.Definition = new CrsDefinition("EPSG:26710", 26710, AxisOrder.EastNorth, false)
        {
            Wkt = $"PROJCS[\"UTM\",GEOGCS[\"{name}\",AUTHORITY[\"EPSG\",\"4267\"]],AUTHORITY[\"EPSG\",\"26710\"]]"
        };

        var srid = await _resolver.ResolveGeodeticBaseSridAsync(26710);

        srid.Should().Be(4267);
    }

    private sealed class FakeCrsRegistry : ICrsRegistry
    {
        public CrsDefinition? Definition { get; set; }

        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Definition);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);
    }

    private sealed class FakeCrsDetectionService : ICrsDetectionService
    {
        public Dictionary<string, int?> EpsgLookup { get; } = new(StringComparer.Ordinal);

        public int? WktResult { get; set; }

        public CancellationToken LastCancellationToken { get; private set; }

        public Task<int?> DetectFromPrjAsync(string prjContent, CancellationToken cancellationToken = default)
        {
            LastCancellationToken = cancellationToken;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<int?>(null);
        }

        public Task<int?> DetectFromWktAsync(string wktContent, CancellationToken cancellationToken = default)
        {
            LastCancellationToken = cancellationToken;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(WktResult);
        }

        public int? DetectFromEpsgCode(string epsgCode)
            => EpsgLookup.TryGetValue(epsgCode, out var srid) ? srid : null;

        public Task<int?> DetectFromGeoJsonCrsAsync(string crsObject, CancellationToken cancellationToken = default)
        {
            LastCancellationToken = cancellationToken;
            return Task.FromResult<int?>(null);
        }

        public Task<int?> DetectFromShapefilePrjAsync(string shapefilePath, CancellationToken cancellationToken = default)
        {
            LastCancellationToken = cancellationToken;
            return Task.FromResult<int?>(null);
        }

        public Task<bool> ValidateSridAsync(int srid, CancellationToken cancellationToken = default)
        {
            LastCancellationToken = cancellationToken;
            return Task.FromResult(true);
        }
    }
}
