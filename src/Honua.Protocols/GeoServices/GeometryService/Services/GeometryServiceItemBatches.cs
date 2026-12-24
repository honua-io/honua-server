// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

// Runs the items of one request through the database a batch at a time, in request order.
// One failing item fails the whole batch it is in, and the database does not say which item it
// was. That stretch is then repeated one item at a time, so the request reports the error of its
// first failing item, as if no batch had been tried.
internal static class GeometryServiceItemBatches
{
    internal const int MaxItems = 100;

    // A batch stops growing once its prepared items reach this size.
    internal const long MaxBytes = 8L * 1024 * 1024;

    public static async Task<TResult[]> RunAsync<TResult>(
        int itemCount,
        Func<int, byte[]> prepare,
        Func<IReadOnlyList<byte[]>, Task<TResult[]>> run)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        ArgumentNullException.ThrowIfNull(run);

        var results = new TResult[itemCount];
        var completed = 0;
        var oneByOneUntil = 0;
        while (completed < itemCount)
        {
            var batchLimit = completed < oneByOneUntil ? 1 : Math.Min(MaxItems, itemCount - completed);
            var batch = PrepareBatch(completed, batchLimit, prepare);
            try
            {
                (await RunBatchAsync(batch, run).ConfigureAwait(false)).CopyTo(results, completed);
                completed += batch.Count;
            }
            catch (Exception ex) when (batch.Count > 1 && MayBeCausedByOneItem(ex))
            {
                oneByOneUntil = completed + batch.Count;
            }
        }

        return results;
    }

    private static async Task<TResult[]> RunBatchAsync<TResult>(
        List<byte[]> batch,
        Func<IReadOnlyList<byte[]>, Task<TResult[]>> run)
    {
        var results = await run(batch).ConfigureAwait(false);
        return results.Length == batch.Count
            ? results
            : throw new InvalidOperationException("The number of results differs from the number of items.");
    }

    private static bool MayBeCausedByOneItem(Exception exception)
        => exception is not (OperationCanceledException or OutOfMemoryException or ServiceUnavailableException);

    // An item that cannot be prepared ends the batch before it, so the items ahead of it still run
    // together. It then comes first in the next batch and its error leaves this method.
    private static List<byte[]> PrepareBatch(int firstItem, int batchLimit, Func<int, byte[]> prepare)
    {
        var first = prepare(firstItem);
        var batch = new List<byte[]>(batchLimit) { first };
        var batchBytes = (long)first.Length;
        while (batch.Count < batchLimit && batchBytes < MaxBytes)
        {
            byte[] item;
            try
            {
                item = prepare(firstItem + batch.Count);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                return batch;
            }

            batch.Add(item);
            batchBytes += item.Length;
        }

        return batch;
    }
}
