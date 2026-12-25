// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ControlPlane;

internal static class ExecutionJobCancellation
{
    // The reason a compute provider records when this server cancels a job, and the only sign of it in the provider's reports.
    public const string ProviderReason = "Cancelled by Honua control plane";
}
