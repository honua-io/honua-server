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
    Saturated,
}

internal readonly record struct UploadSpoolAcquisition(UploadSpoolAcquireStatus Status, IDisposable? Lease);

internal readonly record struct SpoolReadRequest(Stream Spool, long ExpectedLength, TimeSpan ReadIdleTimeout);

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

internal sealed class UploadSpoolLimiter(int maxGlobal, int maxPerJob, TimeSpan acquireTimeout) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _activePerJob = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _semaphore = new(maxGlobal, maxGlobal);

    public async Task<UploadSpoolAcquisition> TryAcquireAsync(string jobId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var current = _activePerJob.GetValueOrDefault(jobId);
            if (current >= maxPerJob)
            {
                return new UploadSpoolAcquisition(UploadSpoolAcquireStatus.PerJobLimitReached, null);
            }

            _activePerJob[jobId] = current + 1;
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
            return new UploadSpoolAcquisition(UploadSpoolAcquireStatus.Acquired, new Lease(this, jobId));
#pragma warning restore CA2000
        }
        finally
        {
            if (!acquired)
            {
                ReleaseJobSlot(jobId);
            }
        }
    }

    public void Dispose() => _semaphore.Dispose();

    private void Release(string jobId)
    {
        ReleaseJobSlot(jobId);
        _semaphore.Release();
    }

    private void ReleaseJobSlot(string jobId)
    {
        lock (_gate)
        {
            if (_activePerJob.TryGetValue(jobId, out var current) && current > 1)
            {
                _activePerJob[jobId] = current - 1;
            }
            else
            {
                _activePerJob.Remove(jobId);
            }
        }
    }

    private sealed class Lease(UploadSpoolLimiter owner, string jobId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(jobId);
            }
        }
    }
}

internal static class CustomCodeUploadSpool
{
    private static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromSeconds(30);

    public static async Task<SpoolUploadOutcome> SpoolAndUploadAsync(
        SpoolUploadRequest input,
        HttpContext context,
        Func<ExecutionJobRecord?, int, string, bool> isLiveAttempt)
    {
        await using var spool = PrivateTempFile.CreateScratch("honua-custom-code-upload-", null, 64 * 1024);
        var readResult = await ReadBodyIntoSpoolAsync(
            context,
            new SpoolReadRequest(spool, input.Length, ReadIdleTimeout)).ConfigureAwait(false);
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
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var buffer = new byte[64 * 1024];
        long readTotal = 0;
        while (true)
        {
            var chunk = await ReadChunkAsync(context, buffer, (readCts, request.ReadIdleTimeout)).ConfigureAwait(false);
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

            hash.AppendData(buffer, 0, chunk.BytesRead);
            await request.Spool.WriteAsync(buffer.AsMemory(0, chunk.BytesRead), context.RequestAborted).ConfigureAwait(false);
        }

        return readTotal != request.ExpectedLength
            ? (null, Problem(context, 400, "The body does not match its declared byte length."))
            : (Convert.ToHexStringLower(hash.GetHashAndReset()), null);
    }

    private static async Task<(int BytesRead, IResult? Refusal)> ReadChunkAsync(
        HttpContext context,
        byte[] buffer,
        (CancellationTokenSource TokenSource, TimeSpan IdleTimeout) timeout)
    {
        timeout.TokenSource.CancelAfter(timeout.IdleTimeout);
        try
        {
            var read = await context.Request.Body.ReadAsync(buffer, timeout.TokenSource.Token).ConfigureAwait(false);
            return (read, null);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return (0, Problem(context, StatusCodes.Status408RequestTimeout,
                "Artifact upload body read timed out while waiting for data."));
        }
    }

    private static IResult Problem(HttpContext context, int status, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(context, status, ProblemDetailsHelpers.GetTitle(status), detail);
}
