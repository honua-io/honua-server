// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Geoprocessing.Execution;

internal sealed partial class EnrichmentJobExecutor
{
    private sealed record FieldValidationTarget(int DatasetLayerId, StepInputReader Inputs, EnrichmentPlan Plan);

    private static async Task<EnrichmentPlan> ValidateRequestedFieldsAsync(
        IServiceProvider services,
        FieldValidationTarget target,
        CancellationToken cancellationToken)
    {
        var resource = await ResolveSubmitterVisibleDatasetAsync(services, target.DatasetLayerId, cancellationToken)
            .ConfigureAwait(false);
        if (resource is null || resource.SchemaFields.Count == 0)
        {
            return target.Plan;
        }

        var requestedOutputFields = StatisticsSupport.ParseFieldList(target.Inputs.GetOrDefault("outputFields", string.Empty));
        EnsureAllowedDatasetFields(resource, "outputFields", requestedOutputFields);
        EnsureAllowedDatasetFields(resource, "aggregates", FieldsReadBy(target.Plan.Stats));

        if (requestedOutputFields.Count > 0)
        {
            return target.Plan;
        }

        var filteredDefaults = target.Plan.CarryFields
            .Where(field => IsAllowedDatasetField(resource, field))
            .ToList();
        return target.Plan with { CarryFields = filteredDefaults };
    }

    // The job reads the dataset with the submitter's masks applied, so a masked field must look the same as an unknown one.
    private static async Task<MetadataV2Object?> ResolveSubmitterVisibleDatasetAsync(
        IServiceProvider services,
        int datasetLayerId,
        CancellationToken cancellationToken)
    {
        if (services.GetService<IMetadataV2GraphProvider>() is not { } metadata)
        {
            return null;
        }

        var snapshot = await metadata.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resource = LayerDefinitionFilterScope.ResolveJobInputDataset(snapshot, datasetLayerId);
        if (resource is null || services.GetService<IFieldMaskSource>() is not { } fieldMasks)
        {
            return resource;
        }

        return resource.WithSchemaFieldsHidden(
            await fieldMasks.ResolveAsync(resource, cancellationToken).ConfigureAwait(false));
    }

    // A count without a field counts the matches.
    private static IEnumerable<string> FieldsReadBy(IEnumerable<StatisticsSupport.StatSpec> statistics)
        => statistics
            .Where(static statistic => statistic.Kind != StatisticsSupport.StatKind.Count || statistic.Field.Length > 0)
            .Select(static statistic => statistic.Field);

    private static void EnsureAllowedDatasetFields(
        MetadataV2Object resource,
        string parameterName,
        IEnumerable<string> fields)
    {
        foreach (var field in fields)
        {
            if (!IsAllowedDatasetField(resource, field))
            {
                throw new TransformInputException($"Unknown field '{field}' in '{parameterName}'.");
            }
        }
    }

    private static bool IsAllowedDatasetField(MetadataV2Object resource, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName) || resource.IsHiddenSchemaField(fieldName))
        {
            return false;
        }

        if (string.Equals(fieldName, FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fieldName, resource.FindPrimaryIdField()?.Name, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return resource.FindVisibleSchemaField(fieldName) is not null;
    }
}
