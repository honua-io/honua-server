// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Server.Features.Protocols.Zarr.Models;

namespace Honua.Server.Features.Protocols.Zarr;

internal sealed record ZarrStoreResolution(
    ZarrRegistration? Selected,
    ZarrPlanStoreSelection Selection,
    ZarrPlanRefusalReason? Refusal);

internal sealed record ZarrPlanSliceInput(
    ZarrPlanRequestDescriptor Request,
    ZarrStoreResolution StoreResolution,
    ZarrTileBounds Bounds,
    (DateTimeOffset? Start, DateTimeOffset? End)? Datetime,
    int? VerticalIndex,
    int RequestedSrid,
    long MaxOutputBytes);

internal static class ZarrTilePlanBuilder
{
    private const long CompressedOverheadPerChunk = 1024;

    public static string FormatStoreId(long registrationId)
        => registrationId.ToString(CultureInfo.InvariantCulture);

    public static ZarrStoreResolution SelectStore(
        IReadOnlyList<ZarrRegistration> registrations,
        string? explicitStoreId)
    {
        var servable = registrations
            .Where(static candidate => candidate.Metadata is not null)
            .OrderBy(static candidate => candidate.Id)
            .ToArray();
        var candidateIds = servable.Select(static candidate => FormatStoreId(candidate.Id)).ToArray();

        if (servable.Length == 0)
        {
            return Unresolved(candidateIds, "not_found", "No servable Zarr coverage is registered for this layer.");
        }

        if (!string.IsNullOrWhiteSpace(explicitStoreId))
        {
            var requested = explicitStoreId.Trim();
            var match = servable.FirstOrDefault(candidate =>
                string.Equals(FormatStoreId(candidate.Id), requested, StringComparison.Ordinal));
            if (match is null)
            {
                return Unresolved(candidateIds, "not_found", "The requested storeId is not registered as a servable store for this layer.");
            }

            return Resolved(match, candidateIds, "explicit-store-id");
        }

        var reason = servable.Length == 1 ? "single-store" : "default-primary";
        return Resolved(servable[0], candidateIds, reason);
    }

    public static ZarrTilePlanResponse BuildRefusal(
        ZarrPlanRequestDescriptor request,
        ZarrPlanStoreSelection storeSelection,
        string code,
        string message)
        => new()
        {
            Request = request,
            StoreSelection = storeSelection,
            Decision = new ZarrPlanDecision
            {
                Outcome = "refuse",
                RefusalReasons = [new ZarrPlanRefusalReason { Code = code, Message = TruncateMessage(message) }],
            },
            Reads = [],
            Totals = new ZarrPlanTotals
            {
                ChunkCount = 0,
                EstimatedDecodedBytes = 0,
                EstimatedCompressedBytes = 0,
                EstimatedOutputBytes = 0,
            },
        };

    public static ZarrTilePlanResponse BuildPlan(ZarrPlanSliceInput input)
    {
        if (input.StoreResolution.Selected?.Metadata is not { } metadata)
        {
            var refusal = input.StoreResolution.Refusal
                ?? new ZarrPlanRefusalReason { Code = "not_found", Message = "No servable Zarr coverage is registered for this layer." };
            return BuildRefusal(input.Request, input.StoreResolution.Selection, refusal.Code, refusal.Message);
        }

        if (input.RequestedSrid != metadata.Srid)
        {
            return BuildRefusal(
                input.Request,
                input.StoreResolution.Selection,
                "crs_mismatch",
                $"Requested CRS EPSG:{input.RequestedSrid.ToString(CultureInfo.InvariantCulture)} does not match coverage CRS EPSG:{metadata.Srid.ToString(CultureInfo.InvariantCulture)}.");
        }

        if (!ZarrTileSlicePlanner.TryPlan(
                metadata,
                input.Request.Variable,
                input.Bounds,
                input.Datetime,
                input.VerticalIndex,
                input.MaxOutputBytes,
                out var slice,
                out var error))
        {
            var (code, message) = ClassifyPlanError(error);
            return BuildRefusal(input.Request, input.StoreResolution.Selection, code, message);
        }

        return BuildFromSlice(input.Request, input.StoreResolution.Selection, slice!);
    }

    private readonly record struct ChunkComputation(
        ZarrPlanChunkRange[] Ranges,
        long ChunkCount,
        long ChunkElements,
        long OutputElements);

    private static ZarrTilePlanResponse BuildFromSlice(
        ZarrPlanRequestDescriptor request,
        ZarrPlanStoreSelection storeSelection,
        ZarrTileSlicePlan slice)
    {
        var array = slice.Plan.Array;
        var elementSize = ResolveElementSize(array.DataType);
        var chunks = ComputeChunkRanges(array, slice.Plan.Request);
        var decodedBytes = SaturatingMultiply(SaturatingMultiply(chunks.ChunkCount, chunks.ChunkElements), elementSize);
        var compressedBytes = SaturatingAdd(decodedBytes, SaturatingMultiply(chunks.ChunkCount, CompressedOverheadPerChunk));
        var outputBytes = SaturatingMultiply(chunks.OutputElements, elementSize);
        var read = new ZarrPlanArrayRead
        {
            ArrayName = array.Name,
            Dtype = array.DataType,
            ChunkShape = array.Chunks,
            ChunkRanges = chunks.Ranges,
            ChunkCount = chunks.ChunkCount,
            EstimatedDecodedBytes = decodedBytes,
            EstimatedCompressedBytes = compressedBytes,
        };

        var refusals = CollectLimitRefusals(chunks.ChunkCount, decodedBytes, compressedBytes);
        return new ZarrTilePlanResponse
        {
            Request = request,
            StoreSelection = storeSelection,
            Decision = new ZarrPlanDecision
            {
                Outcome = refusals.Length == 0 ? "allow" : "refuse",
                RefusalReasons = refusals,
            },
            Reads = [read],
            Totals = new ZarrPlanTotals
            {
                ChunkCount = chunks.ChunkCount,
                EstimatedDecodedBytes = decodedBytes,
                EstimatedCompressedBytes = compressedBytes,
                EstimatedOutputBytes = outputBytes,
            },
        };
    }

    private static ChunkComputation ComputeChunkRanges(ZarrArrayMetadata array, ZarrSubsetRequest subset)
    {
        var chunkRanges = new ZarrPlanChunkRange[array.Shape.Length];
        long chunkCount = 1;
        long chunkElements = 1;
        long outputElements = 1;

        for (var i = 0; i < array.Shape.Length; i++)
        {
            var chunkLen = Math.Max(1, array.Chunks[i]);
            var startChunk = subset.Start[i] / chunkLen;
            var stopChunk = Math.Max(startChunk + 1, (subset.Stop[i] + chunkLen - 1) / chunkLen);
            chunkRanges[i] = new ZarrPlanChunkRange
            {
                Axis = i < array.DimensionNames.Length ? array.DimensionNames[i] : $"dim_{i}",
                Start = startChunk,
                Stop = stopChunk,
            };
            chunkCount = SaturatingMultiply(chunkCount, stopChunk - startChunk);
            chunkElements = SaturatingMultiply(chunkElements, chunkLen);
            outputElements = SaturatingMultiply(outputElements, Math.Max(0, subset.Stop[i] - subset.Start[i]));
        }

        return new ChunkComputation(chunkRanges, chunkCount, chunkElements, outputElements);
    }

    private static ZarrPlanRefusalReason[] CollectLimitRefusals(long chunkCount, long decodedBytes, long compressedBytes)
    {
        var reasons = new List<ZarrPlanRefusalReason>();
        if (chunkCount > ZarrTilePlanConstants.MaxChunks)
        {
            reasons.Add(new ZarrPlanRefusalReason { Code = "chunk_limit_exceeded", Message = "Request exceeds the maximum chunk count limit." });
        }

        if (decodedBytes > ZarrTilePlanConstants.MaxDecodedBytes)
        {
            reasons.Add(new ZarrPlanRefusalReason { Code = "decoded_byte_limit_exceeded", Message = "Request exceeds the maximum decoded byte limit." });
        }

        if (compressedBytes > ZarrTilePlanConstants.MaxCompressedBytes)
        {
            reasons.Add(new ZarrPlanRefusalReason { Code = "compressed_byte_limit_exceeded", Message = "Request exceeds the maximum compressed byte limit." });
        }

        return [.. reasons];
    }

    private static (string Code, string Message) ClassifyPlanError(string? error)
    {
        var safeMessage = TruncateMessage(error ?? "The request could not be planned against the coverage.");
        if (safeMessage.Contains("not available in the coverage", StringComparison.OrdinalIgnoreCase)
            || safeMessage.Contains("does not expose any variables", StringComparison.OrdinalIgnoreCase))
        {
            return ("variable_not_found", safeMessage);
        }

        if (safeMessage.Contains("more than", StringComparison.OrdinalIgnoreCase)
            && safeMessage.Contains("chunk", StringComparison.OrdinalIgnoreCase))
        {
            return ("chunk_limit_exceeded", safeMessage);
        }

        if (safeMessage.Contains("exceeds", StringComparison.OrdinalIgnoreCase)
            || safeMessage.Contains("byte", StringComparison.OrdinalIgnoreCase))
        {
            return ("decoded_byte_limit_exceeded", safeMessage);
        }

        return ("axis_out_of_range", safeMessage);
    }

    private static ZarrStoreResolution Resolved(ZarrRegistration selected, string[] candidateIds, string reason)
        => new(
            selected,
            new ZarrPlanStoreSelection
            {
                StoreId = FormatStoreId(selected.Id),
                ZarrFormat = selected.Metadata!.ZarrFormat == ZarrFormatVersion.V3 ? "v3" : "v2",
                SelectionReason = reason,
                CandidateStoreIds = candidateIds,
            },
            Refusal: null);

    private static ZarrStoreResolution Unresolved(string[] candidateIds, string code, string message)
        => new(
            Selected: null,
            new ZarrPlanStoreSelection
            {
                StoreId = null,
                ZarrFormat = null,
                SelectionReason = "unresolved",
                CandidateStoreIds = candidateIds,
            },
            new ZarrPlanRefusalReason { Code = code, Message = TruncateMessage(message) });

    private static long ResolveElementSize(string dtype)
    {
        var trimmed = dtype.Trim().TrimStart('<', '>', '|', '=').ToLowerInvariant();
        if (trimmed is "float64" or "f8" or "int64" or "i8" or "uint64" or "u8")
        {
            return 8;
        }

        if (trimmed is "float32" or "f4" or "int32" or "i4" or "uint32" or "u4")
        {
            return 4;
        }

        if (trimmed is "float16" or "f2" or "int16" or "i2" or "uint16" or "u2")
        {
            return 2;
        }

        return 1;
    }

    private static long SaturatingMultiply(long left, long right)
    {
        if (left <= 0 || right <= 0)
        {
            return 0;
        }

        return left > long.MaxValue / right ? long.MaxValue : left * right;
    }

    private static long SaturatingAdd(long left, long right)
        => left > long.MaxValue - right ? long.MaxValue : left + right;

    private static string TruncateMessage(string message)
        => message.Length <= 256 ? message : message[..256];
}
