// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal readonly record struct ImageServerExportTilesMosaicSelection
{
    public DateTimeOffset? Timestamp { get; init; }
    public DateTimeOffset? TimeStart { get; init; }
    public ImageServerMosaicRule MosaicRule { get; init; }

    internal static async Task<(ImageServerExportTilesMosaicSelection Selection, IResult? Error)> ResolveAsync(
        HttpContext context,
        (MetadataV2Object Resource, IReadOnlyDictionary<string, StringValues> Values) input,
        CancellationToken cancellationToken)
    {
        var rawTime = ImageServerRequestValues.GetString(input.Values, "time");
        if (!ImageServerMosaicHelpers.TryParseTime(rawTime, out var timestamp, out var timeStart, out var timeError))
        {
            return (default, StandardErrorHelpers.CreateBadRequest(context, timeError ?? "Invalid time parameter."));
        }

        if (ImageServerMosaicHelpers.RequireTemporalMosaicAccess(context, timestamp, timeStart) is { } editionError)
        {
            return (default, editionError);
        }

        var rawMosaicRule = ImageServerRequestValues.GetString(input.Values, "mosaicRule");
        var (parsedMosaicRule, mosaicRuleError) = ParseMosaicRule(context, rawMosaicRule);
        if (mosaicRuleError is not null)
        {
            return (default, mosaicRuleError);
        }

        var maskError = await ImageServerCatalogSecurity.ValidateMosaicAndTimeAsync(
            context,
            input.Resource,
            (timestamp, timeStart, parsedMosaicRule),
            "Tile export references a masked catalog field.",
            cancellationToken).ConfigureAwait(false);
        return maskError is not null
            ? (default, maskError)
            : (new ImageServerExportTilesMosaicSelection { Timestamp = timestamp, TimeStart = timeStart, MosaicRule = parsedMosaicRule }, null);
    }

    private static (ImageServerMosaicRule Rule, IResult? Error) ParseMosaicRule(
        HttpContext context,
        string? rawMosaicRule)
    {
        if (!ImageServerMosaicRule.TryParse(rawMosaicRule, out var rule, out var parseError, out var isNotImplemented))
        {
            return (default, isNotImplemented
                ? StandardErrorHelpers.CreateNotImplemented(context, parseError)
                : StandardErrorHelpers.CreateBadRequest(context, parseError));
        }

        if (!rule.IsSupportedByTileExport)
        {
            return (default, StandardErrorHelpers.CreateNotImplemented(
                context,
                ImageServerMosaicRule.TileExportUnsupportedMethodMessage));
        }

        return (rule, null);
    }
}
