// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Caching;

namespace Honua.Protocols.OData.Services;

internal readonly record struct ODataPreconditions(string? IfMatch, string? IfNoneMatch)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(IfMatch) && string.IsNullOrWhiteSpace(IfNoneMatch);

    public string? DescribeFailure(IETagService etags, string currentETag)
    {
        if (!string.IsNullOrWhiteSpace(IfMatch) && !etags.MatchesPrecondition(IfMatch, currentETag))
        {
            return "ETag does not match the current resource.";
        }

        return !string.IsNullOrWhiteSpace(IfNoneMatch) && !etags.IsModified(IfNoneMatch, currentETag)
            ? "Resource has not changed."
            : null;
    }
}
