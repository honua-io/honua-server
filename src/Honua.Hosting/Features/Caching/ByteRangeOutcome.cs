// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Caching;

internal enum ByteRangeOutcome
{
    // Malformed, another unit, or several ranges: RFC 9110 lets a server ignore the header and send everything.
    NotApplicable,
    Unsatisfiable,
    Satisfiable
}
