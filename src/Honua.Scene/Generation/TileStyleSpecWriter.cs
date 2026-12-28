// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.Generation;

public static class TileStyleSpecWriter
{
    public static TileStyleSpec Build(
        Symbology3D? symbology,
        IReadOnlyList<SceneAttributeSchema>? attributeSchemas = null)
    {
        var defaultColor = symbology?.DefaultColor ?? Symbology3DColor.White;
        var defaultOpacity = ClampOpacity(symbology?.DefaultOpacity ?? 1.0);

        var spec = new TileStyleSpec
        {
            DefaultMaterial = new TileStyleMaterial
            {
                Color = defaultColor.ToHex(),
                Opacity = defaultOpacity
            }
        };

        var rules = symbology?.Rules;
        if (rules is not { Count: > 0 })
        {
            return spec;
        }

        var propertyIdByFieldName = BuildPropertyIdMap(attributeSchemas);
        var operandKinds = SceneAttributeSchema.OperandKinds(attributeSchemas);

        var colorConditions = new List<string[]>();
        var showConditions = new List<string[]>();
        var hasColorRule = false;
        var hasShowRule = false;

        foreach (var rule in rules)
        {
            var test = BuildTestExpression(rule, propertyIdByFieldName, operandKinds);

            // Color conditions must replicate Symbology3DResolver's
            // first-match-wins exactly: the resolver stops at the FIRST matching
            // rule regardless of which fields it sets, then keeps the default
            // color for any field that rule leaves unset. So EVERY rule must
            // terminate color evaluation here — emitting the color that rule
            // actually produces — otherwise a colorless rule that matches first
            // (e.g. visibility-only) would be skipped and a later color rule
            // would erroneously recolor the feature, diverging from the baked
            // GLB color the resolver computed.
            if (rule.Color is { } ruleColor)
            {
                hasColorRule = true;
                var opacity = ClampOpacity(rule.Opacity ?? defaultOpacity);
                colorConditions.Add([test, BuildColorExpression(ruleColor, opacity)]);
            }
            else if (rule.Opacity is { } ruleOpacity)
            {
                // Opacity-only rule still recolors via the default RGB with the
                // rule's alpha so the emitted expression matches the baked GLB.
                hasColorRule = true;
                colorConditions.Add([test, BuildColorExpression(defaultColor, ClampOpacity(ruleOpacity))]);
            }
            else
            {
                // Rule sets neither color nor opacity (e.g. visibility-only). It
                // still wins the resolver's first-match, leaving the feature at
                // the default color, so the emitted branch must yield the same
                // default to terminate color evaluation at this rule.
                colorConditions.Add([test, BuildColorExpression(defaultColor, defaultOpacity)]);
            }

            if (rule.Visible is { } ruleVisible)
            {
                hasShowRule = true;
                showConditions.Add([test, ruleVisible ? "true" : "false"]);
            }
            else
            {
                // Rule leaves visibility unset; it still wins Symbology3DResolver's
                // first-match evaluation with default visibility ("true"), so emit a
                // terminating branch so later hide rules cannot override it.
                showConditions.Add([test, "true"]);
            }
        }

        // Only emit a color expression when at least one rule actually changes
        // the color or opacity. When every rule is visibility-only, the resolver
        // always yields the default color, so the placeholder default branches
        // accumulated above are dropped and the client falls back to the
        // default material — matching the resolver without redundant output.
        if (hasColorRule)
        {
            colorConditions.Add(["true", BuildColorExpression(defaultColor, defaultOpacity)]);
            spec.Style.Color = new TileStyleConditions { Conditions = colorConditions };
        }

        if (hasShowRule)
        {
            showConditions.Add(["true", "true"]);
            spec.Style.Show = new TileStyleConditions { Conditions = showConditions };
        }

        return spec;
    }

    private static Dictionary<string, string>? BuildPropertyIdMap(
        IReadOnlyList<SceneAttributeSchema>? attributeSchemas)
    {
        if (attributeSchemas is not { Count: > 0 })
        {
            return null;
        }

        var map = new Dictionary<string, string>(attributeSchemas.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var schema in attributeSchemas)
        {
            // First-writer wins on a casing collision, mirroring the executor's
            // declaration-order de-duplication so the reference stays stable.
            map.TryAdd(schema.FieldName, schema.PropertyId);
        }
        return map;
    }

    public static byte[] Serialize(TileStyleSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return JsonSerializer.SerializeToUtf8Bytes(spec, TileStyleSpecJsonContext.Default.TileStyleSpec);
    }

    private static string BuildTestExpression(
        Symbology3DRule rule,
        Dictionary<string, string>? propertyIdByFieldName,
        IReadOnlyDictionary<string, Symbology3DOperandKind> operandKinds)
    {
        // 3D Tiles Styling references a feature property as ${propertyId}. The
        // property id is the sanitized/de-duplicated name actually written into
        // the tile metadata schema, which may differ from the raw authoring
        // attribute (e.g. "road-class" -> "road_class"); fall back to the raw
        // name when no schema mapping is available.
        var propertyName = rule.Attribute;
        if (propertyIdByFieldName is not null
            && propertyIdByFieldName.TryGetValue(rule.Attribute, out var mapped))
        {
            propertyName = mapped;
        }

        if (!IsSafePropertyIdentifier(propertyName))
        {
            return "false";
        }

        var lhs = "${" + propertyName + "}";
        var op = rule.Comparison switch
        {
            Symbology3DComparison.Equals => "===",
            Symbology3DComparison.NotEquals => "!==",
            Symbology3DComparison.GreaterThan => ">",
            Symbology3DComparison.GreaterThanOrEqual => ">=",
            Symbology3DComparison.LessThan => "<",
            Symbology3DComparison.LessThanOrEqual => "<=",
            _ => null
        };

        var operand = BuildOperand(rule, operandKinds.TryGetValue(rule.Attribute, out var kind) ? kind : null);
        return op is null || operand is null ? "false" : string.Concat(lhs, " ", op, " ", operand);
    }

    // A text property compares with a quoted literal and a numeric property with a finite number, matching
    // Symbology3DResolver. A comparison with no faithful expression never matches.
    private static string? BuildOperand(Symbology3DRule rule, Symbology3DOperandKind? kind)
    {
        var isNumber = Symbology3DRuleOperands.TryParseFiniteNumber(rule.Value, out var numeric);
        if (kind == Symbology3DOperandKind.Text || !isNumber)
        {
            return Symbology3DRuleOperands.IsOrdered(rule.Comparison)
                ? null
                : QuoteStringLiteral(rule.Value ?? string.Empty);
        }

        return numeric.ToString(CultureInfo.InvariantCulture);
    }

    private static string BuildColorExpression(Symbology3DColor color, double opacity)
    {
        // color('#rrggbb', alpha) is the 3D Tiles Styling form for an
        // alpha-blended constant color.
        return string.Concat(
            "color('",
            color.ToHex(),
            "', ",
            opacity.ToString("0.###", CultureInfo.InvariantCulture),
            ")");
    }

    private static bool IsSafePropertyIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var first = name[0];
        if (!char.IsAsciiLetter(first) && first != '_')
        {
            return false;
        }

        for (var i = 1; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    private static string QuoteStringLiteral(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('\'');
        for (var i = 0; i < value.Length; i++)
        {
            AppendEscapedChar(builder, value, i);
        }
        builder.Append('\'');
        return builder.ToString();
    }

    private static void AppendEscapedChar(StringBuilder builder, string value, int index)
    {
        var c = value[index];
        var escaped = c switch
        {
            '\'' => "\\'",
            '\\' => "\\\\",
            '\r' => "\\r",
            '\n' => "\\n",
            '\t' => "\\t",
            '\u2028' => "\\u2028",
            '\u2029' => "\\u2029",
            '$' when index + 1 < value.Length && value[index + 1] == '{' => "\\$",
            _ => null
        };
        if (escaped is not null)
        {
            builder.Append(escaped);
        }
        else if (c < 0x20 || c == 0x7f)
        {
            builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
        }
        else
        {
            builder.Append(c);
        }
    }

    private static double ClampOpacity(double value)
    {
        if (double.IsNaN(value))
        {
            return 1.0;
        }
        return Math.Clamp(value, 0.0, 1.0);
    }
}
