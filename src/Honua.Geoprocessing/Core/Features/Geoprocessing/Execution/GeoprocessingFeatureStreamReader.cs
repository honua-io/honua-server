// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal readonly record struct VerifiedFeatureRow(IFeature Feature, bool HasProducerSpatialReference);

internal interface IGeoprocessingFeatureStreamReader
{
    IAsyncEnumerable<IFeature> ReadAsync(string reference, ExecutionJobRecord authorizedJob,
        long maximumBytes, CancellationToken cancellationToken);

    IAsyncEnumerable<VerifiedFeatureRow> ReadRowsAsync(string reference, ExecutionJobRecord authorizedJob,
        long maximumBytes, CancellationToken cancellationToken);
}

internal sealed class GeoprocessingFeatureStreamReader(
    IOptionsMonitor<GeoprocessingOutputStagingOptions> options,
    IServiceScopeFactory workspaceScopes,
    IExecutionJobStore? jobs = null,
    IGeoprocessingOutputObjectStore? store = null) : IGeoprocessingFeatureStreamReader
{
    public IAsyncEnumerable<IFeature> ReadAsync(string reference, ExecutionJobRecord authorizedJob,
        long maximumBytes, CancellationToken cancellationToken)
    {
        if (jobs is null || store is null)
        {
            throw new InvalidOperationException("The shared feature stream output store is unavailable.");
        }

        return DurableFeatureStream.ReadAsync(reference, authorizedJob, jobs, store,
            options.CurrentValue, maximumBytes, workspaceScopes, cancellationToken);
    }

    public IAsyncEnumerable<VerifiedFeatureRow> ReadRowsAsync(string reference, ExecutionJobRecord authorizedJob,
        long maximumBytes, CancellationToken cancellationToken)
    {
        if (jobs is null || store is null)
        {
            throw new InvalidOperationException("The shared feature stream output store is unavailable.");
        }

        return DurableFeatureStream.ReadRowsAsync(
            new DurableFeatureStreamReadRequest
            {
                Reference = reference,
                AuthorizedJob = authorizedJob,
                Jobs = jobs,
                Store = store,
                Options = options.CurrentValue,
                MaximumBytes = maximumBytes,
                WorkspaceScopes = workspaceScopes,
            },
            cancellationToken);
    }
}
