// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Rendering;

public sealed record RasterRenderSpecBindError(string Code, string Message, int? Position = null);

public sealed record RasterRenderSpecBindResult(
    bool IsSuccess,
    RasterRenderSpec? Spec,
    RasterRenderSpecBindError? Error)
{
    public static RasterRenderSpecBindResult Success(RasterRenderSpec spec) => new(true, spec, null);
    public static RasterRenderSpecBindResult Fail(string code, string message, int? position = null)
        => new(false, null, new RasterRenderSpecBindError(code, message, position));
}

public static partial class RasterRenderSpecQueryBinder
{
    private static readonly string[] UnsupportedParameters = ["color_formula", "unscale", "reproject"];

    public static RasterRenderSpecBindResult TryBind(IReadOnlyDictionary<string, IReadOnlyList<string>> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var lookup = new Dictionary<string, IReadOnlyList<string>>(query, StringComparer.OrdinalIgnoreCase);

        if (FindUnsupportedParameter(lookup) is { } unsupported)
        {
            return RasterRenderSpecBindResult.Fail("unsupported_parameter", $"Parameter '{unsupported}' is not supported.");
        }

        if (!TryResolvePair(lookup, ("bands", "bidx"), out var rawBands, out var bandsErr))
        {
            return FailErr(bandsErr!);
        }

        if (!TryResolvePair(lookup, ("colormapName", "colormap_name"), out var rawColormapName, out var cmapErr))
        {
            return FailErr(cmapErr!);
        }

        if (!TryResolvePair(lookup, ("returnMask", "return_mask"), out var rawReturnMask, out var maskErr))
        {
            return FailErr(maskErr!);
        }

        if (!TryResolvePair(lookup, ("algorithmParams", "algorithm_params"), out var rawAlgParams, out var algErr))
        {
            return FailErr(algErr!);
        }

        var rawExpression = GetSingle(lookup, "expression");
        var rawRescale = GetList(lookup, "rescale");
        var rawColormap = GetSingle(lookup, "colormap");
        var rawNoData = GetSingle(lookup, "nodata");
        var rawResampling = GetSingle(lookup, "resampling");
        var rawAlgorithm = GetSingle(lookup, "algorithm");
        var rawFormat = GetSingle(lookup, "format");

        var hasAny = rawBands.Count > 0 || rawExpression is not null || rawRescale.Count > 0 ||
                     rawColormapName.Count > 0 || rawColormap is not null || rawNoData is not null ||
                     rawResampling is not null || rawReturnMask.Count > 0 || rawAlgorithm is not null ||
                     rawAlgParams.Count > 0 || rawFormat is not null;
        if (!hasAny)
        {
            return RasterRenderSpecBindResult.Success(RasterRenderSpec.Default);
        }

        return BuildSpec(new RawInputs(
            rawBands, rawExpression, rawRescale, rawColormapName, rawColormap,
            rawNoData, rawResampling, rawReturnMask, rawAlgorithm, rawAlgParams, rawFormat));
    }

    private static RasterRenderSpecBindResult BuildSpec(RawInputs raw)
    {
        if (!TryParseBands(raw.Bands, out var bands, out var err) ||
            !TryParseExpression(raw.Expression, out var expression, out err) ||
            !TryParseRescale(raw.Rescale, out var rescale, out err) ||
            !TryParseColormap(raw.Colormap, out var colormap, out err) ||
            !TryParseNoData(raw.NoData, out var noData, out err) ||
            !TryParseResampling(raw.Resampling, out var resampling, out err) ||
            !TryParseReturnMask(raw.ReturnMask, out var returnMask, out err) ||
            !TryParseAlgorithmParams(raw.AlgorithmParams, out var algorithmParams, out err) ||
            !TryParseFormat(raw.Format, out var format, out err))
        {
            return FailErr(err!);
        }

        var colormapName = raw.ColormapName.Count > 0 && !string.IsNullOrWhiteSpace(raw.ColormapName[0])
            ? raw.ColormapName[0].Trim()
            : null;
        if (bands is not null && expression is not null)
        {
            return RasterRenderSpecBindResult.Fail("conflicting_parameter", "Parameters 'bands' and 'expression' are mutually exclusive.");
        }

        if (colormapName is not null && colormap is not null)
        {
            return RasterRenderSpecBindResult.Fail("conflicting_parameter", "Parameters 'colormapName' and 'colormap' are mutually exclusive.");
        }

        return RasterRenderSpecBindResult.Success(new RasterRenderSpec
        {
            Bands = bands,
            Expression = expression,
            Rescale = rescale,
            ColormapName = colormapName,
            Colormap = colormap,
            NoData = noData,
            Resampling = resampling,
            ReturnMask = returnMask,
            Algorithm = raw.Algorithm?.Trim(),
            AlgorithmParams = algorithmParams,
            Format = format,
            IsDefault = false,
        });
    }

    private static string? FindUnsupportedParameter(Dictionary<string, IReadOnlyList<string>> lookup)
        => UnsupportedParameters.FirstOrDefault(lookup.ContainsKey);

    private static RasterRenderSpecBindResult FailErr(RasterRenderSpecBindError error)
        => new(false, null, error);

    private static string? GetSingle(Dictionary<string, IReadOnlyList<string>> lookup, string key)
        => lookup.TryGetValue(key, out var values) && values.Count > 0 ? values[0] : null;

    private static IReadOnlyList<string> GetList(Dictionary<string, IReadOnlyList<string>> lookup, string key)
        => lookup.TryGetValue(key, out var values) ? values : [];

    private static bool TryResolvePair(
        Dictionary<string, IReadOnlyList<string>> lookup,
        (string Canonical, string Alias) pair,
        out IReadOnlyList<string> resolved,
        out RasterRenderSpecBindError? error)
    {
        var canonicalValues = GetList(lookup, pair.Canonical);
        var aliasValues = GetList(lookup, pair.Alias);
        error = null;
        if (canonicalValues.Count == 0)
        {
            resolved = aliasValues;
            return true;
        }

        if (aliasValues.Count == 0)
        {
            resolved = canonicalValues;
            return true;
        }

        var left = SplitCommaValues(canonicalValues);
        var right = SplitCommaValues(aliasValues);
        if (!left.SequenceEqual(right, StringComparer.OrdinalIgnoreCase))
        {
            resolved = [];
            error = new RasterRenderSpecBindError(
                "conflicting_parameter",
                $"Conflicting values supplied for '{pair.Canonical}' and '{pair.Alias}'.");
            return false;
        }

        resolved = canonicalValues;
        return true;
    }

    private static string[] SplitCommaValues(IReadOnlyList<string> values)
        => values.SelectMany(static v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();

    private static bool TryParseBands(IReadOnlyList<string> raw, out IReadOnlyList<int>? bands, out RasterRenderSpecBindError? error)
    {
        bands = null;
        error = null;
        if (raw.Count == 0)
        {
            return true;
        }

        var tokens = SplitCommaValues(raw);
        if (tokens.Length is 0 or > RasterRenderSpec.MaxBands)
        {
            error = new("invalid_parameter", $"Parameter 'bands' must specify between 1 and {RasterRenderSpec.MaxBands} band indices.");
            return false;
        }

        var parsed = new int[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!int.TryParse(tokens[i], NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index < 1)
            {
                error = new("invalid_parameter", $"Invalid band index '{tokens[i]}'.");
                return false;
            }

            parsed[i] = index;
        }

        bands = parsed;
        return true;
    }

    private static bool TryParseExpression(string? raw, out RasterExpression? expression, out RasterRenderSpecBindError? error)
    {
        expression = null;
        error = null;
        if (raw is null)
        {
            return true;
        }

        try
        {
            expression = RasterExpressionParser.Parse(raw);
            return true;
        }
        catch (RasterExpressionException ex)
        {
            error = new(ex.Code, ex.Message, ex.Position);
            return false;
        }
    }

    private sealed record RawInputs(
        IReadOnlyList<string> Bands,
        string? Expression,
        IReadOnlyList<string> Rescale,
        IReadOnlyList<string> ColormapName,
        string? Colormap,
        string? NoData,
        string? Resampling,
        IReadOnlyList<string> ReturnMask,
        string? Algorithm,
        IReadOnlyList<string> AlgorithmParams,
        string? Format);
}
