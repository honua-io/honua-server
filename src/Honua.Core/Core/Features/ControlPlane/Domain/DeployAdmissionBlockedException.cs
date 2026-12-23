// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.ControlPlane.Domain;

public enum DeployAdmissionHoldReason
{
    Other,
    DeploymentAlarm
}

public sealed class DeployAdmissionBlockedException(
    string message,
    DeployAdmissionHoldReason reason = DeployAdmissionHoldReason.Other) : InvalidOperationException(message)
{
    public DeployAdmissionHoldReason Reason { get; } = reason;
}
