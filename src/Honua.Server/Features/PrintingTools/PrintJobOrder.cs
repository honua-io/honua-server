// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Server.Features.PrintingTools.Models;

namespace Honua.Server.Features.PrintingTools;

// Queued jobs run caller by caller: the submitter with the fewest jobs waiting goes next, signed-in
// callers and server work before anonymous callers, then oldest first.
internal static class PrintJobOrder
{
    public static PrintJob TakeNext(List<PrintJob> pending)
    {
        var next = pending
            .Select((job, arrival) => (Job: job, Arrival: arrival))
            .OrderBy(entry => pending.Count(other => other.Submitter == entry.Job.Submitter))
            .ThenBy(static entry => entry.Job.Submitter is { IsSignedIn: false } ? 1 : 0)
            .ThenBy(static entry => entry.Arrival)
            .First();
        pending.RemoveAt(next.Arrival);
        return next.Job;
    }
}
