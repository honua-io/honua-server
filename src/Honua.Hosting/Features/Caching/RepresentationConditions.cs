// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Net.Http.Headers;

namespace Honua.Infrastructure.Caching;

// RFC 9110 section 13.2.2 for one representation with a known entity tag and modification time.
internal static class RepresentationConditions
{
    // The status that ends the request, or null when the representation must be sent.
    internal static int? Evaluate(IHeaderDictionary requestHeaders, EntityTagHeaderValue etag, DateTimeOffset lastModified)
    {
        if (requestHeaders.TryGetValue(HeaderNames.IfMatch, out var ifMatch))
        {
            if (TryParseTags(ifMatch.ToString(), out var tags) && !MatchesStrongly(tags, etag))
            {
                return StatusCodes.Status412PreconditionFailed;
            }
        }
        else if (TryReadDate(requestHeaders, HeaderNames.IfUnmodifiedSince, out var unmodifiedSince) && lastModified > unmodifiedSince)
        {
            return StatusCodes.Status412PreconditionFailed;
        }

        if (requestHeaders.TryGetValue(HeaderNames.IfNoneMatch, out var ifNoneMatch))
        {
            return TryParseTags(ifNoneMatch.ToString(), out var tags) && MatchesWeakly(tags, etag)
                ? StatusCodes.Status304NotModified
                : null;
        }

        return TryReadDate(requestHeaders, HeaderNames.IfModifiedSince, out var modifiedSince) && lastModified <= modifiedSince
            ? StatusCodes.Status304NotModified
            : null;
    }

    // Last-Modified cannot be proven strong: an object may change twice within its one-second precision. A strong
    // matching entity tag is the only validator that may resume a range.
    internal static bool RangeApplies(IHeaderDictionary requestHeaders, EntityTagHeaderValue etag)
        => !requestHeaders.TryGetValue(HeaderNames.IfRange, out var ifRange)
           || (EntityTagHeaderValue.TryParse(ifRange.ToString(), out var candidate)
               && candidate.Tag != "*"
               && candidate.Compare(etag, useStrongComparison: true));

    private static bool MatchesStrongly(IList<EntityTagHeaderValue> candidates, EntityTagHeaderValue etag)
        => candidates.Any(candidate => candidate.Tag == "*" || candidate.Compare(etag, useStrongComparison: true));

    private static bool MatchesWeakly(IList<EntityTagHeaderValue> candidates, EntityTagHeaderValue etag)
        => candidates.Any(candidate => candidate.Tag == "*" || candidate.Compare(etag, useStrongComparison: false));

    private static bool TryParseTags(string value, out IList<EntityTagHeaderValue> tags)
        => EntityTagHeaderValue.TryParseList([value], out tags!);

    private static bool TryReadDate(IHeaderDictionary requestHeaders, string headerName, out DateTimeOffset result)
        => HeaderUtilities.TryParseDate(requestHeaders[headerName].ToString(), out result);
}
