// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using NetTopologySuite.Features;

namespace Honua.Core.Tests.Features.Import;

public sealed class GeoJsonLargeNumberPropertyTests
{
    [UnitTest]
    public async Task ReadFeaturesAsync_IntegersBeyondInt64_KeepTheirExactText()
    {
        var values = await ReadPropertyAsync("12345678901234567890", "12345678901234567891");

        values.Should().Equal("12345678901234567890", "12345678901234567891");
    }

    [UnitTest]
    public async Task ReadFeaturesAsync_DecimalWithMoreDigitsThanADouble_KeepsItsExactText()
    {
        var values = await ReadPropertyAsync("0.12345678901234567891");

        values.Should().Equal("0.12345678901234567891");
    }

    [UnitTest]
    public async Task ReadFeaturesAsync_NumbersBeyondDecimalOrDoubleRange_KeepTheirExactText()
    {
        var values = await ReadPropertyAsync("123456789012345678901234567890", "1e-400", "1e400", "0.1234567890123456789012345678901");

        values.Should().Equal("123456789012345678901234567890", "1e-400", "1e400", "0.1234567890123456789012345678901");
    }

    [UnitTest]
    public async Task ReadFeaturesAsync_ExponentAndTrailingZeroForms_StayNumbers()
    {
        var values = await ReadPropertyAsync("2.5e-5", "1E+21", "1.0", "-0.0");

        values.Should().Equal(2.5e-5, 1e21, 1.0, -0.0);
    }

    [UnitTest]
    public async Task ReadFeaturesAsync_DecimalsThatFitADouble_StayNumbers()
    {
        var values = await ReadPropertyAsync("1.50", "3.141592653589793", "-0.25");

        values.Should().Equal(1.5, 3.141592653589793, -0.25);
    }

    private static async Task<List<object?>> ReadPropertyAsync(params string[] numbers)
    {
        var features = string.Join(",", numbers.Select(number =>
            $$$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"big":{{{number}}}}}"""));
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes($$$"""{"type":"FeatureCollection","features":[{{{features}}}]}"""));
        var values = new List<object?>();
        await foreach (IFeature feature in new StreamingGeoJsonReader().ReadFeaturesAsync(stream))
        {
            values.Add(feature.Attributes["big"]);
        }

        return values;
    }
}
