// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Geometries;

// Deriving from ArgumentException keeps the refusal a bad-input error for the protocols that catch it.
internal sealed class RingNestingLimitException(long workLimit)
    : ArgumentException(string.Create(
        CultureInfo.InvariantCulture,
        $"Polygon geometry exceeds shell containment complexity limit of {workLimit:N0} comparisons: its rings overlap or touch in too many places."));
