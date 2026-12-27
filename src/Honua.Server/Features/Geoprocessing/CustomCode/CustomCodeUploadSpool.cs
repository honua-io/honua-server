// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Cryptography;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Security;
using Honua.Geoprocessing.CustomCode;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Geoprocessing.CustomCode;

internal enum UploadSpoolAcquireStatus
{
    Acquired,
    PerJobLimitReached,
    PerTenantLimitReached,
    Saturated,
}

internal readonly record struct UploadSpoolAcquisition(UploadSpoolAcquireStatus Status, IDisposable? Lease);

internal readonly record struct SpoolReadTimeouts(TimeSpan Idle, TimeSpan Total);

internal readonly record struct SpoolReadRequest(
    Stream Spool,
    long ExpectedLength,
    SpoolReadTimeouts Timeouts);

internal readonly record struct UploadSpoolLimits(int MaxGlobal, int MaxPerJob, int MaxPerTenant);

internal sealed class SpoolUploadRequest
{
    public required string JobId { get; init; }
    public required string Name { get; init; }
    public required int Attempt { get; init; }
    public required long Length { get; init; }
    public required string Credential { get; init; }
    public required CustomCodeArtifactDescriptor Artifact { get; init; }
    public required IExecutionJobStore Jobs { get; init; }
    public required ICloudFileStorage Storage { get; init; }
}

internal readonly record struct SpoolUploadOutcome(
    CustomCodeArtifactDescriptor Artifact,
    UploadResult? Uploaded,
    IResult? Refusal);

internal sealed class UploadSpoolLimiter(UploadSpoolLimits limits, TimeSpan acquireTimeout) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _activePerJob = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _activePerTenant = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _semaphore = new(limits.MaxGlobal, limits.MaxGlobal);

    public async Task<UploadSpoolAcquisition> TryAcquireAsync(
        string tenantId,
        string jobId,
        CancellationToken cancellationToken)
    {
        var tenantKey = string.IsNullOrWhiteSpace(tenantId) ? "__default__" : tenantId.Trim();
        var reservation = TryReserveSlots(tenantKey, jobId);
        if (reservation != UploadSpoolAcquireStatus.Acquired)
        {
            return new UploadSpoolAcquisition(reservation, null);
        }

        var acquired = false;
        try
        {
            acquired = await _semaphore.WaitAsync(acquireTimeout, cancellationToken).ConfigureAwait(false);
            if (!acquired)
            {
                return new UploadSpoolAcquisition(UploadSpoolAcquireStatus.Saturated, null);
            }

#pragma warning disable CA2000 // Ownership transfers to the returned UploadSpoolAcquisition.Lease; caller disposes it.
            return new UploadSpoolAcquisition(UploadSpoolAcquireStatus.Acquired, new Lease(this, tenantKey, jobId));
#pragma warning restore CA2000
        }
        finally
        {
            if (!acquired)
            {
                ReleaseSlots(tenantKey, jobId);
            }
        }
    }

    public void Dispose() => _semaphore.Dispose();

    private UploadSpoolAcquireStatus TryReserveSlots(string tenantKey, string jobId)
    {
        lock (_gate)
        {
            var currentJob = _activePerJob.GetValueOrDefault(jobId);
            if (currentJob >= limits.MaxPerJob)
            {
                return UploadSpoolAcquireStatus.PerJobLimitReached;
            }

            var currentTenant = _activePerTenant.GetValueOrDefault(tenantKey);
            if (currentTenant >= limits.MaxPerTenant)
            {
                return UploadSpoolAcquireStatus.PerTenantLimitReached;
            }

            _activePerJob[jobId] = currentJob + 1;
            _activePerTenant[tenantKey] = currentTenant + 1;
            return UploadSpoolAcquireStatus.Acquired;
        }
    }

    private void Release(string tenantKey, string jobId)
    {
        ReleaseSlots(tenantKey, jobId);
        _semaphore.Release();
    }

    private void ReleaseSlots(string tenantKey, string jobId)
    {
        lock (_gate)
        {
            DecrementSlot(_activePerJob, jobId);
            DecrementSlot(_activePerTenant, tenantKey);
        }
    }

    private static void DecrementSlot(Dictionary<string, int> counts, string key)
    {
        if (counts.TryGetValue(key, out var current) && current > 1)
        {
            counts[key] = current - 1;
        }
        else
        {
            counts.Remove(key);
        }
    }

    private sealed class Lease(UploadSpoolLimiter owner, string tenantKey, string jobId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(tenantKey, jobId);
            }
        }
    }
}

internal static class CustomCodeUploadSpool
{
    private static readonly SpoolReadTimeouts UploadTimeouts = new(
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(5));

    public static async Task<SpoolUploadOutcome> SpoolAndUploadAsync(
        SpoolUploadRequest input,
        HttpContext context,
        Func<ExecutionJobRecord?, int, string, bool> isLiveAttempt)
    {
        await using var spool = PrivateTempFile.CreateScratch("honua-custom-code-upload-", null, 64 * 1024);
        var readResult = await ReadBodyIntoSpoolAsync(
            context,
            new SpoolReadRequest(spool, input.Length, UploadTimeouts)).ConfigureAwait(false);
        if (readResult.Refusal is not null)
        {
            return new SpoolUploadOutcome(input.Artifact, null, readResult.Refusal);
        }

        var artifact = input.Artifact with { Sha256 = readResult.Sha256, State = "available" };
        spool.Position = 0;
        var beforeUpload = await input.Jobs.GetAsync(input.JobId, context.RequestAborted).ConfigureAwait(false);
        if (!isLiveAttempt(beforeUpload, input.Attempt, input.Credential))
        {
            return new SpoolUploadOutcome(artifact, null, Problem(context, 409, "The job attempt ended during upload."));
        }

        var uploaded = await input.Storage.UploadIfMatchAsync(new FileUploadRequest
        {
            Content = spool,
            FileName = input.Name,
            ContentType = artifact.ContentType,
            SizeBytes = input.Length,
            ObjectKeyOverride = artifact.ObjectKey,
            TimeToLive = TimeSpan.FromDays(7),
            EnableChunkedUpload = false,
            Metadata = ImmutableDictionary<string, string>.Empty.Add("sha256", artifact.Sha256!),
        }, expectedETag: null, context.RequestAborted).ConfigureAwait(false);
        return new SpoolUploadOutcome(artifact, uploaded, null);
    }

    internal static async Task<(string? Sha256, IResult? Refusal)> ReadBodyIntoSpoolAsync(
        HttpContext context,
        SpoolReadRequest request)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        totalCts.CancelAfter(request.Timeouts.Total);
        var readState = new ChunkReadState(new byte[64 * 1024], request.Timeouts.Idle, totalCts.Token);
        long readTotal = 0;
        while (true)
        {
            var chunk = await ReadChunkAsync(context, readState).ConfigureAwait(false);
            if (chunk.Refusal is not null)
            {
                return (null, chunk.Refusal);
            }

            if (chunk.BytesRead == 0)
            {
                break;
            }

            readTotal += chunk.BytesRead;
            if (readTotal > request.ExpectedLength)
            {
                return (null, Problem(context, 413, "The body exceeds its reserved byte length."));
            }

            hash.AppendData(readState.Buffer, 0, chunk.BytesRead);
            var data = readState.Buffer.AsMemory(0, chunk.BytesRead);
            if (await WriteSpoolChunkAsync(context, new SpoolChunkWrite(request.Spool, data, totalCts.Token)).ConfigureAwait(false) is { } refusal)
            {
                return (null, refusal);
            }
        }

        return readTotal != request.ExpectedLength
            ? (null, Problem(context, 400, "The body does not match its declared byte length."))
            : (Convert.ToHexStringLower(hash.GetHashAndReset()), null);
    }

    private readonly record struct ChunkReadState(byte[] Buffer, TimeSpan IdleTimeout, CancellationToken TotalToken);

    private readonly record struct SpoolChunkWrite(Stream Spool, ReadOnlyMemory<byte> Data, CancellationToken TotalToken);

    private static async Task<(int BytesRead, IResult? Refusal)> ReadChunkAsync(
        HttpContext context,
        ChunkReadState state)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(state.TotalToken);
        readCts.CancelAfter(state.IdleTimeout);
        try
        {
            var read = await context.Request.Body.ReadAsync(state.Buffer, readCts.Token).ConfigureAwait(false);
            return (read, null);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            var detail = state.TotalToken.IsCancellationRequested
                ? "Artifact upload exceeded its maximum duration."
                : "Artifact upload body read timed out while waiting for data.";
            return (0, Problem(context, StatusCodes.Status408RequestTimeout, detail));
        }
    }

    private static async Task<IResult?> WriteSpoolChunkAsync(HttpContext context, SpoolChunkWrite write)
    {
        try
        {
            await write.Spool.WriteAsync(write.Data, write.TotalToken).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Problem(context, StatusCodes.Status408RequestTimeout,
                "Artifact upload exceeded its maximum duration.");
        }
    }

    private static IResult Problem(HttpContext context, int status, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(context, status, ProblemDetailsHelpers.GetTitle(status), detail);
}
