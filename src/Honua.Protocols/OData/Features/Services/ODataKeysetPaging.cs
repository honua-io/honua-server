// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.OData.Services;

// Server-driven paging in the default ObjectId order continues after the last ObjectId returned,
// so every emitted next link stays followable past Limits:Query:MaxOffset and does not drift
// when rows change between pages. An explicit $orderby keeps offset paging.
internal static class ODataKeysetPaging
{
    public static bool AppliesToDefaultOrder(string? orderby) => string.IsNullOrWhiteSpace(orderby);
}

internal readonly record struct ODataPageCursor
{
    public bool UseSkipToken { get; init; }

    public long? AfterObjectId { get; init; }
}
