// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    // Stages the work in one writer transaction and commits it. When the provider cannot confirm the commit the rows may
    // already be durable, so the idempotency reservations are kept and nothing is rolled back.
    private static async Task<IResult> RunInSharedEditTransactionAsync(
        SharedEditTransactionWork work,
        CancellationToken cancellationToken)
    {
        var ambient = new AmbientFeatureEditTransaction { Transaction = work.Transaction };
        var outcome = FeatureWriterTransactionCommitOutcome.Unknown;
        await using (work.Transaction.ConfigureAwait(false))
        {
            try
            {
                var stage = await work.StageAsync(ambient, cancellationToken).ConfigureAwait(false);
                if (!stage.Commit)
                {
                    return stage.Result;
                }

                ambient.Answer = stage.Answer;
                outcome = await work.EditsHandler.CommitAmbientEditTransactionAsync(ambient, cancellationToken).ConfigureAwait(false);
                if (outcome == FeatureWriterTransactionCommitOutcome.Committed)
                {
                    return stage.Result;
                }

                if (outcome == FeatureWriterTransactionCommitOutcome.SupersededByExistingReceipt && work.Superseded is { } superseded)
                {
                    return superseded();
                }

                ambient.PreserveReservations = true;
                return work.CommitOutcomeUnknown();
            }
            finally
            {
                if (outcome != FeatureWriterTransactionCommitOutcome.Committed && !ambient.PreserveReservations)
                {
                    await work.EditsHandler.RollbackAmbientEditTransactionAsync(ambient).ConfigureAwait(false);
                }
            }
        }
    }

    private sealed class SharedEditTransactionWork
    {
        public required FeatureServerEditsHandler EditsHandler { get; init; }

        public required IFeatureWriterTransaction Transaction { get; init; }

        public required Func<AmbientFeatureEditTransaction, CancellationToken, Task<SharedEditStage>> StageAsync { get; init; }

        public required Func<IResult> CommitOutcomeUnknown { get; init; }

        // Another request committed an answer for the same key first, so nothing from this one was kept. Null for work without a key.
        public Func<IResult>? Superseded { get; init; }
    }

    private sealed class SharedEditStage
    {
        public required IResult Result { get; init; }

        public bool Commit { get; private init; }

        public AmbientEditAnswer? Answer { get; private init; }

        public static SharedEditStage CommitThenReturn(IResult result, AmbientEditAnswer? answer = null)
            => new() { Result = result, Commit = true, Answer = answer };

        public static SharedEditStage ReturnWithoutCommit(IResult result) => new() { Result = result };
    }
}
