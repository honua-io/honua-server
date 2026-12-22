// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FeatureStore.Abstractions;

// Nothing was written.
internal sealed class ExpectedAbsenceException(string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    // The caller can search again at once and find the row.
    public bool RowAppeared { get; init; }
}
