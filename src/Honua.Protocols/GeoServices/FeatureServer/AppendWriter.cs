// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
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

    public bool SkipInserts { get; init; }

    public string? GdbVersion { get; init; }

    public AppendUpsert? Upsert { get; init; }

    public EditReceiptClaim? Claim { get; init; }
}

internal sealed record AppendUpsert(MetadataV2Layer Publication, FeatureServerEndpoints.AppendUpsertTarget Target)
{
    public required AppendMatchField MatchField { get; init; }
}

internal sealed record AppendWriteResult(IResult Result, AppendPartition Partition);

internal sealed class AppendWriter(HttpContext context, AppendWriteRequest request) : IDisposable
{
    private const int MaxAttempts = 3;

    private static readonly KeyedAsyncLock NewKeyWriters = new();

    private IDisposable? _turn;

    public EditWriteOutcome Outcome { get; } = new();

    public void Dispose() => _turn?.Dispose();

    // The store refuses the batch before writing it when a new key has been added since the lookup, or a row to
    // update changes while the batch waits. The next lookup sees the rows as they are now.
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
                if (!ex.LookAgain || attempt == MaxAttempts)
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
        var (partition, expectedAbsences, errorResult) = await PrepareWriteAsync(cancellationToken).ConfigureAwait(false);
        if (errorResult is not null)
        {
            return new AppendWriteResult(errorResult, partition);
        }

        if (request.SkipInserts)
        {
            partition = new AppendPartition([], partition.Updates) { UpdatePositions = partition.UpdatePositions };
            expectedAbsences = ImmutableArray<ExpectedAbsence>.Empty;
            if (partition.Updates.Length == 0)
            {
                return EmptySkipInsertsResult(partition);
            }
        }

        var edits = FeatureServerEndpoints.CreateAppendApplyEditsRequest(
            partition.Adds, partition.Updates, request.RollbackOnFailure, request.GdbVersion);
        edits.ExpectedAbsences = expectedAbsences;
        Outcome.Receipt = EditReceipt.ForAppend(request.Claim, partition);
        var result = await context.RequestServices.GetRequiredService<FeatureServerEditsHandler>().HandleApplyEditsAsync(
            request.ServiceId,
            request.LayerId,
            edits,
            context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Edits,
            new ApplyEditsIdempotencyChoice(null) { WriteOutcome = Outcome },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new AppendWriteResult(result, partition);
    }

    private async Task<(AppendPartition Partition, ImmutableArray<ExpectedAbsence> ExpectedAbsences, IResult? Error)>
        PrepareWriteAsync(CancellationToken cancellationToken)
    {
        var partition = AppendPartition.AddsOnly(request.Features);
        if (request.Upsert is not { } upsert)
        {
            return (partition, ImmutableArray<ExpectedAbsence>.Empty, null);
        }

        var (found, error) = request.SkipInserts
            ? await FindMatchesAsync(upsert, cancellationToken).ConfigureAwait(false)
            : await FindMatchesInTurnAsync(upsert, cancellationToken).ConfigureAwait(false);
        return found is null
            ? (partition, ImmutableArray<ExpectedAbsence>.Empty,
                StandardErrorHelpers.CreateBadRequest(context, "Invalid upsertMatchingField", [error!]))
            : (FeatureServerEndpoints.PartitionAppendFeatures(request.Features, found.ObjectIdByKey, upsert.MatchField),
                found.ExpectedAbsences, null);
    }

    private AppendWriteResult EmptySkipInsertsResult(AppendPartition partition)
    {
        Outcome.MayHaveCommitted = false;
        return new AppendWriteResult(
            Results.Json(
                new ApplyEditsResponse { Success = true, AddResults = [], UpdateResults = [] },
                FeatureServerJsonContext.Default.ApplyEditsResponse,
                contentType: "application/json"),
            partition);
    }

    // Upserts that add keys to a layer queue here before they hold a connection, so a busy layer cannot use up
    // the pool. The wait makes the first lookup stale.
    private async Task<(AppendUpsertMatches? Found, string? Error)> FindMatchesInTurnAsync(AppendUpsert upsert, CancellationToken cancellationToken)
    {
        var matches = await FindMatchesAsync(upsert, cancellationToken).ConfigureAwait(false);
        if (_turn is not null || matches.Found is not { ExpectedAbsences.IsEmpty: false })
        {
            return matches;
        }

        _turn = await NewKeyWriters.AcquireAsync(
            upsert.Target.StorageLayerId.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        return await FindMatchesAsync(upsert, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(AppendUpsertMatches? Found, string? Error)> FindMatchesAsync(AppendUpsert upsert, CancellationToken cancellationToken)
    {
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(upsert.Publication);
        return await FeatureServerEndpoints.ResolveAppendUpsertMatchesAsync(context, upsert.Target, cancellationToken).ConfigureAwait(false);
    }
}
