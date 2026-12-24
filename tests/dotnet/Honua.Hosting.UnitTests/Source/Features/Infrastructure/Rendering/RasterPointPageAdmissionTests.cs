// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

public sealed class RasterPointPageAdmissionTests
{
    private const int PageSize = 1024;
    private readonly RasterRenderCapacityLimiter _limiter = new(3, 360_000, TimeSpan.Zero);

    [UnitTest]
    public async Task TryReservePointPage_SameCaller_ChargesCanvasBytesWithoutTakingAnotherSlot()
    {
        using var caller = WorkCaller.Begin(WorkCaller.SignedIn("map"));
        using var canvas = await _limiter.TryAcquireAsync(100, 100, CancellationToken.None);

        // The larger canvas fits in free memory but exceeds this caller's share while the page is held.
        using (var page = canvas!.TryReservePointPage(PageSize))
        {
            page.Should().NotBeNull();
            using var large = await _limiter.TryAcquireAsync(256, 192, CancellationToken.None);
            large.Should().BeNull();
            using var small = await _limiter.TryAcquireAsync(100, 100, CancellationToken.None);
            small.Should().NotBeNull();
        }

        using var recovered = await _limiter.TryAcquireAsync(256, 192, CancellationToken.None);
        recovered.Should().NotBeNull();
    }

    [UnitTest]
    public async Task TryReservePointPage_CallerAlreadyHasLargeCanvas_DeclinesOptionalRead()
    {
        using var caller = WorkCaller.Begin(WorkCaller.SignedIn("map"));
        using var canvas = await _limiter.TryAcquireAsync(100, 100, CancellationToken.None);
        using var large = await _limiter.TryAcquireAsync(256, 192, CancellationToken.None);
        large.Should().NotBeNull();

        using var page = canvas!.TryReservePointPage(PageSize);

        page.Should().BeNull();
    }

    [UnitTest]
    public async Task TryReservePointPage_DifferentAmbientCaller_DeclinesOptionalRead()
    {
        using var caller = WorkCaller.Begin(WorkCaller.SignedIn("map"));
        using var canvas = await _limiter.TryAcquireAsync(100, 100, CancellationToken.None);

        using (WorkCaller.Begin(WorkCaller.SignedIn("other")))
        {
            using var denied = canvas!.TryReservePointPage(PageSize);
            denied.Should().BeNull();
        }

        using var page = canvas!.TryReservePointPage(PageSize);
        page.Should().NotBeNull();
    }
}
