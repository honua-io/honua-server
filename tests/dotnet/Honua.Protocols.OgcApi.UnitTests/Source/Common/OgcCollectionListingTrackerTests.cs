// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Common;

[Trait("Category", "Unit")]
[Trait("Tier", "Fast")]
public sealed class OgcCollectionListingTrackerTests
{
    private readonly DefaultHttpContext _context = new();

    [UnitTest]
    public void Complete_OneSourceDriftedFromItsPublishedSchema_KeepsTheRestUncached()
    {
        var tracker = new OgcCollectionListingTracker(_context);

        tracker.TryRecordUnavailable(new SourceSchemaDriftException("drifted"), CancellationToken.None).Should().BeTrue();

        tracker.Complete<string>(["healthy", null]).Should().Equal("healthy");
        _context.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [UnitTest]
    public void Complete_EverySourceDrifted_RethrowsTheFirstFailure()
    {
        var tracker = new OgcCollectionListingTracker(_context);
        var first = new SourceSchemaDriftException("first");
        tracker.TryRecordUnavailable(first, CancellationToken.None);
        tracker.TryRecordUnavailable(new SourceSchemaDriftException("second"), CancellationToken.None);

        var complete = () => tracker.Complete<string>([null, null]);

        complete.Should().Throw<SourceSchemaDriftException>().Which.Should().BeSameAs(first);
    }

    [UnitTest]
    public void Complete_EverySourceAvailable_LeavesTheResponseCacheable()
    {
        var tracker = new OgcCollectionListingTracker(_context);

        tracker.Complete<string>(["healthy"]).Should().Equal("healthy");

        _context.Response.Headers.ContainsKey("Cache-Control").Should().BeFalse();
    }

    [UnitTest]
    public void TryRecordUnavailable_UnrelatedFailure_IsNotRecorded()
        => new OgcCollectionListingTracker(_context)
            .TryRecordUnavailable(new InvalidOperationException("defect"), CancellationToken.None).Should().BeFalse();
}
