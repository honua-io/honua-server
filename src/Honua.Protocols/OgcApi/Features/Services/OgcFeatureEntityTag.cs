// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;

namespace Honua.Protocols.Ogc.Api.Features.Services;

internal static class OgcFeatureEntityTag
{
    private const string RepresentationTagPrefix = "of-";

    public static Feature SelectEntitySnapshot(
        int responseSrid,
        int storageSrid,
        Feature responseFeature,
        Feature? storageSnapshot,
        Feature resolvedFeature)
        => responseSrid == storageSrid
            ? responseFeature
            : storageSnapshot ?? resolvedFeature;

    public static string Compute(
        Feature feature,
        IETagService etagService,
        MetadataV2Object? resource = null)
    {
        ArgumentNullException.ThrowIfNull(etagService);
        return resource is null ? FeatureVersionToken.Compute(feature) : FeatureVersionToken.Compute(feature, resource);
    }

    public static string ComputeRepresentation(byte[] payload, string entityETag, IETagService etagService)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(etagService);

        var entityToken = NormalizeTagToken(entityETag);
        var payloadToken = NormalizeTagToken(etagService.ComputeETag(payload));
        return $"\"{RepresentationTagPrefix}{entityToken}-{payloadToken}\"";
    }

    public static bool MatchesEntityOrRepresentation(
        string precondition,
        string entityETag,
        IETagService etagService,
        bool allowWeak = false)
    {
        ArgumentNullException.ThrowIfNull(etagService);

        if (etagService.MatchesPrecondition(precondition, entityETag))
        {
            return true;
        }

        if (allowWeak && !etagService.IsModified(precondition, entityETag))
        {
            return true;
        }

        var tokens = precondition
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Any(static token => string.Equals(token, "*", StringComparison.Ordinal)))
        {
            return true;
        }

        var entityToken = NormalizeTagToken(entityETag);
        var representationPrefix = string.Concat(RepresentationTagPrefix, entityToken, "-");
        return tokens
            .Select(NormalizeTagToken)
            .Any(tag => tag.StartsWith(representationPrefix, StringComparison.Ordinal)
                || IsDecoratedEntityToken(tag, entityToken));
    }

    private static bool IsDecoratedEntityToken(string candidate, string entityToken)
    {
        var prefix = string.Concat(entityToken, "-g");
        if (!candidate.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var suffix = candidate.AsSpan(prefix.Length);
        var dash = suffix.IndexOf('-');
        var generation = dash < 0 ? suffix : suffix[..dash];
        if (generation.IsEmpty)
        {
            return false;
        }

        foreach (var ch in generation)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return dash < 0 || dash < suffix.Length - 1;
    }

    public readonly record struct PreconditionInput
    {
        public required Feature Existing { get; init; }
        public MetadataV2Object? Resource { get; init; }
        public string? IfMatch { get; init; }
        public string? IfNoneMatch { get; init; }
    }

    public static IResult? ValidatePreconditions(
        HttpContext context,
        PreconditionInput input,
        IETagService etagService)
    {
        var effectiveIfNoneMatch = string.IsNullOrWhiteSpace(input.IfNoneMatch)
            ? context.Request.Headers.IfNoneMatch.ToString()
            : input.IfNoneMatch;
        if (string.IsNullOrWhiteSpace(input.IfMatch) && string.IsNullOrWhiteSpace(effectiveIfNoneMatch))
        {
            return null;
        }

        var etag = Compute(input.Existing, etagService, input.Resource);
        if (!string.IsNullOrWhiteSpace(input.IfMatch) &&
            !MatchesEntityOrRepresentation(input.IfMatch, etag, etagService))
        {
            return Results.Problem(
                statusCode: 412,
                title: "Precondition Failed",
                detail: "The resource has been modified since the provided ETag.");
        }

        if (!string.IsNullOrWhiteSpace(effectiveIfNoneMatch) &&
            MatchesEntityOrRepresentation(effectiveIfNoneMatch, etag, etagService, allowWeak: true))
        {
            return Results.Problem(
                statusCode: 412,
                title: "Precondition Failed",
                detail: "The resource matches the If-None-Match precondition.");
        }

        return null;
    }

    private static string NormalizeTagToken(string etag)
    {
        var token = etag.Trim();
        if (token.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            token = token[2..].Trim();
        }

        return token.Trim('"');
    }
}
