// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Caching;

namespace Honua.Protocols.OData.Services;

// The versions an edit was sent against: the conditional headers and the ETag in the body.
internal sealed record ODataEditConditions(string? IfMatch, string? IfNoneMatch, string? BodyETag)
{
    public bool ExpectsVersion => !string.IsNullOrWhiteSpace(IfMatch) || !string.IsNullOrWhiteSpace(BodyETag);

    public bool IsEmpty => !ExpectsVersion && string.IsNullOrWhiteSpace(IfNoneMatch);

    public string? DescribeFailure(IETagService etagService, string currentETag)
    {
        ArgumentNullException.ThrowIfNull(etagService);
        if (!Matches(IfMatch) || !Matches(BodyETag))
        {
            return "ETag does not match the current resource.";
        }

        return !string.IsNullOrWhiteSpace(IfNoneMatch) && !etagService.IsModified(IfNoneMatch, currentETag)
            ? "Resource has not changed."
            : null;

        bool Matches(string? expected)
            => string.IsNullOrWhiteSpace(expected) || etagService.MatchesPrecondition(expected, currentETag);
    }
}
