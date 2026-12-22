// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.ControlPlane.Domain;

// Thrown by a deploy backend when a provider call failed transiently before the step changed any
// durable state, so the reconciler keeps the operation unchanged and repeats the step next pass.
public sealed class DeployProviderTransientException(string message, Exception innerException)
    : Exception(message, innerException);
