// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Figures;

// The field a figure reads, or why the figure cannot run.
public sealed record FeatureFigureCheck(MetadataV2Field? Field, FailedFigureOutcome? Failure);

// Resolves a figure against the caller-visible schema before any query runs, so a bad figure is
// reported on its own and never reaches the store.
public static class FeatureFigureRules
{
    public static FeatureFigureCheck Validate(
        FeatureFigureRequest figure,
        MetadataV2Object resource,
        FeatureFigureLimits limits)
    {
        ArgumentNullException.ThrowIfNull(figure);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(limits);

        if (figure.Kind == FeatureFigureKind.Count)
        {
            return new FeatureFigureCheck(null, figure.Field is null ? null : Invalid(figure, "A count figure takes no field."));
        }

        var field = resource.FindVisibleSchemaField(figure.Field);
        if (field is null)
        {
            return new FeatureFigureCheck(null, Fail(figure, FeatureFigureErrorCodes.FieldNotFound, "The figure names no visible field of this collection."));
        }

        if (!AcceptsFieldType(figure.Kind, field.Type))
        {
            return new FeatureFigureCheck(field, Fail(figure, FeatureFigureErrorCodes.FieldTypeUnsupported, $"This figure kind cannot use a {field.Type} field."));
        }

        return new FeatureFigureCheck(field, figure.Kind switch
        {
            FeatureFigureKind.Distinct or FeatureFigureKind.GroupedCount => ValidateGroups(figure, limits),
            FeatureFigureKind.Histogram => ValidateHistogram(figure, limits),
            _ => null,
        });
    }

    public static int GroupLimit(FeatureFigureRequest figure)
        => figure.Limit ?? FeatureFigureLimits.DefaultGroups;

    public static int HistogramBins(FeatureFigureRequest figure)
        => figure.Bins ?? FeatureFigureLimits.DefaultHistogramBins;

    public static FeatureFigureOrder GroupOrder(FeatureFigureRequest figure)
        => figure.Order ?? (figure.Kind == FeatureFigureKind.Distinct
            ? FeatureFigureOrder.ValueAscending
            : FeatureFigureOrder.CountDescending);

    public static bool HasOrderedValues(MetadataV2FieldType type) => IsNumeric(type) || IsTemporal(type);

    public static bool IsWholeNumber(MetadataV2FieldType type)
        => type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger;

    private static bool IsNumeric(MetadataV2FieldType type)
        => type is MetadataV2FieldType.Integer
            or MetadataV2FieldType.BigInteger
            or MetadataV2FieldType.Float
            or MetadataV2FieldType.Double
            or MetadataV2FieldType.Decimal;

    private static bool IsTemporal(MetadataV2FieldType type)
        => type is MetadataV2FieldType.DateTime
            or MetadataV2FieldType.TimestampOffset
            or MetadataV2FieldType.Date
            or MetadataV2FieldType.Time;

    private static bool AcceptsFieldType(FeatureFigureKind kind, MetadataV2FieldType type) => kind switch
    {
        FeatureFigureKind.Sum or FeatureFigureKind.Mean or FeatureFigureKind.Histogram => IsNumeric(type),
        FeatureFigureKind.Min or FeatureFigureKind.Max => IsNumeric(type) || IsTemporal(type),
        _ => type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography
            or MetadataV2FieldType.Binary or MetadataV2FieldType.Json),
    };

    private static FailedFigureOutcome? ValidateGroups(FeatureFigureRequest figure, FeatureFigureLimits limits)
    {
        var limit = GroupLimit(figure);
        if (limit < 1 || limit > limits.MaxGroups)
        {
            return Invalid(figure, $"limit must be between 1 and {limits.MaxGroups}.");
        }

        var countOrdered = GroupOrder(figure) is FeatureFigureOrder.CountAscending or FeatureFigureOrder.CountDescending;
        return figure.Kind == FeatureFigureKind.Distinct && countOrdered
            ? Invalid(figure, "A distinct figure is ordered by value.")
            : null;
    }

    private static FailedFigureOutcome? ValidateHistogram(FeatureFigureRequest figure, FeatureFigureLimits limits)
    {
        var bins = HistogramBins(figure);
        if (bins < 1 || bins > limits.MaxHistogramBins)
        {
            return Invalid(figure, $"bins must be between 1 and {limits.MaxHistogramBins}.");
        }

        return (figure.Min, figure.Max) switch
        {
            (null, null) => null,
            ({ } min, { } max) when double.IsFinite(min) && double.IsFinite(max) && min < max => null,
            ({ }, { }) => Invalid(figure, "min and max must be finite with min below max."),
            _ => Invalid(figure, "min and max are given together or not at all."),
        };
    }

    private static FailedFigureOutcome Invalid(FeatureFigureRequest figure, string message)
        => Fail(figure, FeatureFigureErrorCodes.InvalidFigure, message);

    private static FailedFigureOutcome Fail(FeatureFigureRequest figure, string code, string message)
        => new(figure.Name, figure.Kind, new FeatureFigureError(code, message));
}
