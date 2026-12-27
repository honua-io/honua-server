// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Rendering;

public sealed record RasterRenderSpecBindResult
{
    public bool IsSuccess => Error is null;

    public RasterRenderSpec? Spec { get; init; }

    public RasterRenderError? Error { get; init; }

    public static RasterRenderSpecBindResult Success(RasterRenderSpec spec) => new() { Spec = spec };

    public static RasterRenderSpecBindResult Fail(string code, string message)
        => new() { Error = new RasterRenderError(code, message) };

    public static RasterRenderSpecBindResult Fail(string code, string message, IReadOnlyList<string>? parameters)
        => new() { Error = new RasterRenderError(code, message) { Parameters = parameters } };

    public static RasterRenderSpecBindResult FromError(RasterRenderError error)
        => new() { Error = error };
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
            return RasterRenderSpecBindResult.Fail(
                RasterRenderErrorCodes.UnsupportedParameter,
                $"Parameter '{unsupported}' is not supported.",
                [unsupported]);
        }

        var rawResult = ReadRawInputs(lookup);
        if (rawResult.Error is not null)
        {
            return RasterRenderSpecBindResult.FromError(rawResult.Error);
        }

        return rawResult.Value.HasAny
            ? BuildSpec(rawResult.Value)
            : RasterRenderSpecBindResult.Success(RasterRenderSpec.Default);
    }

    private static ParseValue<RawInputs> ReadRawInputs(Dictionary<string, IReadOnlyList<string>> lookup)
    {
        var bands = ResolvePair(lookup, ("bands", "bidx"), CompareListValues);
        var colormapName = ResolvePair(lookup, ("colormapName", "colormap_name"), CompareListValues);
        var returnMask = ResolvePair(lookup, ("returnMask", "return_mask"), CompareListValues);
        var algParams = ResolvePair(lookup, ("algorithmParams", "algorithm_params"), CompareJsonValues);

        var firstError = bands.Error ?? colormapName.Error ?? returnMask.Error ?? algParams.Error;
        if (firstError is not null)
        {
            return new ParseValue<RawInputs>(default!, firstError);
        }

        return ParseValue<RawInputs>.Ok(new RawInputs
        {
            Bands = bands.Value,
            Expression = GetSingle(lookup, "expression"),
            ExpressionJson = GetSingle(lookup, "expressionJson"),
            Rescale = GetList(lookup, "rescale"),
            ColormapName = colormapName.Value,
            Colormap = GetSingle(lookup, "colormap"),
            NoData = GetSingle(lookup, "nodata"),
            Resampling = GetSingle(lookup, "resampling"),
            ReturnMask = returnMask.Value,
            Algorithm = GetSingle(lookup, "algorithm"),
            AlgorithmParams = algParams.Value,
            Format = GetSingle(lookup, "format")
        });
    }

    private static RasterRenderSpecBindResult BuildSpec(RawInputs raw)
    {
        var bands = ParseBands(raw.Bands);
        var expression = ParseExpression(raw);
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

        return CreateRenderSpec(raw, new ParsedSpecParts
        {
            Bands = bands.Value,
            Expression = expression.Value,
            Rescale = rescale.Value,
            Colormap = colormap.Value,
            NoData = noData.Value,
            Resampling = resampling.Value,
            ReturnMask = returnMask.Value,
            AlgorithmParams = algorithmParams.Value,
            Format = format.Value
        });
    }

    private static RasterRenderSpecBindResult CreateRenderSpec(RawInputs raw, ParsedSpecParts parts)
    {
        var colormapName = raw.ColormapName.Count > 0 && !string.IsNullOrWhiteSpace(raw.ColormapName[0])
            ? raw.ColormapName[0].Trim()
            : null;
        if (ValidateCreateSpecInputs(parts, colormapName) is { } validationError)
        {
            return validationError;
        }

        return RasterRenderSpecBindResult.Success(new RasterRenderSpec
        {
            Bands = parts.Bands,
            Expression = parts.Expression,
            Rescale = parts.Rescale,
            ColormapName = colormapName,
            Colormap = parts.Colormap.Points,
            ColormapIntervals = parts.Colormap.Intervals,
            NoData = parts.NoData,
            Resampling = parts.Resampling,
            ReturnMask = parts.ReturnMask,
            Algorithm = raw.Algorithm?.Trim(),
            AlgorithmParams = parts.AlgorithmParams,
            Format = parts.Format,
            IsDefault = false,
        });
    }

    private static RasterRenderSpecBindResult? ValidateCreateSpecInputs(ParsedSpecParts parts, string? colormapName)
    {
        if (parts.Bands is not null && parts.Expression is not null)
        {
            return RasterRenderSpecBindResult.Fail(
                RasterRenderErrorCodes.ConflictingParameter,
                "Parameters 'bands' and 'expression' are mutually exclusive.",
                ["bands", "expression"]);
        }

        if (colormapName is not null && !RasterColormapCatalog.Contains(colormapName))
        {
            return RasterRenderSpecBindResult.Fail(
                RasterRenderErrorCodes.InvalidParameter,
                $"Unknown colormap '{colormapName}'. GET /api/v1/raster/colormaps lists the available ids.",
                ["colormapName"]);
        }

        if (colormapName is not null && (parts.Colormap.Points is not null || parts.Colormap.Intervals is not null))
        {
            return RasterRenderSpecBindResult.Fail(
                RasterRenderErrorCodes.ConflictingParameter,
                "Parameters 'colormapName' and 'colormap' are mutually exclusive.",
                ["colormapName", "colormap"]);
        }

        return null;
    }

    private static string? FindUnsupportedParameter(Dictionary<string, IReadOnlyList<string>> lookup)
        => UnsupportedParameters.FirstOrDefault(lookup.ContainsKey);

    private static RasterRenderSpecBindResult FailErr(RasterRenderError error)
        => RasterRenderSpecBindResult.FromError(error);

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
                RasterRenderErrorCodes.ConflictingParameter,
                $"Conflicting values supplied for '{pair.Canonical}' and '{pair.Alias}'.",
                [pair.Canonical, pair.Alias]);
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
        catch (Exception unreadable) when (unreadable is JsonException or InvalidOperationException)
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
                RasterRenderErrorCodes.InvalidParameter,
                $"Parameter 'bands' must specify between 1 and {RasterRenderSpec.MaxBands} band indices.",
                ["bands"]);
        }

        var parsed = new int[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!int.TryParse(tokens[i], NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index < 1)
            {
                return ParseValue<IReadOnlyList<int>?>.Fail(
                    RasterRenderErrorCodes.InvalidParameter,
                    $"Invalid band index '{tokens[i]}'.",
                    ["bands"]);
            }

            parsed[i] = index;
        }

        return ParseValue<IReadOnlyList<int>?>.Ok(parsed);
    }

    private static ParseValue<RasterExpression?> ParseExpression(RawInputs raw)
    {
        try
        {
            var infix = raw.Expression is null ? null : RasterExpression.Parse(raw.Expression);
            var json = raw.ExpressionJson is null ? null : RasterExpression.ParseJson(raw.ExpressionJson);
            return infix is null || json is null || infix.ToCanonicalJson() == json.ToCanonicalJson()
                ? ParseValue<RasterExpression?>.Ok(infix ?? json)
                : ParseValue<RasterExpression?>.Fail(
                    RasterRenderErrorCodes.ConflictingParameter,
                    "Conflicting values supplied for 'expression' and 'expressionJson'.",
                    ["expression", "expressionJson"]);
        }
        catch (RasterExpressionException ex)
        {
            var parameter = ex.JsonPointer is not null ? "expressionJson" : "expression";
            return new ParseValue<RasterExpression?>(
                null,
                new RasterRenderError(ex.Code, ex.Message)
                {
                    Position = ex.Position,
                    JsonPointer = ex.JsonPointer,
                    Parameters = [parameter],
                });
        }
    }

    private readonly record struct ParseValue<T>(T Value, RasterRenderError? Error)
    {
        public bool IsSuccess => Error is null;

        public static ParseValue<T> Ok(T value) => new(value, null);

        public static ParseValue<T> Fail(string code, string message, IReadOnlyList<string>? parameters = null)
            => new(default!, new RasterRenderError(code, message) { Parameters = parameters });
    }

    private readonly record struct ParsedColormap(RasterColormap? Points, IReadOnlyList<RasterColormapInterval>? Intervals);

    private sealed class ParsedSpecParts
    {
        public IReadOnlyList<int>? Bands { get; init; }
        public RasterExpression? Expression { get; init; }
        public IReadOnlyList<RasterRescaleRange>? Rescale { get; init; }
        public ParsedColormap Colormap { get; init; }
        public double? NoData { get; init; }
        public RasterResampling Resampling { get; init; }
        public bool ReturnMask { get; init; }
        public JsonElement? AlgorithmParams { get; init; }
        public RasterOutputFormat Format { get; init; }
    }

    private sealed class RawInputs
    {
        public required IReadOnlyList<string> Bands { get; init; }
        public string? Expression { get; init; }
        public string? ExpressionJson { get; init; }
        public required IReadOnlyList<string> Rescale { get; init; }
        public required IReadOnlyList<string> ColormapName { get; init; }
        public string? Colormap { get; init; }
        public string? NoData { get; init; }
        public string? Resampling { get; init; }
        public required IReadOnlyList<string> ReturnMask { get; init; }
        public string? Algorithm { get; init; }
        public required IReadOnlyList<string> AlgorithmParams { get; init; }
        public string? Format { get; init; }

        public bool HasAny => Bands.Count > 0 || Expression is not null || ExpressionJson is not null || Rescale.Count > 0 ||
                              ColormapName.Count > 0 || Colormap is not null || NoData is not null ||
                              Resampling is not null || ReturnMask.Count > 0 || Algorithm is not null ||
                              AlgorithmParams.Count > 0 || Format is not null;
    }
}
