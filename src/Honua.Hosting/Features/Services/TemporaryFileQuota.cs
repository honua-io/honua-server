// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Admission;

namespace Honua.Infrastructure.Services;

internal readonly record struct StoredTemporaryFile(string? Owner, long Bytes);

// Local and shared storage split the same file-count and byte limits between callers the same way.
internal static class TemporaryFileQuota
{
    private const long MetadataOverheadBytes = 1024;
    private const string SignedInPrefix = "signed-in:";
    private const string AnonymousPrefix = "anonymous:";

    // Stored beside each file as an unkeyed digest: readers of the storage see no account name or client
    // address in clear text, but an IPv4 digest can be reversed by trying every address.
    public static string? OwnerOf(WorkCaller? caller)
        => caller is null
            ? null
            : (caller.IsSignedIn ? SignedInPrefix : AnonymousPrefix)
                + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(caller.Key)));

    public static void EnsureCapacity(
        IEnumerable<StoredTemporaryFile> liveFiles,
        StoredTemporaryFile incoming,
        TemporaryFileOptions options)
    {
        var count = new FairShareLedger();
        var bytes = new FairShareLedger();
        foreach (var file in liveFiles)
        {
            var owner = ParseOwner(file.Owner);
            count.Take(owner, 1);
            bytes.Take(owner, file.Bytes + MetadataOverheadBytes);
        }

        var caller = ParseOwner(incoming.Owner);
        var countUsage = count.UsageFor(caller, LimitOrUnbounded(options.MaxFileCount));
        if (countUsage.Used >= countUsage.Capacity)
        {
            throw Full($"Temporary file storage has reached the maximum file count ({options.MaxFileCount}).", options);
        }

        var incomingBytes = incoming.Bytes + MetadataOverheadBytes;
        var bytesUsage = bytes.UsageFor(caller, LimitOrUnbounded(options.MaxTotalStorageBytes));
        if (incomingBytes > bytesUsage.Capacity - bytesUsage.Used)
        {
            throw Full($"Temporary file storage has reached the maximum capacity ({options.MaxTotalStorageBytes} bytes).", options);
        }

        if (!FairShare.Admits(caller, countUsage, 1) || !FairShare.Admits(caller, bytesUsage, incomingBytes))
        {
            throw Full("Temporary file storage available to this caller is full. Retry after earlier files expire.", options);
        }
    }

    private static long LimitOrUnbounded(long limit) => limit > 0 ? limit : long.MaxValue;

    private static WorkCaller? ParseOwner(string? owner)
        => owner switch
        {
            null => null,
            _ when owner.StartsWith(SignedInPrefix, StringComparison.Ordinal) => WorkCaller.SignedIn(owner),
            _ => WorkCaller.Anonymous(owner),
        };

    private static TemporaryStorageLimitExceededException Full(string message, TemporaryFileOptions options)
        => new(message, options.StorageFullRetryAfterSeconds);
}
