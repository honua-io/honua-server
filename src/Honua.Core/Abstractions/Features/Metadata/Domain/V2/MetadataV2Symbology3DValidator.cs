// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Metadata.Domain.V2;

public static class MetadataV2Symbology3DValidator
{
    public const string InvalidCode = "SYMBOLOGY3D_INVALID";

    public static IReadOnlyList<string> Validate(Symbology3D symbology, IReadOnlyList<MetadataV2Field> fields)
    {
        ArgumentNullException.ThrowIfNull(symbology);
        ArgumentNullException.ThrowIfNull(fields);

        var errors = new List<string>();
        AddOpacityError(errors, symbology.DefaultOpacity, "symbology3D.defaultOpacity");
        if (symbology.Rules is null)
        {
            return errors;
        }

        foreach (var rule in symbology.Rules)
        {
            ValidateRule(errors, rule, fields);
        }

        return errors;
    }

    private static void ValidateRule(List<string> errors, Symbology3DRule? rule, IReadOnlyList<MetadataV2Field> fields)
    {
        if (rule is null)
        {
            errors.Add("symbology3D rule is required.");
            return;
        }

        if (string.IsNullOrWhiteSpace(rule.Attribute))
        {
            errors.Add("symbology3D rule attribute is required.");
            return;
        }

        var field = MetadataV2FieldSemantics.FindField(fields, rule.Attribute);
        if (field is null)
        {
            errors.Add($"symbology3D.rules.attribute '{rule.Attribute}' is not declared in schemaFields.");
        }
        else if (field.Hidden)
        {
            errors.Add($"symbology3D.rules.attribute '{rule.Attribute}' references a hidden field.");
        }
        else if (Symbology3DRuleOperands.KindOf(field.Type) is { } kind && !Symbology3DRuleOperands.Applies(rule, kind))
        {
            errors.Add($"symbology3D.rules.attribute '{rule.Attribute}' does not support comparison '{rule.Comparison}' with value '{rule.Value}'.");
        }

        AddOpacityError(errors, rule.Opacity, "symbology3D.rules.opacity");
    }

    private static void AddOpacityError(List<string> errors, double? opacity, string slot)
    {
        if (opacity is { } value && value is not (>= 0.0 and <= 1.0))
        {
            errors.Add($"{slot} must be between 0 and 1.");
        }
    }
}
