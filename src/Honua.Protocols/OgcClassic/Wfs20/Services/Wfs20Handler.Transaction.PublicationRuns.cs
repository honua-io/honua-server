// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    // Each publication has its own locks, edit gate and event service, so a write names one publication.
    // Publications that share a storage layer are written in request order, because they can address the same rows.
    private static IEnumerable<ImmutableArray<PreparedTransactionOperation>> SplitIntoPublicationRuns(
        ImmutableArray<PreparedTransactionOperation> operations)
    {
        foreach (var layerOperations in operations.GroupBy(static operation => operation.Descriptor.StorageLayerId))
        {
            var run = ImmutableArray.CreateBuilder<PreparedTransactionOperation>();
            foreach (var operation in layerOperations.OrderBy(static operation => operation.Sequence))
            {
                if (run.Count > 0 && PublicationIdOf(run[0]) != PublicationIdOf(operation))
                {
                    yield return run.DrainToImmutable();
                }

                run.Add(operation);
            }

            yield return run.DrainToImmutable();
        }
    }

    private static string PublicationIdOf(PreparedTransactionOperation operation)
        => operation.Descriptor.Publication.Metadata.Id;

    // An update is guarded by the row state read before the transaction. Once an earlier run has written
    // the row, the guard must expect the state that run wrote, or the transaction conflicts with itself.
    private sealed class WrittenRowStates
    {
        private readonly Dictionary<(int StorageLayerId, long ObjectId), string> _tokens = [];

        public ImmutableArray<PreparedTransactionOperation> Advance(ImmutableArray<PreparedTransactionOperation> run)
            => _tokens.Count == 0 ? run : [.. run.Select(Advance)];

        public void Record(ImmutableArray<PreparedTransactionOperation> run, FeatureEditResult result)
        {
            if (result.UpdateResults.IsDefaultOrEmpty)
            {
                return;
            }

            var storageLayerId = run[0].Descriptor.StorageLayerId;
            foreach (var update in result.UpdateResults)
            {
                if (update is { IsSuccess: true, ObjectId: { } objectId, WrittenStateToken: { } token })
                {
                    _tokens[(storageLayerId, objectId)] = token;
                }
            }
        }

        private PreparedTransactionOperation Advance(PreparedTransactionOperation operation)
            => operation.EditOperation is { Kind: FeatureEditOperationKind.Update, Feature: { } feature } edit &&
                _tokens.TryGetValue((operation.Descriptor.StorageLayerId, feature.Id), out var token)
                ? operation with { EditOperation = edit with { Feature = feature with { ReadStateToken = token } } }
                : operation;
    }
}
