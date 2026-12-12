// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Tests.Features.ProtocolParity;

public enum ParityQuery
{
    AllFeatures,
    SubsetBbox,
    WorldBbox,
    AttributeFilter,
    SingleId,
    PageBeyondEnd,
    InvalidLimit,
}

public static class ParityQueries
{
    public const int PageBeyondEndOffset = 100;
    public const int PageSize = 10;
    public const string MalformedLimit = "abc";

    public static readonly IReadOnlyList<ParityQuery> All = Enum.GetValues<ParityQuery>();

    public static bool ExpectsError(this ParityQuery query) => query == ParityQuery.InvalidLimit;

    public static IReadOnlyList<long> ExpectedIds(this ParityQuery query, ParityLayer layer) => query switch
    {
        ParityQuery.AllFeatures => layer.Features.Select(static feature => feature.Id).ToArray(),
        ParityQuery.SubsetBbox => layer.IdsInside(layer.SubsetBbox),
        ParityQuery.WorldBbox => layer.IdsInside(ParityBbox.World),
        ParityQuery.AttributeFilter => layer.IdsAbovePopulationThreshold(),
        ParityQuery.SingleId => [ParityLayer.SingleFeatureId],
        ParityQuery.PageBeyondEnd => [],
        _ => throw new ArgumentOutOfRangeException(nameof(query), query, "The query expects an error, not features."),
    };
}
