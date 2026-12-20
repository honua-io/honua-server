// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Server.Features.PrintingTools;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.PrintingTools;

[Trait("Tier", "Fast")]
public sealed class PrintCapacitySharingTests
{
    [UnitTest]
    public void PrintQueueAndSyncRenders_AnonymousCallersAtTheirShare_SignedInCallerStillPrints()
    {
        var queue = new PrintQueueSlots();
        var renders = new PrintRenderConcurrencyGate();
        for (var source = 0; source < PrintQueueSlots.Capacity; source++)
        {
            using var anonymous = WorkCaller.Begin(new WorkCaller($"203.0.113.{source}", IsSignedIn: false));
            queue.TryReserve();
            renders.TryAcquire();
        }

        using var signedIn = WorkCaller.Begin(new WorkCaller("reader", IsSignedIn: true));

        queue.TryReserve().Should().NotBeNull();
        renders.TryAcquire().Should().NotBeNull();
    }
}
