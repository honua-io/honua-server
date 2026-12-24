// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class JobExecutionService
{
    public JobExecutionService(
        JobExecutionStorage storage,
        JobExecutionCallbacks callbacks,
        JobExecutionRuntime runtime)
        : this(
            storage.JobQueue,
            storage.JobStore,
            callbacks.Executors,
            runtime.Coordination.CancellationTokens,
            callbacks.TerminalCallbacks,
            storage.LogStore,
            runtime.Logger,
            callbacks.LicensePolicy,
            runtime.Coordination.Wake)
    {
        MaxConcurrentJobs = runtime.Coordination.WorkerOptions?.Value.MaxConcurrentJobs ?? 1;
        DeploymentProbe = runtime.Coordination.DeploymentProbe;
    }

    // Every loop claims and runs one job at a time. With room for more than one, the last loop takes
    // only short kinds, so a Layer publish or export never waits behind a run of long imports.
    internal IReadOnlyList<IReadOnlySet<ExecutionJobKind>> BuildClaimLoopKinds()
    {
        var loopCount = Math.Max(1, MaxConcurrentJobs);
        var shortKinds = _acceptedKinds.Intersect(ShortJobKinds).ToHashSet();
        var reserveShortLoop = loopCount > 1 && shortKinds.Count > 0;
        var loops = new List<IReadOnlySet<ExecutionJobKind>>(loopCount);
        for (var index = 0; index < loopCount; index++)
        {
            loops.Add(reserveShortLoop && index == loopCount - 1 ? shortKinds : _acceptedKinds);
        }

        return loops;
    }
}
