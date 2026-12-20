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

        var bands = ResolvePair(lookup, ("bands", "bidx"), CompareListValues);
        if (!bands.IsSuccess)
        {
            return FailErr(bands.Error!);
        }

        var colormapName = ResolvePair(lookup, ("colormapName", "colormap_name"), CompareListValues);
        if (!colormapName.IsSuccess)
        {
            return FailErr(colormapName.Error!);
        }

        var returnMask = ResolvePair(lookup, ("returnMask", "return_mask"), CompareListValues);
        if (!returnMask.IsSuccess)
        {
            return FailErr(returnMask.Error!);
        }

        var algParams = ResolvePair(lookup, ("algorithmParams", "algorithm_params"), CompareJsonValues);
        if (!algParams.IsSuccess)
        {
            return FailErr(algParams.Error!);
        }

        var raw = new RawInputs(
            bands.Value,
            GetSingle(lookup, "expression"),
            GetList(lookup, "rescale"),
            colormapName.Value,
            GetSingle(lookup, "colormap"),
            GetSingle(lookup, "nodata"),
            GetSingle(lookup, "resampling"),
            returnMask.Value,
            GetSingle(lookup, "algorithm"),
            algParams.Value,
            GetSingle(lookup, "format"));

        return raw.HasAny ? BuildSpec(raw) : RasterRenderSpecBindResult.Success(RasterRenderSpec.Default);
    }

    private static RasterRenderSpecBindResult BuildSpec(RawInputs raw)
    {
        var bands = ParseBands(raw.Bands);
        var expression = ParseExpression(raw.Expression);
        var rescale = ParseRescale(raw.Rescale);
        var colormap = ParseColormap(raw.Colormap);
        var noData = ParseNoData(raw.NoData);
        var resampling = ParseResampling(raw.Resampling);
        var returnMask = ParseReturnMask(raw.ReturnMask);
        var algorithmParams = ParseAlgorithmParams(raw.AlgorithmParams);
        var format = ParseFormat(raw.Format);

        var firstError = bands.Error ?? expression.Error ?? rescale.Error ?? colormap.Error ??
                         noData.Error ?? resampling.Error ?? returnMask.Error ??
                         algorithmParams.Error ?? format.Error;
        if (firstError is not null)
        {
            return FailErr(firstError);
        }

        var colormapName = raw.ColormapName.Count > 0 && !string.IsNullOrWhiteSpace(raw.ColormapName[0])
            ? raw.ColormapName[0].Trim()
            : null;
        if (bands.Value is not null && expression.Value is not null)
        {
            return RasterRenderSpecBindResult.Fail("conflicting_parameter", "Parameters 'bands' and 'expression' are mutually exclusive.");
        }

        if (colormapName is not null && (colormap.Value.Points is not null || colormap.Value.Intervals is not null))
        {
            return RasterRenderSpecBindResult.Fail("conflicting_parameter", "Parameters 'colormapName' and 'colormap' are mutually exclusive.");
        }

        return RasterRenderSpecBindResult.Success(new RasterRenderSpec
        {
            Bands = bands.Value,
            Expression = expression.Value,
            Rescale = rescale.Value,
            ColormapName = colormapName,
            Colormap = colormap.Value.Points,
            ColormapIntervals = colormap.Value.Intervals,
            NoData = noData.Value,
            Resampling = resampling.Value,
            ReturnMask = returnMask.Value,
            Algorithm = raw.Algorithm?.Trim(),
            AlgorithmParams = algorithmParams.Value,
            Format = format.Value,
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

    private static ParseValue<IReadOnlyList<string>> ResolvePair(
        Dictionary<string, IReadOnlyList<string>> lookup,
        (string Canonical, string Alias) pair,
        Func<IReadOnlyList<string>, IReadOnlyList<string>, bool> areEqual)
    {
        var canonical = GetList(lookup, pair.Canonical);
        var alias = GetList(lookup, pair.Alias);
        if (canonical.Count == 0)
        {
            return ParseValue<IReadOnlyList<string>>.Ok(alias);
        }

        if (alias.Count == 0)
        {
            return ParseValue<IReadOnlyList<string>>.Ok(canonical);
        }

        return areEqual(canonical, alias)
            ? ParseValue<IReadOnlyList<string>>.Ok(canonical)
            : ParseValue<IReadOnlyList<string>>.Fail(
                "conflicting_parameter",
                $"Conflicting values supplied for '{pair.Canonical}' and '{pair.Alias}'.");
    }

    private static bool CompareListValues(IReadOnlyList<string> left, IReadOnlyList<string> right)
        => SplitCommaValues(left).SequenceEqual(SplitCommaValues(right), StringComparer.OrdinalIgnoreCase);

    private static bool CompareJsonValues(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != 1 || right.Count != 1)
        {
            return left.SequenceEqual(right, StringComparer.Ordinal);
        }

        try
        {
            using var leftDoc = JsonDocument.Parse(left[0]);
            using var rightDoc = JsonDocument.Parse(right[0]);
            return string.Equals(
                RasterRenderSpec.CanonicalizeJson(leftDoc.RootElement),
                RasterRenderSpec.CanonicalizeJson(rightDoc.RootElement),
                StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return string.Equals(left[0], right[0], StringComparison.Ordinal);
        }
    }

    private static string[] SplitCommaValues(IReadOnlyList<string> values)
        => values.SelectMany(static v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();

    private static ParseValue<IReadOnlyList<int>?> ParseBands(IReadOnlyList<string> raw)
    {
        if (raw.Count == 0)
        {
            return ParseValue<IReadOnlyList<int>?>.Ok(null);
        }

        var tokens = SplitCommaValues(raw);
        if (tokens.Length is 0 or > RasterRenderSpec.MaxBands)
        {
            return ParseValue<IReadOnlyList<int>?>.Fail(
                "invalid_parameter",
                $"Parameter 'bands' must specify between 1 and {RasterRenderSpec.MaxBands} band indices.");
        }

        var parsed = new int[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!int.TryParse(tokens[i], NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index < 1)
            {
                return ParseValue<IReadOnlyList<int>?>.Fail("invalid_parameter", $"Invalid band index '{tokens[i]}'.");
            }

            parsed[i] = index;
        }

        return ParseValue<IReadOnlyList<int>?>.Ok(parsed);
    }

    private static ParseValue<RasterExpression?> ParseExpression(string? raw)
    {
        if (raw is null)
        {
            return ParseValue<RasterExpression?>.Ok(null);
        }

        try
        {
            return ParseValue<RasterExpression?>.Ok(RasterExpressionParser.Parse(raw));
        }
        catch (RasterExpressionException ex)
        {
            return ParseValue<RasterExpression?>.Fail(ex.Code, ex.Message, ex.Position);
        }
    }

    private readonly record struct ParseValue<T>(T Value, RasterRenderSpecBindError? Error)
    {
        public bool IsSuccess => Error is null;

        public static ParseValue<T> Ok(T value) => new(value, null);

        public static ParseValue<T> Fail(string code, string message, int? position = null)
            => new(default!, new RasterRenderSpecBindError(code, message, position));
    }

    private readonly record struct ParsedColormap(RasterColormap? Points, IReadOnlyList<RasterColormapInterval>? Intervals);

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
        string? Format)
    {
        public bool HasAny => Bands.Count > 0 || Expression is not null || Rescale.Count > 0 ||
                              ColormapName.Count > 0 || Colormap is not null || NoData is not null ||
                              Resampling is not null || ReturnMask.Count > 0 || Algorithm is not null ||
                              AlgorithmParams.Count > 0 || Format is not null;
    }
}
