// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Authentication;

// The policy was read and covers the layer, but no row predicate can be built from it, so reads of the layer are
// refused. A failure without this marker means the policy or the metadata could not be read.
internal interface IUnenforceableReadPolicyFailure;

// Two types because request handlers answer an invalid argument and an invalid operation differently.
internal sealed class InvalidReadPolicyRestrictionException(ArgumentException cause)
    : ArgumentException(cause.Message, cause), IUnenforceableReadPolicyFailure;

internal sealed class UntranslatableReadPolicyException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException), IUnenforceableReadPolicyFailure;
