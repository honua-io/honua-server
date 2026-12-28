// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Scene.Domain;
using Honua.Scene.Assets;

namespace Honua.Infrastructure.Scene;

internal sealed record SceneAssetUpload
{
    public required ICloudFileStorage? Storage { get; init; }

    public required string StagingDirectory { get; init; }

    public required string OutputDirectory { get; init; }

    public required string SceneId { get; init; }
}

internal static class SceneAssetStorageUploader
{
    private const string AssetContentType = "application/octet-stream";

    private const int RollbackParallelism = 16;

    private static readonly TimeSpan RollbackBaseTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan RollbackTimePerObject = TimeSpan.FromMilliseconds(20);

    // Reserves the staged tree against the job's budget before the first object is sent. Returns the
    // object-store prefix, or null when the scene stays on local disk.
    internal static async Task<string?> UploadTreeAsync(
        SceneAssetUpload upload,
        SceneJobLease job,
        CancellationToken cancellationToken)
    {
        var storage = upload.Storage;

        // The returned prefix is recorded on the scene and read back verbatim, so it carries the
        // provider key prefix: a task role scoped to "<prefix>/*" can then write and read the assets.
        var prefix = storage is null
            ? null
            : $"{storage.ObjectKeyPrefix}{SceneAssetHydration.BuildPrefix(upload.SceneId)}/{job.DatasetId:N}";

        var files = EnumerateFiles(upload.StagingDirectory);
        job.ObserveScratchDirectory(upload.StagingDirectory);
        var output = new SceneOutputSize(files.Sum(file => file.Bytes), files.Count);
        await job.ReserveOutputAsync(output, new SceneAssetDestination(upload.OutputDirectory, prefix), cancellationToken)
            .ConfigureAwait(false);
        if (storage is null || prefix is null)
        {
            return null;
        }

        var writer = new SceneObjectWriter(storage, prefix);
        try
        {
            await writer.SendTreeAsync(upload.StagingDirectory, files, cancellationToken).ConfigureAwait(false);
            job.HoldUploadedOutput(writer.DeleteSentAsync);
            return prefix;
        }
        catch
        {
            // Nothing has registered this prefix yet, so no reader can depend on the objects.
            job.RecordUploadRollback(await writer.DeleteSentAsync().ConfigureAwait(false));
            throw;
        }
    }

    // A permission refusal is a configuration fault that retrying cannot fix; anything else may be transient.
    private static Exception UploadFailure(UploadResult result, string message)
    {
        var failure = new InvalidOperationException(message);
        return result.IsAccessDenied ? SceneOutputUnwritableException.ForObjectStore(failure) : failure;
    }

    private static List<StagedFile> EnumerateFiles(string stagingDirectory)
    {
        var files = new List<StagedFile>();
        foreach (var file in new DirectoryInfo(stagingDirectory).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(stagingDirectory, file.FullName).Replace('\\', '/');
            if (!string.Equals(relative, SceneAssetHydration.MarkerFileName, StringComparison.Ordinal))
            {
                files.Add(new StagedFile(relative, file.Length));
            }
        }

        files.Sort((left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        return files;
    }

    private readonly record struct StagedFile(string RelativePath, long Bytes);

    private readonly record struct SentObject(string FileId, long Bytes);

    private sealed class SceneObjectWriter(ICloudFileStorage storage, string prefix)
    {
        private readonly List<SentObject> _sent = [];

        public async Task SendTreeAsync(string stagingDirectory, List<StagedFile> files, CancellationToken cancellationToken)
        {
            foreach (var (relativePath, _) in files)
            {
                // Safe: relativePath comes from EnumerateFiles above, which derives it via
                // Path.GetRelativePath from files found under the staging directory, so it can
                // never be rooted or escape the tree.
                var absolute = Path.Join(stagingDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
                await using var content = new FileStream(
                    absolute, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                await SendAsync(relativePath, content, AssetContentType, cancellationToken).ConfigureAwait(false);
            }

            // Manifest last: only a complete tree yields a manifest, so a hydrating
            // node that reads the manifest is guaranteed every listed object exists.
            var manifestBytes = Encoding.UTF8.GetBytes(string.Join('\n', files.Select(file => file.RelativePath)));
            await using var manifest = new MemoryStream(manifestBytes, writable: false);
            await SendAsync(SceneAssetHydration.ManifestObjectName, manifest, "text/plain", cancellationToken)
                .ConfigureAwait(false);
        }

        // Returns the objects that could not be confirmed as deleted.
        public async Task<SceneUsageTotal> DeleteSentAsync()
        {
            using var timeout = new CancellationTokenSource(RollbackBaseTimeout + (RollbackTimePerObject * _sent.Count));
            var remainingBytes = new ConcurrentBag<long>();
            await Parallel.ForEachAsync(
                _sent,
                new ParallelOptions { MaxDegreeOfParallelism = RollbackParallelism },
                async (sent, _) =>
                {
                    if (!await TryDeleteAsync(sent.FileId, timeout.Token).ConfigureAwait(false))
                    {
                        remainingBytes.Add(sent.Bytes);
                    }
                }).ConfigureAwait(false);
            return new SceneUsageTotal(remainingBytes.Count, remainingBytes.Sum());
        }

        private async Task<bool> TryDeleteAsync(string fileId, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var deleted = await storage.DeleteAsync(fileId, cancellationToken).ConfigureAwait(false)
                    || !await storage.ExistsAsync(fileId, cancellationToken).ConfigureAwait(false);
                var outcome = deleted ? SceneOriginOutcome.Ok : SceneOriginOutcome.Error;
                SceneDeliveryMetrics.RecordOriginRequest(
                    new SceneOriginEvent(SceneOriginKind.ObjectStore, SceneOriginOperation.Delete, outcome));
                return deleted;
            }
            // The upload failure is the error to report; objects left behind are counted as abandoned.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                SceneDeliveryMetrics.RecordOriginRequest(
                    new SceneOriginEvent(SceneOriginKind.ObjectStore, SceneOriginOperation.Delete, SceneOriginOutcome.Error));
                return false;
            }
        }

        private async Task SendAsync(string relativePath, Stream content, string contentType, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var objectKey = SceneAssetHydration.BuildObjectKey(prefix, relativePath);
            var contentLength = content.Length;

            // Recorded before the attempt, because a failed or cancelled write may still have stored the object.
            var sent = new SentObject(objectKey, contentLength);
            _sent.Add(sent);
            var upload = new FileUploadRequest
            {
                Content = content,
                FileName = Path.GetFileName(relativePath),
                ContentType = contentType,
                ObjectKeyOverride = objectKey,
            };
            var result = await UploadObjectAsync(upload, contentLength, cancellationToken).ConfigureAwait(false);
            if (!result.Success)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw UploadFailure(result, $"Failed to upload scene asset '{relativePath}' to the object store.");
            }

            _sent[^1] = sent with { FileId = result.File?.FileId ?? objectKey };
        }

        private async Task<UploadResult> UploadObjectAsync(
            FileUploadRequest upload,
            long contentLength,
            CancellationToken cancellationToken)
        {
            UploadResult result;
            try
            {
                result = await storage.UploadAsync(upload, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SceneDeliveryMetrics.RecordOriginRequest(
                    new SceneOriginEvent(SceneOriginKind.ObjectStore, SceneOriginOperation.Upload, SceneOriginOutcome.Error));
                throw;
            }

            var outcome = result.Success ? SceneOriginOutcome.Ok : SceneOriginOutcome.Error;
            var originEvent = new SceneOriginEvent(SceneOriginKind.ObjectStore, SceneOriginOperation.Upload, outcome);
            SceneDeliveryMetrics.RecordOriginRequest(originEvent);
            if (result.Success)
            {
                SceneDeliveryMetrics.RecordOriginBytes(originEvent, contentLength);
            }

            return result;
        }
    }
}
