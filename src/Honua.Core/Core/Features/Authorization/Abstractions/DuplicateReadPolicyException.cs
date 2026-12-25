// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Authorization.Abstractions;

// Its message is shown to the caller, so a store throws it only for a policy that already exists.
public sealed class DuplicateReadPolicyException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);
