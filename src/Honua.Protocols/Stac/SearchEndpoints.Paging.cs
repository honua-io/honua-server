// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Stac;
using Honua.Protocols.Stac.Models;
using Honua.Protocols.Stac.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Stac;

internal static partial class SearchEndpoints
{
    private readonly record struct SearchOffsetCheck
    {
        public required int Offset { get; init; }
        public required int TargetCount { get; init; }
        public bool OmitCount { get; init; }
    }

    private static IResult? ValidateSearchOffsetLimits(HttpContext context, SearchOffsetCheck paging, Activity? activity)
    {
        var (maximum, failure, advice) = ReadableOffsetLimit(context, paging);
        if (paging.Offset <= maximum)
        {
            return null;
        }

        StacTelemetry.SetFailed(activity, failure);
        return StandardErrorHelpers.CreateBadRequest(
            context,
            string.Create(CultureInfo.InvariantCulture, $"offset ({paging.Offset}) exceeds the maximum supported offset of {maximum}{advice}"));
    }

    private static bool IsReadableOffset(HttpContext context, SearchOffsetCheck paging)
        => paging.Offset <= ReadableOffsetLimit(context, paging).Maximum;

    private static (int Maximum, string Failure, string Advice) ReadableOffsetLimit(HttpContext context, SearchOffsetCheck paging)
    {
        var maxOffset = StacConstants.ResolveMaxOffset(context);
        return paging.OmitCount && paging.TargetCount > 1 && paging.Offset <= maxOffset
            ? (Math.Min(maxOffset, StacConstants.MaxOmitCountSearchOffset),
                "omit_count_offset_limit_exceeded",
                " for multi-collection search without exact counts. Narrow collections to a single collection to page further.")
            : (maxOffset, "offset_limit_exceeded", ".");
    }

    [RequiresPublishedLayerScope]
    private static async Task<(int LocalOffset, int RemainingSkip, bool Exhausted)> AdvanceOmitCountSkipAsync(
        (IFeatureReader Reader, int StorageLayerId) target,
        (FeatureQuery Query, int TargetCount, int RemainingSkip) paging,
        CancellationToken cancellationToken)
    {
        if (paging.TargetCount == 1)
        {
            return (paging.RemainingSkip, 0, false);
        }

        var localOffset = 0;
        var remainingSkip = paging.RemainingSkip;
        while (remainingSkip > 0)
        {
            var skipPage = await StacPageReader.ReadAsync(
                target.Reader,
                target.StorageLayerId,
                paging.Query with { Offset = localOffset, Limit = Math.Min(remainingSkip, StacConstants.MaxSearchLimit) },
                true,
                cancellationToken);
            remainingSkip -= skipPage.Items.Length;
            localOffset += skipPage.Items.Length;
            if (!skipPage.HasMoreResults || skipPage.Items.IsEmpty)
            {
                return (localOffset, remainingSkip, true);
            }
        }

        return (localOffset, remainingSkip, false);
    }
}
