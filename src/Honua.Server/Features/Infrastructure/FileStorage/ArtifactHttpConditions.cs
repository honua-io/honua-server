// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Caching;
using Microsoft.Net.Http.Headers;

namespace Honua.Server.Features.Infrastructure.FileStorage;

// Storage reads must pin the metadata revision this policy used.
internal static class ArtifactHttpConditions
{
    internal static ArtifactHttpDecision Evaluate(HttpContext context, CloudFile metadata)
    {
        var etag = CreateEntityTag(metadata);
        var lastModified = DateTimeOffset.FromUnixTimeSeconds(metadata.UploadedAt.ToUnixTimeSeconds());
        context.Response.Headers[HeaderNames.ETag] = etag.ToString();
        context.Response.Headers[HeaderNames.LastModified] = lastModified.ToString("R", CultureInfo.InvariantCulture);
        context.Response.Headers[HeaderNames.AcceptRanges] = "bytes";

        var headers = context.Request.Headers;
        if (RepresentationConditions.Evaluate(headers, etag, lastModified) is { } statusCode)
        {
            return new(statusCode, null);
        }

        if (HttpMethods.IsHead(context.Request.Method))
        {
            return new(null, null);
        }

        var range = headers[HeaderNames.Range].ToString();
        return new(null, RepresentationConditions.RangeApplies(headers, etag) ? range : null);
    }

    internal static IResult ReadFailure(HttpContext context, ArtifactRangeOutcome outcome)
    {
        // The metadata snapshot no longer describes acquired bytes (or the provider could
        // not fence them). Do not return its validator as if it described this failure.
        context.Response.Headers.Remove(HeaderNames.ETag);
        context.Response.Headers.Remove(HeaderNames.LastModified);
        context.Response.Headers.Remove(HeaderNames.ContentRange);
        context.Response.Headers.Remove(HeaderNames.AcceptRanges);
        return Results.StatusCode(outcome switch
        {
            ArtifactRangeOutcome.RevisionChanged => StatusCodes.Status412PreconditionFailed,
            ArtifactRangeOutcome.Unsupported => StatusCodes.Status501NotImplemented,
            ArtifactRangeOutcome.NotFound => StatusCodes.Status404NotFound,
            ArtifactRangeOutcome.TooLarge => StatusCodes.Status413PayloadTooLarge,
            _ => throw new InvalidOperationException("The artifact result is not a read failure.")
        });
    }

    internal static EntityTagHeaderValue CreateEntityTag(CloudFile metadata)
    {
        var contentHash = metadata.ContentHash;
        var hasContentHash = contentHash is { Length: 64 } && contentHash.All(Uri.IsHexDigit);
        var revision = metadata.ETag;
        var hasRevision = !string.IsNullOrWhiteSpace(revision) &&
            !revision.StartsWith("W/", StringComparison.OrdinalIgnoreCase) &&
            !revision.StartsWith("legacy-", StringComparison.Ordinal);
        var identity = hasContentHash
            ? "sha256:" + contentHash!.ToUpperInvariant()
            : hasRevision
                ? metadata.Provider + ":" + revision
                : string.Create(CultureInfo.InvariantCulture, $"unversioned:{metadata.SizeBytes}:{metadata.UploadedAt.UtcTicks}");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return new EntityTagHeaderValue($"\"{hash}\"", isWeak: !hasContentHash && !hasRevision);
    }
}

internal readonly record struct ArtifactHttpDecision(int? StatusCode, string? RangeHeader);
