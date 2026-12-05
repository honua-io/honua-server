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
        var committed = false;
        await using (work.Transaction.ConfigureAwait(false))
        {
            try
            {
                var stage = await work.StageAsync(ambient, cancellationToken).ConfigureAwait(false);
                if (!stage.Commit)
                {
                    return stage.Result;
                }

                committed = await work.EditsHandler.CommitAmbientEditTransactionAsync(ambient, cancellationToken)
                    .ConfigureAwait(false);
                if (!committed)
                {
                    ambient.PreserveReservations = true;
                    return work.CommitOutcomeUnknown();
                }

                return stage.Result;
            }
            finally
            {
                if (!committed && !ambient.PreserveReservations)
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
    }

    private sealed class SharedEditStage
    {
        public required IResult Result { get; init; }

        public bool Commit { get; private init; }

        public static SharedEditStage CommitThenReturn(IResult result) => new() { Result = result, Commit = true };

        public static SharedEditStage ReturnWithoutCommit(IResult result) => new() { Result = result };
    }
}
