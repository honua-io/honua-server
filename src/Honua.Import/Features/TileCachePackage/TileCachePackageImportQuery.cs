// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Honua.Import.TileCachePackage;

// Bound as text so a missing or malformed value gets a message naming it; framework binding
// answers those with an empty 400 before the handler runs. A parameter given with an empty value
// is malformed, not absent, so it never falls back to a default such as a real (non-dry) import.
internal sealed class TileCachePackageImportQuery
{
    [FromQuery(Name = "tilesetId")]
    public string? TilesetId { get; init; }

    [FromQuery(Name = "fileName")]
    public string? FileName { get; init; }

    [FromQuery(Name = "minZoom")]
    public string? MinZoom { get; init; }

    [FromQuery(Name = "maxZoom")]
    public string? MaxZoom { get; init; }

    [FromQuery(Name = "dryRun")]
    public string? DryRun { get; init; }

    public TileCachePackageImportParse Parse()
    {
        if (string.IsNullOrWhiteSpace(TilesetId))
        {
            return TileCachePackageImportParse.Refused("Query parameter 'tilesetId' is required.");
        }

        var (minZoomValid, minZoom) = ParseZoom(MinZoom);
        if (!minZoomValid)
        {
            return TileCachePackageImportParse.Refused("Query parameter 'minZoom' must be an integer.");
        }

        var (maxZoomValid, maxZoom) = ParseZoom(MaxZoom);
        if (!maxZoomValid)
        {
            return TileCachePackageImportParse.Refused("Query parameter 'maxZoom' must be an integer.");
        }

        var dryRun = false;
        if (DryRun is not null && !bool.TryParse(DryRun, out dryRun))
        {
            return TileCachePackageImportParse.Refused("Query parameter 'dryRun' must be true or false.");
        }

        return TileCachePackageImportParse.Accepted(new TileCachePackageImportParameters
        {
            TilesetId = TilesetId,
            FileName = FileName,
            MinZoom = minZoom,
            MaxZoom = maxZoom,
            DryRun = dryRun,
        });
    }

    // The values bind as text for the messages above; the published contract keeps their types.
    public static Task DescribeTypedParametersAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
        {
            parameter.Schema = parameter.Name switch
            {
                "minZoom" or "maxZoom" => new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
                "dryRun" => new OpenApiSchema { Type = JsonSchemaType.Boolean, Default = JsonValue.Create(false) },
                _ => parameter.Schema,
            };
        }

        return Task.CompletedTask;
    }

    private static (bool IsValid, int? Zoom) ParseZoom(string? value)
    {
        if (value is null)
        {
            return (true, null);
        }

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? (true, parsed)
            : (false, null);
    }
}

internal sealed record TileCachePackageImportParse(TileCachePackageImportParameters? Parameters, string? Error)
{
    public static TileCachePackageImportParse Accepted(TileCachePackageImportParameters parameters) => new(parameters, null);

    public static TileCachePackageImportParse Refused(string error) => new(null, error);
}

internal sealed class TileCachePackageImportParameters
{
    public required string TilesetId { get; init; }

    public string? FileName { get; init; }

    public int? MinZoom { get; init; }

    public int? MaxZoom { get; init; }

    public bool DryRun { get; init; }
}
