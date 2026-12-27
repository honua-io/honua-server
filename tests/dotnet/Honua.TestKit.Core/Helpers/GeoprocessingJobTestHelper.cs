// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.TestKit.Helpers;

public static class GeoprocessingJobTestHelper
{
    private const string StepInputPrefix = "honua.geoprocessing.step.";
    private const string ProcessDefinitionsKey = "honua.geoprocessing.process_definitions";

    public static ExecutionJobRecord CreateStepJob(
        string operationId,
        string processId,
        params (string Name, string Value)[] inputs)
    {
        var parameters = inputs.ToDictionary(
            kv => StepInputPrefix + "0." + kv.Name,
            kv => kv.Value);
        parameters[ProcessDefinitionsKey] = processId;
        parameters["protocolProcessId"] = processId;
        return new ExecutionJobRecord
        {
            OperationId = operationId,
            AttemptCount = 1,
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = new OperationAuditInfo
            {
                RequestedBy = "alice",
                SubmitterSecurityContext = new JobSecurityContext("alice", "tenant-a", []) { OwnerActorId = "alice" },
            },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = processId,
                Parameters = parameters,
            },
        };
    }
}
