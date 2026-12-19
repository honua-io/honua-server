// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Server.Features.DataEnrichment;
using Honua.Server.Features.Protocols.SpatialAnalytics;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Honua.Server.Tests.Features.Security;

public sealed class Wave5ServerMask403Tests
{
    [UnitTest]
    public void MapEnrichmentExecutionFailure_ResourceAccessDeniedException_Returns403Forbidden()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/enrichment/enrich";

        var result = DataEnrichmentRequestHandlers.MapEnrichmentExecutionFailure(
            context,
            new ResourceAccessDeniedException());

        (result as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public void SpatialAnalyticsCreateReaderFailureResult_ResourceAccessDeniedException_Returns403Forbidden()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/analytics/buffer-aggregate";

        var result = SpatialAnalyticsRequestHandlers.CreateReaderFailureResult(
            context,
            "buffer-aggregate",
            new ResourceAccessDeniedException());

        (result as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public void SpatialAnalyticsCreateReaderFailureResult_MaskedFieldReferenceException_Returns400BadRequest()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/analytics/spatial-join";

        var result = SpatialAnalyticsRequestHandlers.CreateReaderFailureResult(
            context,
            "spatial-join",
            new MaskedFieldReferenceException("secret"));

        (result as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }
}
