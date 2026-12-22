// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed record AppendWriteRequest(string ServiceId, int LayerId, GeoServicesFeature[] Features)
{
    public required bool RollbackOnFailure { get; init; }

    public string? GdbVersion { get; init; }

    public AppendUpsert? Upsert { get; init; }
}

internal sealed record AppendUpsert(MetadataV2Layer Publication, FeatureServerEndpoints.AppendUpsertTarget Target)
{
    public required AppendMatchField MatchField { get; init; }
}

internal sealed record AppendWriteResult(IResult Result, AppendPartition Partition);

internal sealed class AppendWriter(HttpContext context, AppendWriteRequest request)
{
    private const int MaxAttempts = 3;

    public bool MayHaveCommitted { get; set; }

    // Another request can add one of the keys after the lookup. The store refuses the batch before writing it,
    // and the next lookup finds that row and updates it.
    public async Task<AppendWriteResult> WriteAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await WriteOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ExpectedAbsenceException ex)
            {
                MayHaveCommitted = false;
                if (!ex.RowAppeared || attempt == MaxAttempts)
                {
                    return new AppendWriteResult(
                        StandardErrorHelpers.CreateConflict(context, ex.Message, ["Nothing was added or updated. Send the request again."]),
                        AppendPartition.AddsOnly(request.Features));
                }
            }
        }
    }

    private async Task<AppendWriteResult> WriteOnceAsync(CancellationToken cancellationToken)
    {
        var partition = AppendPartition.AddsOnly(request.Features);
        if (request.Upsert is { } upsert)
        {
            var (found, error) = await FindMatchesAsync(upsert, cancellationToken).ConfigureAwait(false);
            if (found is null)
            {
                return new AppendWriteResult(
                    StandardErrorHelpers.CreateBadRequest(context, "Invalid upsertMatchingField", [error!]), partition);
            }

            partition = FeatureServerEndpoints.PartitionAppendFeatures(request.Features, found.ObjectIdByKey, upsert.MatchField)
                with { ExpectedAbsences = found.ExpectedAbsences };
        }

        var edits = FeatureServerEndpoints.CreateAppendApplyEditsRequest(
            partition.Adds, partition.Updates, request.RollbackOnFailure, request.GdbVersion);
        edits.ExpectedAbsences = partition.ExpectedAbsences;
        MayHaveCommitted = true;
        var result = await context.RequestServices.GetRequiredService<FeatureServerEditsHandler>().HandleApplyEditsAsync(
            request.ServiceId,
            request.LayerId,
            edits,
            context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Edits,
            new ApplyEditsIdempotencyChoice(null),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new AppendWriteResult(result, partition);
    }

    private async Task<(AppendUpsertMatches? Found, string? Error)> FindMatchesAsync(AppendUpsert upsert, CancellationToken cancellationToken)
    {
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(upsert.Publication);
        return await FeatureServerEndpoints.ResolveAppendUpsertMatchesAsync(context, upsert.Target, cancellationToken).ConfigureAwait(false);
    }
}
