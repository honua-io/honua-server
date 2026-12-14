// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Console.Domain;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;

namespace Honua.Server.Features.Console;

// A content item's ETag is its generation. A write that sends If-Match is bound to the generation the
// caller read, and is refused with 412 when the item has changed since; a write without it is last-writer-wins.
internal static class ConsoleContentPreconditions
{
    public static void WriteETag(HttpContext context, ConsoleContentItem item)
        => context.Response.Headers.ETag = ETagFor(item).ToString();

    // The expected generation is null without If-Match, or for If-Match: *, which only requires the item to exist.
    public static bool TryBindWrite(HttpRequest request, ConsoleContentItem current, out long? expectedGeneration)
    {
        expectedGeneration = null;
        if (request.Headers.IfMatch.Count == 0)
        {
            return true;
        }

        if (!EntityTagHeaderValue.TryParseList([request.Headers.IfMatch.ToString()], out var tags) || tags is null)
        {
            return false;
        }

        if (tags.Any(tag => tag.Tag == "*"))
        {
            return true;
        }

        var currentTag = ETagFor(current);
        if (!tags.Any(tag => tag.Compare(currentTag, useStrongComparison: true)))
        {
            return false;
        }

        expectedGeneration = current.Generation ?? 0;
        return true;
    }

    public static ProblemHttpResult PreconditionFailed()
        => TypedResults.Problem(
            title: "Precondition Failed",
            detail: "The Console content item changed after it was read. GET it again for the current ETag, then retry.",
            statusCode: StatusCodes.Status412PreconditionFailed);

    private static EntityTagHeaderValue ETagFor(ConsoleContentItem item)
        => new($"\"{(item.Generation ?? 0).ToString(CultureInfo.InvariantCulture)}\"");
}
