// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.ImageServer;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoServicesNonFiniteNumberTests
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("-Infinity")]
    [InlineData("NaN")]
    [InlineData("1e309")]
    public void ReadJsonDouble_NonFiniteText_ReadsAsMissing(string text)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { xmin = text }));

        GeoServicesExportTilesExtentParser.ReadJsonDouble(document.RootElement, "xmin").Should().BeNull();
    }

    [Fact]
    public void ReadJsonDouble_NumberThatOverflows_ReadsAsMissing()
    {
        using var document = JsonDocument.Parse("""{"xmin":-1e309}""");

        GeoServicesExportTilesExtentParser.ReadJsonDouble(document.RootElement, "xmin").Should().BeNull();
    }

    [Theory]
    [InlineData("""{"points":[["Infinity",1]]}""")]
    [InlineData("""{"points":[["NaN",1]]}""")]
    [InlineData("""{"points":[[1,"-Infinity"]]}""")]
    [InlineData("""{"points":[[1e309,1]]}""")]
    public void Deserialize_NonFiniteHorizontalOrdinate_IsRejected(string json)
    {
        var read = () => JsonSerializer.Deserialize<GeoServicesGeometry>(json, WebOptions);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void Serialize_NonFiniteOrdinate_WritesNull()
    {
        var geometry = new GeoServicesGeometry { Points = [[1, double.PositiveInfinity, double.NegativeInfinity]] };

        var json = JsonSerializer.Serialize(geometry, WebOptions);

        json.Should().Contain("[[1,null,null]]");
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void ToDouble_NonFiniteValue_ReadsAsMissing(object value)
    {
        FeatureServerQueryHandler.ToDouble(value).Should().BeNull();
        FeatureServerQueryHandler.ToDouble(float.NaN).Should().BeNull();
    }

    [Fact]
    public void BuildEqualIntervalBreaks_RangeWiderThanADouble_StaysFinite()
    {
        var breaks = FeatureServerQueryHandler.BuildEqualIntervalBreaks(-double.MaxValue, double.MaxValue, breakCount: 4);

        breaks.Should().OnlyContain(value => double.IsFinite(value));
        breaks.Should().BeInAscendingOrder();
        breaks[^1].Should().Be(double.MaxValue);
    }

    [Fact]
    public void BuildNaturalBreaks_ValuesWhoseSquaresOverflow_ClassifyLikeTheirScaledValues()
    {
        double[] small = [1, 2, 3, 10, 11, 12];
        var large = small.Select(value => value * 1e200).ToArray();

        var expected = FeatureServerQueryHandler.BuildNaturalBreaks(small, breakCount: 2);
        var breaks = FeatureServerQueryHandler.BuildNaturalBreaks(large, breakCount: 2);

        breaks.Should().Equal(expected.Select(value => value * 1e200));
    }

    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    [InlineData(-62_135_596_800_001L)]
    [InlineData(253_402_300_800_000L)]
    public void TryCoerceEpochMilliseconds_InstantOutsideTheCalendar_IsRejected(long epoch)
    {
        ImageServerSoapEndpoints.TryCoerceEpochMilliseconds(epoch, out _).Should().BeFalse();
    }

    [Fact]
    public void TryCoerceEpochMilliseconds_InstantInsideTheCalendar_IsKept()
    {
        ImageServerSoapEndpoints.TryCoerceEpochMilliseconds(1_700_000_000_000L, out var epoch).Should().BeTrue();
        epoch.Should().Be(1_700_000_000_000L);
    }

    [Fact]
    public void FormatValue_Decimals_DropTrailingZerosWithoutLosingIntegerPrecision()
    {
        FeatureServerQueryHandler.FormatValue(12.00m).Should().Be("12");
        FeatureServerQueryHandler.FormatValue(12.50m).Should().Be("12.5");
        FeatureServerQueryHandler.FormatValue(0.00m).Should().Be("0");
        FeatureServerQueryHandler.FormatValue(9007199254740993.00m).Should().Be("9007199254740993");
    }
}
