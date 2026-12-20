// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Server.Features.PrintingTools;
using Honua.Server.Features.PrintingTools.Models;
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

    [UnitTest]
    public void TakeNext_CallerWithFewestQueuedJobsGoesFirst_SignedInBeforeAnonymousOnTies()
    {
        var busy = new WorkCaller("busy", IsSignedIn: true);
        var pending = new List<PrintJob>
        {
            Job("busy-1", busy),
            Job("busy-2", busy),
            Job("busy-3", busy),
            Job("anonymous-1", new WorkCaller("203.0.113.1", IsSignedIn: false)),
            Job("reader-1", new WorkCaller("reader", IsSignedIn: true)),
        };

        var order = Enumerable.Range(0, pending.Count).Select(_ => PrintJobOrder.TakeNext(pending).JobId).ToList();

        order.Should().Equal("reader-1", "anonymous-1", "busy-1", "busy-2", "busy-3");
        pending.Should().BeEmpty();
    }

    private static PrintJob Job(string jobId, WorkCaller submitter)
        => new(jobId, new WebMapDefinition(), "PNG32", "MAP_ONLY", 96, 1) { Submitter = submitter };
}
