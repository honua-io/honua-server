// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation;

namespace Honua.Core.Features.Edit;

public sealed record FeatureEditPreparation(FeatureEditBatch Batch, IReadOnlyList<FeatureEditHookRejection> Rejections);

public static partial class FeatureEditGate
{
    private readonly record struct RowRuleOutcome(Feature? UpdatedFeature, string? Rejection);

    // Run after input validation and snapshot reads, before owner and editor stamps. Only calculated
    // fields join the write: the full snapshot a constraint reads never becomes a replacement update.
    public static FeatureEditPreparation ApplyAttributeRules(FeatureEditCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (check.Resource.AttributeRules.Count == 0)
        {
            return new(check.Batch, []);
        }

        var replacements = new Dictionary<(FeatureEditOperationKind, int), Feature>();
        var rows = FeatureEditRows.Enumerate(check.Batch);
        var conflicts = ConflictingRuleTargets(rows);
        var rejected = new List<FeatureEditHookRejection>();
        foreach (var row in rows)
        {
            var outcome = ApplyRowRules(check, row, conflicts);
            if (outcome.Rejection is { } rejection)
            {
                rejected.Add(new(row.Kind, row.Index, rejection));
            }
            else if (outcome.UpdatedFeature is { } updated)
            {
                replacements[(row.Kind, row.Index)] = updated;
            }
        }

        return new(ReplaceCalculatedFeatures(check.Batch, replacements), rejected);
    }

    private static RowRuleOutcome ApplyRowRules(FeatureEditCheck check, FeatureEditRow row, Dictionary<long, string> conflicts)
    {
        if (row.ObjectId is { } id && conflicts.TryGetValue(id, out var conflictMessage))
            return new(null, conflictMessage);

        var result = EvaluateRules(check, row);
        if (!result.IsValid)
            return new(null, result.Violations[0].Message);

        if (row.Feature is not { } feature)
            return default;

        var calculated = ApplyCalculatedFields(check, row, result);
        if (calculated.Rejection is not null)
            return calculated;

        var effectiveAttributes = (calculated.UpdatedFeature ?? feature).Attributes;
        if (row.Kind == FeatureEditOperationKind.Create
            && EditProcessor.DescribeMissingCalculatedCreateFields(check.Resource, effectiveAttributes) is { } missing)
        {
            return new(null, missing);
        }

        return calculated;
    }

    private static RowRuleOutcome ApplyCalculatedFields(FeatureEditCheck check, FeatureEditRow row, AttributeRuleApplicationResult result)
    {
        if (result.CalculatedFields.Count == 0 || row.Feature is not { } feature)
            return default;

        var validation = ValidateCalculatedFields(check, row, result);
        return validation.IsValid
            ? new(WithCalculatedFields(feature, validation.Value!), null)
            : new(null, DomainMessage(check, row, validation.ErrorMessage!));
    }

    private static AttributeRuleApplicationResult EvaluateRules(FeatureEditCheck check, FeatureEditRow row)
        => AttributeRuleEngine.Apply(check.Resource,
            AttributesBeforeRules(check, row), Event(row.Kind), check.UnsupportedExpressions);

    private static IReadOnlyDictionary<string, object?> AttributesBeforeRules(FeatureEditCheck check, FeatureEditRow row)
        => check.EffectiveAttributes?.Invoke(row) ?? row.Feature?.Attributes ?? ImmutableDictionary<string, object?>.Empty;

    // Their own domain did not apply under the row's previous subtype, so it has not been checked yet.
    private static IEnumerable<string> FieldsLosingTheirSubtypeDomain(
        FeatureEditCheck check, FeatureEditRow row, IReadOnlySet<string> subtypeDomainFields)
        => SubtypeDomainValidator.FieldsWithSubtypeDomain(check.Resource, AttributesBeforeRules(check, row), MutationOperation(row))
            .Where(field => !subtypeDomainFields.Contains(field));

    private static AttributeMutationOperation MutationOperation(FeatureEditRow row)
        => row.Kind == FeatureEditOperationKind.Create
            ? AttributeMutationOperation.Insert
            : AttributeMutationOperation.Update;

    // The owner or store-assigned key replaces the submitted subtype after this check.
    private static bool IsSubtypeReplacedOnInsert(MetadataV2Object resource, FeatureEditRow row)
        => row.Kind == FeatureEditOperationKind.Create &&
           resource.Subtypes is { } subtypes &&
           SubtypeDomainValidator.IsReplacedOnInsert(resource, subtypes);

    private static bool IsStoredSubtypeHidden(MetadataV2Object resource, FeatureEditRow row, AttributeRuleApplicationResult result)
        => row.Kind == FeatureEditOperationKind.Update &&
           resource.IsHiddenSchemaField(resource.Subtypes?.SubtypeField) &&
           !result.CalculatedFields.Contains(resource.Subtypes!.SubtypeField, StringComparer.OrdinalIgnoreCase);

    private static ValidationResult<ImmutableDictionary<string, object?>> ValidateCalculatedFields(
        FeatureEditCheck check, FeatureEditRow row, AttributeRuleApplicationResult result)
    {
        var resource = check.Resource;
        var subtypeDomainFields = SubtypeDomainValidator.FieldsWithSubtypeDomain(resource, result.Attributes, MutationOperation(row));
        var subtypeIsReplaced = IsSubtypeReplacedOnInsert(resource, row);
        var trackingFields = resource.Editing is null
            ? null
            : EditorTrackingFields.Names(resource.Editing).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var effectiveSubtypeDomainFields = subtypeIsReplaced || IsStoredSubtypeHidden(resource, row, result)
            ? FrozenSet<string>.Empty
            : subtypeDomainFields;
        var options = new AttributeValidationOptions { SubtypeDomainFields = effectiveSubtypeDomainFields };
        var fieldsByName = CompiledResourceFieldIndex.For(resource).FieldsByName;
        var calculated = result.CalculatedFields
            .Where(field => trackingFields is null || !trackingFields.Contains(field))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                field => field,
                field => CoerceCalculatedValue(fieldsByName, field, result.Attributes[field]),
                StringComparer.OrdinalIgnoreCase);
        // Server-derived writes may target non-editable fields, but still obey their schema.
        var calculatedValidation = FeatureAttributeValidator.Validate(resource, calculated, options);
        if (!calculatedValidation.IsValid || subtypeIsReplaced)
        {
            return calculatedValidation;
        }

        var retainedValidation = ValidateFieldsLosingSubtypeDomain(new FallbackDomainCheck(check, row, result), subtypeDomainFields, options);
        return retainedValidation.IsValid ? calculatedValidation : retainedValidation;
    }

    private static object? CoerceCalculatedValue(
        FrozenDictionary<string, MetadataV2Field> fieldsByName,
        string fieldName,
        object? value)
        => fieldsByName.TryGetValue(fieldName, out var field) && field.Type == MetadataV2FieldType.Decimal
            ? FormatCalculatedDecimal(value) ?? value
            : value;

    // Rule arithmetic runs in binary double; formatting at 15 significant digits (7 for float)
    // drops binary rounding noise before exact precision and scale checks run.
    private static string? FormatCalculatedDecimal(object? value) => value switch
    {
        decimal number => number.ToString(CultureInfo.InvariantCulture),
        long number => number.ToString(CultureInfo.InvariantCulture),
        int number => number.ToString(CultureInfo.InvariantCulture),
        short number => number.ToString(CultureInfo.InvariantCulture),
        double number when double.IsFinite(number)
            => FormatRoundedDecimal(number.ToString("G15", CultureInfo.InvariantCulture), number),
        float number when float.IsFinite(number)
            => FormatRoundedDecimal(number.ToString("G7", CultureInfo.InvariantCulture), number),
        _ => null,
    };

    private static string? FormatRoundedDecimal(string text, double source)
    {
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var converted))
        {
            return null;
        }

        if (converted == 0m)
        {
            return Math.Abs(source) > 0d ? null : "0";
        }

        return converted.ToString(CultureInfo.InvariantCulture);
    }

    private readonly record struct FallbackDomainCheck(
        FeatureEditCheck Check,
        FeatureEditRow Row,
        AttributeRuleApplicationResult Result);

    private static ValidationResult<ImmutableDictionary<string, object?>> ValidateFieldsLosingSubtypeDomain(
        FallbackDomainCheck context,
        IReadOnlySet<string> subtypeDomainFields,
        AttributeValidationOptions options)
    {
        var fallbackFields = FieldsLosingTheirSubtypeDomain(context.Check, context.Row, subtypeDomainFields)
            .Where(field => !context.Result.CalculatedFields.Contains(field, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(field => context.Result.Attributes.ContainsKey(field))
            .ToDictionary(field => field, field => context.Result.Attributes[field], StringComparer.OrdinalIgnoreCase);
        return fallbackFields.Count == 0
            ? ValidationResult<ImmutableDictionary<string, object?>>.Success(ImmutableDictionary<string, object?>.Empty)
            : FeatureAttributeValidator.Validate(context.Check.Resource, fallbackFields, options);
    }

    // Rules read one guarded snapshot per target, so an earlier operation must not change the
    // state a later delete was checked against. Reject colliding update/delete rows while
    // leaving cumulative changeset updates to ProtocolEditGate (UpdatesAreCumulative).
    private static Dictionary<long, string> ConflictingRuleTargets(IReadOnlyList<FeatureEditRow> rows)
        => rows.Where(static row => row.Kind != FeatureEditOperationKind.Create && row.ObjectId.HasValue)
            .GroupBy(static row => row.ObjectId!.Value)
            .Where(static group => group.Select(static row => row.Kind).Distinct().Count() > 1)
            .ToDictionary(
                static group => group.Key,
                static _ => "An edit batch cannot update and delete the same feature while attribute rules are enabled.");

    private static Feature WithCalculatedFields(Feature feature, ImmutableDictionary<string, object?> values)
    {
        var attributes = feature.Attributes.ToBuilder();
        var calculated = values.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var field in calculated)
        {
            attributes[field] = values[field];
        }

        return feature with
        {
            Attributes = attributes.ToImmutable(),
            ExplicitAttributeRemovals = feature.ExplicitAttributeRemovals.IsDefaultOrEmpty
                ? feature.ExplicitAttributeRemovals
                : [.. feature.ExplicitAttributeRemovals.Where(name => !calculated.Contains(name))],
        };
    }

    private static FeatureEditBatch ReplaceCalculatedFeatures(
        FeatureEditBatch batch,
        Dictionary<(FeatureEditOperationKind, int), Feature> replacements)
    {
        if (replacements.Count == 0)
        {
            return batch;
        }

        var rows = FeatureEditRows.Enumerate(batch);
        return batch with
        {
            Creates = Replace(batch.Creates, FeatureEditOperationKind.Create, replacements),
            Updates = Replace(batch.Updates, FeatureEditOperationKind.Update, replacements),
            Operations = batch.Operations.IsDefaultOrEmpty ? batch.Operations :
            [
                .. batch.Operations.Select((operation, position) =>
                    replacements.TryGetValue((rows[position].Kind, rows[position].Index), out var feature)
                        ? operation with { Feature = feature }
                        : operation),
            ],
        };
    }

    private static ImmutableArray<Feature> Replace(
        ImmutableArray<Feature> features,
        FeatureEditOperationKind kind,
        Dictionary<(FeatureEditOperationKind, int), Feature> replacements)
        => features.IsDefaultOrEmpty ? features :
            [.. features.Select((feature, index) => replacements.GetValueOrDefault((kind, index), feature))];

    private static AttributeRuleEditEvent Event(FeatureEditOperationKind kind) => kind switch
    {
        FeatureEditOperationKind.Create => AttributeRuleEditEvent.Insert,
        FeatureEditOperationKind.Update => AttributeRuleEditEvent.Update,
        _ => AttributeRuleEditEvent.Delete,
    };
}
