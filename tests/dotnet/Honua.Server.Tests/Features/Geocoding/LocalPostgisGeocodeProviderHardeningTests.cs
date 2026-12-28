// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Geocoding.Features.Geocoding.Providers;
using Honua.TestKit.Attributes;
using Npgsql;
using Xunit;

namespace Honua.Server.Tests.Features.Geocoding;

public sealed class LocalPostgisGeocodeProviderHardeningTests
{
    [UnitTest]
    public void BuildReverseGeocodeSql_IncludesEnvelopePredicateWhenRequested()
    {
        var indexedSql = LocalPostgisGeocodeProvider.BuildReverseGeocodeSqlWithEnvelope("\"public\".\"addrs\"");
        var unindexedSql = LocalPostgisGeocodeProvider.BuildReverseGeocodeSql("\"public\".\"addrs\"");

        Assert.Contains("geom && ST_MakeEnvelope(@min_x, @min_y, @max_x, @max_y, 4326)", indexedSql, StringComparison.Ordinal);
        Assert.Contains("AND ST_DWithin(geom::geography, ST_SetSRID(ST_MakePoint(@x, @y), 4326)::geography, @radius)", indexedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_MakeEnvelope", unindexedSql, StringComparison.Ordinal);
        Assert.Contains("ST_DWithin(geom::geography, ST_SetSRID(ST_MakePoint(@x, @y), 4326)::geography, @radius)", unindexedSql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void TryComputeSearchEnvelope_ReturnsConservativeBoxForNormalRequests()
    {
        var request = new ReverseGeocodeRequest(-117.1956, 34.0566, 4326, DistanceMeters: 500);

        var envelope = LocalPostgisGeocodeProvider.TryComputeSearchEnvelope(request, 500);

        Assert.NotNull(envelope);
        Assert.True(envelope.Value.Min.Lon < request.X && envelope.Value.Max.Lon > request.X);
        Assert.True(envelope.Value.Min.Lat < request.Y && envelope.Value.Max.Lat > request.Y);
        Assert.InRange(envelope.Value.Max.Lat - envelope.Value.Min.Lat, 0.008, 0.012);
    }

    [UnitTest]
    public void TryComputeSearchEnvelope_OmitsBoxNearAntimeridianPolesOrLargeRadius()
    {
        var antimeridian = new ReverseGeocodeRequest(179.999, 0.0, 4326);
        var pole = new ReverseGeocodeRequest(0.0, 89.0, 4326);
        var normal = new ReverseGeocodeRequest(0.0, 0.0, 4326);

        Assert.Null(LocalPostgisGeocodeProvider.TryComputeSearchEnvelope(antimeridian, 5_000));
        Assert.Null(LocalPostgisGeocodeProvider.TryComputeSearchEnvelope(pole, 5_000));
        Assert.Null(LocalPostgisGeocodeProvider.TryComputeSearchEnvelope(normal, 600_000));
    }

    [UnitTest]
    public void AddTokenConditions_NumericTokenEmitsBareAndWholeWordLikePredicates()
    {
        using var command = new NpgsqlCommand();

        var conditions = LocalPostgisGeocodeProvider.AddTokenConditions(command, ["380", "main"]);

        Assert.Equal(2, conditions.Count);
        Assert.Contains("search_text LIKE @tp0", conditions[0], StringComparison.Ordinal);
        Assert.Contains("(' ' || search_text || ' ') LIKE @t0", conditions[0], StringComparison.Ordinal);
        Assert.Equal("%380%", command.Parameters["tp0"].Value);
        Assert.Equal("% 380 %", command.Parameters["t0"].Value);
        Assert.Equal("search_text LIKE @t1", conditions[1]);
        Assert.Equal("%main%", command.Parameters["t1"].Value);
    }
}
