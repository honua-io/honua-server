// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Orchestration.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;

namespace Honua.Server.Features.WorkflowPackages;

internal sealed partial class WorkflowPackageService
{
    private static void ValidateCompiledDefinition(WorkflowDefinition definition, string packageHash)
    {
        var definitionFailures = WorkflowDefinitionValidator.Validate(definition);
        if (definitionFailures.Count == 0)
        {
            return;
        }

        var failures = definitionFailures.Select(MapDefinitionValidationFailure).ToArray();
        throw new WorkflowPackageValidationException(
            WorkflowPackageValidationResult.Failed(failures, packageHash));
    }

    private static WorkflowPackageValidationFailure MapDefinitionValidationFailure(string message)
    {
        if (message.StartsWith("Cron trigger time zone", StringComparison.Ordinal))
        {
            return new WorkflowPackageValidationFailure
            {
                Code = "INVALID_SCHEDULE_TIMEZONE",
                Message = message,
                FieldPath = "schedule.timeZone"
            };
        }

        if (message.StartsWith("Cron trigger", StringComparison.Ordinal))
        {
            return new WorkflowPackageValidationFailure
            {
                Code = "INVALID_SCHEDULE_CRON",
                Message = message,
                FieldPath = "schedule.cronExpression"
            };
        }

        return new WorkflowPackageValidationFailure
        {
            Code = "INVALID_WORKFLOW_DEFINITION",
            Message = message,
            FieldPath = null
        };
    }
}
