// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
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
        IReadOnlySet<string>? hiddenFields = null)
    {
        ArgumentNullException.ThrowIfNull(etagService);
        return FeatureVersionToken.Compute(feature, hiddenFields);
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
            .Any(tag => tag.StartsWith(representationPrefix, StringComparison.Ordinal));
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
