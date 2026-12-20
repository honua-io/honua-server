// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Honua.Server.Features.Admin;

internal static partial class AdminLayerAuthoringEndpoints
{
    private static readonly (string Name, Symbology3DComparison Comparison)[] _comparisonNames =
    [
        ("equals", Symbology3DComparison.Equals),
        ("notEquals", Symbology3DComparison.NotEquals),
        ("greaterThan", Symbology3DComparison.GreaterThan),
        ("greaterThanOrEqual", Symbology3DComparison.GreaterThanOrEqual),
        ("lessThan", Symbology3DComparison.LessThan),
        ("lessThanOrEqual", Symbology3DComparison.LessThanOrEqual),
    ];

    private static Task<IResult> HandleGetExtrusion(int storageLayerId, HttpContext context) =>
        ReadLayerConfigurationAsync(storageLayerId, context, resource => ExtrusionResponse(storageLayerId, resource));

    private static async Task<IResult> HandleSetExtrusion(int storageLayerId, LayerExtrusionUpdateRequest request, HttpContext context)
    {
        var problem = await WriteLayerConfigurationAsync(storageLayerId, context, resource => ApplyExtrusion(resource, request)).ConfigureAwait(false);
        return problem ?? await ReadLayerConfigurationAsync(storageLayerId, context, resource => ExtrusionResponse(storageLayerId, resource)).ConfigureAwait(false);
    }

    internal static MetadataV2Object ApplyExtrusion(MetadataV2Object resource, LayerExtrusionUpdateRequest request)
    {
        if (request.ClearExtrusion && request.Extrusion is not null)
            throw new LayerConfigurationValidationException("Send extrusion or clearExtrusion, not both.");
        if (request.ClearSymbology3D && request.Symbology3D is not null)
            throw new LayerConfigurationValidationException("Send symbology3D or clearSymbology3D, not both.");
        if (request.Extrusion?.DefaultHeight is { } height && !double.IsFinite(height))
            throw new LayerConfigurationValidationException("defaultHeight must be finite.");
        ThrowIfRefused(LayerExtrusionAuthoring.RefuseInvalidExtrusion(request.Extrusion, resource));

        ThrowIfOverSymbologyLimits(request.Symbology3D?.Rules ?? []);
        var symbology = request.Symbology3D is { } document ? ToSymbology(document) : resource.Symbology3D;
        if (request.Symbology3D is not null)
            ThrowIfRefused(LayerExtrusionAuthoring.RefuseInvalidSymbology(symbology!, resource));

        return resource with
        {
            Extrusion = request.ClearExtrusion
                ? null : LayerExtrusionAuthoring.NormalizeExtrusionUnit(request.Extrusion) ?? resource.Extrusion,
            Symbology3D = request.ClearSymbology3D ? null : symbology
        };
    }

    private static void ThrowIfOverSymbologyLimits(IReadOnlyList<LayerSymbology3DRuleDocument?> rules)
    {
        if (rules.Count > MaxSymbologyRules)
            throw RefusedSymbology($"At most {MaxSymbologyRules} symbology3D rules are allowed.");
        if (rules.Any(static rule => rule?.Attribute?.Length > MaxSymbologyRuleTextLength || rule?.Value?.Length > MaxSymbologyRuleTextLength))
            throw RefusedSymbology($"A symbology3D rule's attribute and value are limited to {MaxSymbologyRuleTextLength} characters.");
    }

    private static void ThrowIfRefused(ProblemHttpResult? refusal)
    {
        if (refusal is not null)
            throw new LayerConfigurationRefusedException(refusal);
    }

    private static LayerConfigurationRefusedException RefusedSymbology(string detail)
        => new(LayerExtrusionAuthoring.SymbologyRefusal(detail));

    private static Symbology3D ToSymbology(LayerSymbology3DDocument document) => new()
    {
        DefaultColor = ToColor(document.DefaultColor),
        DefaultOpacity = document.DefaultOpacity,
        Rules = [.. (document.Rules ?? []).Select(ToRule)]
    };

    private static Symbology3DRule ToRule(LayerSymbology3DRuleDocument? rule)
    {
        if (rule is null)
            throw RefusedSymbology("A symbology3D rule must be an object.");
        return new Symbology3DRule
        {
            Attribute = rule.Attribute?.Trim() ?? string.Empty,
            Comparison = ToComparison(rule.Comparison),
            Value = rule.Value,
            Color = ToColor(rule.Color),
            Opacity = rule.Opacity,
            Visible = rule.Visible
        };
    }

    private static Symbology3DComparison ToComparison(string? name)
    {
        if (name is null)
            return Symbology3DComparison.Equals;
        foreach (var known in _comparisonNames.Where(known => string.Equals(known.Name, name, StringComparison.Ordinal)))
            return known.Comparison;
        throw RefusedSymbology($"A rule comparison must be one of {string.Join(", ", _comparisonNames.Select(static known => known.Name))}.");
    }

    private static Symbology3DColor? ToColor(LayerRgbColor? color)
        => color is null ? null : new Symbology3DColor(ToChannel(color.Red), ToChannel(color.Green), ToChannel(color.Blue));

    private static byte ToChannel(int channel)
        => channel is >= byte.MinValue and <= byte.MaxValue
            ? (byte)channel
            : throw RefusedSymbology("Color channels must be between 0 and 255.");

    private static IResult ExtrusionResponse(int storageLayerId, MetadataV2Object resource)
        => Results.Json(ApiResponse<LayerExtrusionResponse>.CreateSuccess(new()
        {
            StorageLayerId = storageLayerId,
            Extrusion = resource.Extrusion,
            Symbology3D = resource.Symbology3D is { } symbology ? ToDocument(symbology) : null
        }), LayerExtrusionJsonContext.Default.ApiResponseLayerExtrusionResponse);

    private static LayerSymbology3DDocument ToDocument(Symbology3D symbology) => new()
    {
        DefaultColor = ToDocument(symbology.DefaultColor),
        DefaultOpacity = symbology.DefaultOpacity,
        Rules = [.. symbology.Rules.Select(static rule => new LayerSymbology3DRuleDocument
        {
            Attribute = rule.Attribute,
            Comparison = _comparisonNames.FirstOrDefault(known => known.Comparison == rule.Comparison).Name ?? "unknown",
            Value = rule.Value,
            Color = ToDocument(rule.Color),
            Opacity = rule.Opacity,
            Visible = rule.Visible
        })]
    };

    private static LayerRgbColor? ToDocument(Symbology3DColor? color)
        => color is { } rgb ? new LayerRgbColor { Red = rgb.Red, Green = rgb.Green, Blue = rgb.Blue } : null;
}
