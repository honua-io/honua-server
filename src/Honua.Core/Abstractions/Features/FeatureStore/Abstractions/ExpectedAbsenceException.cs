// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FeatureStore.Abstractions;

// Nothing was written.
internal sealed class ExpectedAbsenceException(string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    // The stored rows have changed since the caller searched, and a new search shows how.
    public bool LookAgain { get; init; }
}
