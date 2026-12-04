// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Import.Domain;

public enum ImportFailureKind
{
    // The source was read but its data cannot be imported as given; the caller must change the data or the request.
    Unimportable,

    // The target table is owned by someone else, already exists, or has dependants.
    Conflict,

    // The server failed for a reason unrelated to the source data.
    ServerFault,
}
