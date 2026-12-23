// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ControlPlane;

internal static class ExecutionWorkerContractCompatibility
{
    internal static string? DescribeRefusal(int requiredContractVersion)
    {
        if (requiredContractVersion < 1)
        {
            return $"The execution worker supports job contract versions up to {ExecutionWorkerLaunch.MaxSupportedContractVersion}, "
                + $"but the job declared invalid contract version {requiredContractVersion}.";
        }

        if (requiredContractVersion > ExecutionWorkerLaunch.MaxSupportedContractVersion)
        {
            return $"The execution worker supports job contract versions up to {ExecutionWorkerLaunch.MaxSupportedContractVersion}, "
                + $"but the job requires version {requiredContractVersion}.";
        }

        return null;
    }
}
