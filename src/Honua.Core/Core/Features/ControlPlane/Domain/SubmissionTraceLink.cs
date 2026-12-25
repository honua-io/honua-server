// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;

namespace Honua.Core.Features.ControlPlane.Domain;

// A durable job runs after a queue hop, often on another node, so the submission is linked and not
// made the parent: the execution keeps its own trace and stays navigable from the request.
public static class SubmissionTraceLink
{
    public static ActivityLink[]? Create(OperationAuditInfo audit)
    {
        ArgumentNullException.ThrowIfNull(audit);
        return !string.IsNullOrWhiteSpace(audit.TraceParent)
            && ActivityContext.TryParse(audit.TraceParent, audit.TraceState, isRemote: true, out var submission)
            && submission.TraceId != Activity.Current?.TraceId
                ? [new ActivityLink(submission)]
                : null;
    }
}
