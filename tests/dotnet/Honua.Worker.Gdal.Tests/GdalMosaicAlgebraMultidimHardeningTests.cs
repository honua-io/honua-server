// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalMosaicAlgebraMultidimHardeningTests
{
    [UnitTheory]
    [InlineData("((A+B)")]
    [InlineData("A+B)")]
    [InlineData(")A(")]
    [InlineData("A + \u0661")]
    public void MapAlgebraExpression_UnbalancedParensOrNonAsciiDigits_IsRejected(string expression)
    {
        var allowed = MapAlgebraExpression.IsAllowed(expression, bandCount: 2, out var error);

        allowed.Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void MapAlgebraExpression_BalancedExpression_IsAllowed()
    {
        var allowed = MapAlgebraExpression.IsAllowed("(A-B)/(A+B) + 1.5e-2", bandCount: 2, out var error);

        allowed.Should().BeTrue(error);
    }

    [UnitTest]
    public void MultidimConvertSizeGuard_ArrayExceedingMaxRasterPixels_IsRejected()
    {
        var opts = new GdalWorkerOptions
        {
            MaxRasterPixels = 100,
            MaxDecodedRasterBytes = 10_000_000,
        };
        const string json = """
            {
              "arrays": {
                "temp": { "shape": [20, 20], "datatype": "Float32" }
              }
            }
            """;

        var ok = GdalMultidimConvertSizeGuard.TryValidate(json, opts, out var error);

        ok.Should().BeFalse();
        error.Should().Contain("MaxRasterPixels");
    }

    [UnitTest]
    public void MultidimConvertSizeGuard_ArrayExceedingMaxDecodedBytes_IsRejected()
    {
        var opts = new GdalWorkerOptions
        {
            MaxRasterPixels = 1_000,
            MaxDecodedRasterBytes = 64,
        };
        const string json = """
            {
              "dimensions": [
                { "name": "x", "size": 10 },
                { "name": "y", "size": 10 }
              ],
              "arrays": {
                "temp": { "dimensions": ["x", { "size": 10 }], "datatype": "Float64" }
              }
            }
            """;

        var ok = GdalMultidimConvertSizeGuard.TryValidate(json, opts, out var error);

        ok.Should().BeFalse();
        error.Should().Contain("MaxDecodedRasterBytes");
    }

    [UnitTest]
    public void MultidimConvertSizeGuard_SmallArrayWithinLimits_IsAllowed()
    {
        var opts = new GdalWorkerOptions
        {
            MaxRasterPixels = 1_000,
            MaxDecodedRasterBytes = 65_536,
        };
        const string json = """
            {
              "arrays": {
                "temp": { "shape": [8, 8], "datatype": "UInt16" }
              }
            }
            """;

        var ok = GdalMultidimConvertSizeGuard.TryValidate(json, opts, out var error);

        ok.Should().BeTrue(error);
    }
}
