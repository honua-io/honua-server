// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Validation;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.OData;

public sealed class ODataPageSizeClampTests
{
    private static ODataValidationService CreateService(int maxPageSize = 1000, int maxRecordCount = 10000)
    {
        var limits = new LimitsOptions
        {
            Query = new QueryLimits { MaxRecordCount = maxRecordCount }
        };
        var validator = new CommonQueryValidator(Options.Create(limits));
        var options = Options.Create(new ODataOptions { MaxPageSize = maxPageSize });
        return new ODataValidationService(validator, options);
    }

    [UnitTest]
    public void ValidateAndNormalizePagination_TopAboveMaxPageSize_ClampsToMaxPageSize()
    {
        var service = CreateService(maxPageSize: 1000);

        var result = service.ValidateAndNormalizePagination(offset: 0, limit: 4000);

        result.IsValid.Should().BeTrue();
        result.Value!.Limit.Should().Be(1000);
        result.Value.Offset.Should().Be(0);
    }

    [UnitTest]
    public void ValidateAndNormalizePagination_TopBelowMaxPageSize_PassesThrough()
    {
        var service = CreateService(maxPageSize: 1000);

        var result = service.ValidateAndNormalizePagination(offset: 0, limit: 50);

        result.IsValid.Should().BeTrue();
        result.Value!.Limit.Should().Be(50);
    }

    [UnitTest]
    public void ValidateAndNormalizePagination_TopEqualsMaxPageSize_PassesThrough()
    {
        var service = CreateService(maxPageSize: 1000);

        var result = service.ValidateAndNormalizePagination(offset: 0, limit: 1000);

        result.IsValid.Should().BeTrue();
        result.Value!.Limit.Should().Be(1000);
    }

    [UnitTest]
    public void ValidateAndNormalizePagination_TopOmitted_DefaultIsClampedToMaxPageSize()
    {
        // QueryLimits.DefaultRecordCount defaults to 1000; a smaller MaxPageSize must
        // still bound the effective default page size.
        var service = CreateService(maxPageSize: 500);

        var result = service.ValidateAndNormalizePagination(offset: 0, limit: null);

        result.IsValid.Should().BeTrue();
        result.Value!.Limit.Should().Be(500);
    }

    [UnitTest]
    public void ValidateAndNormalizePagination_PreservesOffsetWhenClamping()
    {
        var service = CreateService(maxPageSize: 1000);

        var result = service.ValidateAndNormalizePagination(offset: 2000, limit: 8000);

        result.IsValid.Should().BeTrue();
        result.Value!.Offset.Should().Be(2000);
        result.Value.Limit.Should().Be(1000);
    }

    [UnitTest]
    public void ValidateAndNormalizePagination_TopAboveMaxRecordCount_ClampsToMaxPageSize()
    {
        var service = CreateService(maxPageSize: 1000, maxRecordCount: 10000);

        var result = service.ValidateAndNormalizePagination(offset: 0, limit: 50000);

        result.IsValid.Should().BeTrue();
        result.Value!.Limit.Should().Be(1000);
    }

    [UnitTest]
    public void ClampPageSize_LargeValue_ReturnsMaxPageSize()
    {
        var service = CreateService(maxPageSize: 1000);

        service.ClampPageSize(10000).Should().Be(1000);
        service.MaxPageSize.Should().Be(1000);
    }

    [UnitTest]
    public void ClampPageSize_NegativeValue_ReturnsMaxPageSize()
    {
        var service = CreateService(maxPageSize: 1000);

        service.ClampPageSize(-5).Should().Be(1000);
    }

    [UnitTest]
    public void ClampPageSize_Zero_ReturnsZero()
    {
        // OData v4 $top=0 requests a deliberately empty page; the explicit zero must be
        // preserved rather than promoted to a full server page.
        var service = CreateService(maxPageSize: 1000);

        service.ClampPageSize(0).Should().Be(0);
    }

    [UnitTest]
    public void ValidateAndNormalizePagination_TopZero_ReturnsZeroLimit()
    {
        // $top=0 is a valid OData v4 request (empty value, commonly with $count=true).
        // It must validate (no 400) and yield an effective page size of 0.
        var service = CreateService(maxPageSize: 1000);

        var result = service.ValidateAndNormalizePagination(offset: 0, limit: 0);

        result.IsValid.Should().BeTrue();
        result.Value!.Limit.Should().Be(0);
        result.Value.Offset.Should().Be(0);
    }

    [UnitTest]
    public void ValidateAndNormalizePagination_NegativeTop_FailsValidation()
    {
        // A negative $top remains a 400; only $top=0 (not < 0) is allowed.
        var service = CreateService(maxPageSize: 1000);

        var result = service.ValidateAndNormalizePagination(offset: 0, limit: -1);

        result.IsValid.Should().BeFalse();
    }

    [UnitTest]
    public void ClampPageSize_SmallValue_ReturnsRequestedSize()
    {
        var service = CreateService(maxPageSize: 1000);

        service.ClampPageSize(250).Should().Be(250);
    }
}
