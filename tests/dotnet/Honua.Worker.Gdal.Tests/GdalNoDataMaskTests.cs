// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalNoDataMaskTests
{
    [UnitTest]
    public void WrapSourceNoDataMask_FiniteNoDataOutsideByteRange_WrapsExpression()
    {
        var masked = GdalNoData.WrapSourceNoDataMask(
            "where((A==1),1,0)",
            new GdalNoData.CalcSourceMask('A', -9999d, "255"),
            outputDataType: "Byte");

        masked.Should().Be("where(A==-9999,full(A.shape,255),where((A==1),1,0))");
    }

    [UnitTest]
    public void WrapSourceNoDataMask_FiniteNoDataThatFitsOutputType_LeavesExpressionUntouched()
    {
        var result = GdalNoData.WrapSourceNoDataMask(
            "where((A==1),1,0)",
            new GdalNoData.CalcSourceMask('A', -9999d, "-9999"),
            outputDataType: "Float32");

        result.Should().Be("where((A==1),1,0)");
    }

    [UnitTest]
    public void CanHold_ByteCannotHoldNegativeFiniteNoData_Float32Can()
    {
        GdalNoData.CanHold("Byte", -9999d).Should().BeFalse();
        GdalNoData.CanHold("Byte", 255d).Should().BeTrue();
        GdalNoData.CanHold("Float32", -9999d).Should().BeTrue();
    }
}
