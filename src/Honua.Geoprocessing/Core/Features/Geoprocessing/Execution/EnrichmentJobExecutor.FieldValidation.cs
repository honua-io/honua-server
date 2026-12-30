// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Domain;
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
        var metadata = services.GetService<IMetadataV2GraphProvider>();
        var snapshot = metadata is null ? null : await metadata.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot is null
            || !snapshot.Index.ResourcesByStorageLayerId.TryGetValue(target.DatasetLayerId, out var resource)
            || resource.SchemaFields.Count == 0)
        {
            return target.Plan;
        }

        var requestedOutputFields = StatisticsSupport.ParseFieldList(target.Inputs.GetOrDefault("outputFields", string.Empty));
        EnsureAllowedDatasetFields(resource, "outputFields", requestedOutputFields);
        EnsureAllowedDatasetFields(resource, "aggregates", target.Plan.Stats.Select(static stat => stat.Field));

        if (requestedOutputFields.Count > 0)
        {
            return target.Plan;
        }

        var filteredDefaults = target.Plan.CarryFields
            .Where(field => IsAllowedDatasetField(resource, field))
            .ToList();
        return target.Plan with { CarryFields = filteredDefaults };
    }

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
