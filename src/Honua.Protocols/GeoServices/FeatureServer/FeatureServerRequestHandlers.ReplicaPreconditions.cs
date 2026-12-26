// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    internal sealed class ReplicaUploadFingerprintInput
    {
        public required string SyncDirection { get; init; }
        public required bool RollbackOnFailure { get; init; }
        public required bool LastWriteWins { get; init; }
        public required string EditsJson { get; init; }
        public long? ExpectedServerGen { get; init; }
    }

    // Hash the effective rollback semantics so omitted rollbackOnFailure (which defaults to true) matches explicit true and never collides with explicit false.
    internal static string ComputeReplicaUploadFingerprint(ReplicaUploadFingerprintInput input)
    {
        var material = string.Concat(
            input.SyncDirection.Trim().ToLowerInvariant(), "\n",
            input.RollbackOnFailure ? "rollback" : "best-effort", "\n",
            input.LastWriteWins ? "lastWriteWins" : "manualReview", "\n",
            input.ExpectedServerGen is { } gen ? $"expectedServerGen:{gen.ToString(CultureInfo.InvariantCulture)}\n" : string.Empty,
            input.EditsJson);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material)));
    }

    private static (bool LastWriteWins, long? ExpectedServerGen, IResult? Error) ParseSyncConflictAndPrecondition(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> values)
    {
        if (!TryParseConflictHandling(values, out var lastWriteWins, out var conflictHandlingError))
        {
            return (default, null, StandardErrorHelpers.CreateBadRequest(
                context, "Invalid conflictHandling parameter", [conflictHandlingError!]));
        }

        var (expectedServerGen, expectedServerGenError) = ParseExpectedServerGen(values);
        if (expectedServerGenError is not null)
        {
            return (default, null, StandardErrorHelpers.CreateBadRequest(
                context, "Invalid expectedServerGen parameter", [expectedServerGenError]));
        }

        return (lastWriteWins, expectedServerGen, null);
    }

    private static (long? ExpectedServerGen, string? Error) ParseExpectedServerGen(
        IReadOnlyDictionary<string, StringValues> values)
    {
        var raw = GetValueString(values, "expectedServerGen");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
        {
            return (null, "expectedServerGen must be a non-negative integer.");
        }

        return (parsed, null);
    }
}
