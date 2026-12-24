// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.FileStorage;
using Honua.Infrastructure.Progress;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Ai.UnitTests;

public sealed class AuditFixPlatform_IoTests : IDisposable
{
    private readonly string _basePath;

    public AuditFixPlatform_IoTests()
    {
        _basePath = Path.Join(Path.GetTempPath(), $"honua-io-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_basePath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_basePath))
            {
                Directory.Delete(_basePath, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [UnitTest]
    public async Task IMP13_LocalFileStorage_RejectsDotMetadataFolderAndOverride()
    {
        var storage = new LocalFileStorage(
            Options.Create(new LocalStorageOptions { BasePath = _basePath }),
            NullLogger<LocalFileStorage>.Instance,
            new StubUploadProgressStore());

        await using var stream1 = new MemoryStream(Encoding.UTF8.GetBytes("{\"fileId\":\"hijack\"}"));
        var folderResult = await storage.UploadAsync(new FileUploadRequest
        {
            Content = stream1,
            FileName = "poison.json",
            ContentType = "application/json",
            Folder = ".metadata"
        });
        folderResult.Success.Should().BeFalse("uploads into reserved .metadata folder must be rejected");

        await using var stream2 = new MemoryStream(Encoding.UTF8.GetBytes("{\"fileId\":\"hijack\"}"));
        var overrideResult = await storage.UploadAsync(new FileUploadRequest
        {
            Content = stream2,
            FileName = "poison.json",
            ContentType = "application/json",
            ObjectKeyOverride = ".metadata/poison.json"
        });
        overrideResult.Success.Should().BeFalse("ObjectKeyOverride targeting reserved .metadata must be rejected");
    }

    [UnitTest]
    public async Task IMP13_LocalFileStorage_DistinctSlashAndUnderscoreKeys_DoNotCollideInMetadataOnReload()
    {
        var options = Options.Create(new LocalStorageOptions { BasePath = _basePath });
        var storage1 = new LocalFileStorage(options, NullLogger<LocalFileStorage>.Instance, new StubUploadProgressStore());

        await using (var s1 = new MemoryStream(Encoding.UTF8.GetBytes("slash-content")))
        {
            var r1 = await storage1.UploadAsync(new FileUploadRequest
            {
                Content = s1,
                FileName = "b.txt",
                ContentType = "text/plain",
                ObjectKeyOverride = "a/b"
            });
            r1.Success.Should().BeTrue();
        }

        await using (var s2 = new MemoryStream(Encoding.UTF8.GetBytes("underscore-content")))
        {
            var r2 = await storage1.UploadAsync(new FileUploadRequest
            {
                Content = s2,
                FileName = "a_b.txt",
                ContentType = "text/plain",
                ObjectKeyOverride = "a_b"
            });
            r2.Success.Should().BeTrue();
        }

        var storage2 = new LocalFileStorage(options, NullLogger<LocalFileStorage>.Instance, new StubUploadProgressStore());
        var metaSlash = await storage2.GetMetadataAsync("a/b");
        var metaUnderscore = await storage2.GetMetadataAsync("a_b");

        metaSlash.Should().NotBeNull();
        metaUnderscore.Should().NotBeNull();
        metaSlash!.FileId.Should().Be("a/b");
        metaUnderscore!.FileId.Should().Be("a_b");
    }

    [UnitTest]
    public async Task IMP13_LocalFileStorage_DeleteRemovesLegacyUnderscoreEncodedMetadataFile()
    {
        var metadataDir = Path.Join(_basePath, ".metadata");
        Directory.CreateDirectory(metadataDir);
        var dataPath = Path.Join(_basePath, "legacy-a-b.bin");
        await File.WriteAllBytesAsync(dataPath, [1, 2, 3]);
        var legacyMetaPath = Path.Join(metadataDir, "legacy_key.json");
        var legacyFile = new CloudFile
        {
            FileId = "legacy/key",
            FileName = "legacy-a-b.bin",
            StoragePath = "legacy-a-b.bin",
            ContentType = "application/octet-stream",
            SizeBytes = 3,
            UploadedAt = DateTimeOffset.UtcNow,
            Provider = CloudStorageProvider.Local,
        };
        await File.WriteAllTextAsync(legacyMetaPath, JsonSerializer.Serialize(legacyFile, FileStorageJsonContext.Default.CloudFile));

        var options = Options.Create(new LocalStorageOptions { BasePath = _basePath });
        var storage = new LocalFileStorage(options, NullLogger<LocalFileStorage>.Instance, new StubUploadProgressStore());
        (await storage.GetMetadataAsync("legacy/key")).Should().NotBeNull();

        (await storage.DeleteAsync("legacy/key")).Should().BeTrue();
        File.Exists(legacyMetaPath).Should().BeFalse("deleting an entry loaded from a legacy metadata path must remove that legacy file");

        var reloaded = new LocalFileStorage(options, NullLogger<LocalFileStorage>.Instance, new StubUploadProgressStore());
        (await reloaded.GetMetadataAsync("legacy/key")).Should().BeNull();
    }

    [UnitTest]
    public async Task IMP09_RIMP02_ExportJobExecutor_WhenUploadReturnsFailure_FailsJobAndDoesNotMarkCompleted()
    {
        var jobId = "imp09-export-job";
        var progressStore = new InMemoryUniversalProgressStore();
        var exportJob = new ExportJob(
            JobId: jobId,
            ServiceName: "svc",
            StorageLayerId: 1,
            LayerName: "roads",
            Format: "csv",
            Query: new FeatureQuery { Limit = 10 },
            Fields: [new ExportField("name", ExportFieldType.String, true)],
            OutputSrid: 4326,
            TotalFeatures: 1,
            GeometryType: ExportGeometryType.Point,
            Submitter: new JobSecurityContext("user-1", null, []))
        {
            ServiceLayerIndex = 0
        };

        var now = DateTimeOffset.UtcNow;
        var record = new ExecutionJobRecord
        {
            OperationId = jobId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = now,
            UpdatedAt = now,
            Audit = new OperationAuditInfo
            {
                RequestedBy = "user-1",
                SubmitterSecurityContext = exportJob.Submitter
            },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Export,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "export:csv:svc:0",
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExportJobService.RequestParameter] = JsonSerializer.Serialize(exportJob with { Submitter = null }, ExportJsonContext.Default.ExportJob)
                }
            }
        };

        var services = new ServiceCollection();
        services.AddSingleton<IStreamingFeatureStore>(new SingleFeatureStreamStore());
        services.AddSingleton<ICloudFileStorage>(new FailingUploadCloudStorage());
        services.AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions()));
        await using var sp = services.BuildServiceProvider();

        var executor = new ExportJobExecutor(
            progressStore,
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ExportJobExecutor>.Instance);

        var result = await executor.ExecuteAsync(record, new StubExportExecutionContext(jobId), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed, "failed cloud upload must fail the export job instead of succeeding");
        var progress = await progressStore.GetProgressAsync<ExportProgress>(jobId);
        progress.Should().NotBeNull();
        progress!.Status.Should().NotBe(OperationStatus.Completed, "failed upload must never mark export Completed");
    }

    private sealed class SingleFeatureStreamStore : IStreamingFeatureStore
    {
        public async IAsyncEnumerable<Feature> StreamFeaturesAsync(
            int layerId,
            FeatureQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.SetItem("name", "Road 1"));
            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<IReadOnlyList<Feature>> StreamFeatureBatchesAsync(
            int layerId,
            FeatureQuery query,
            int batchSize = 1000,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return [Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.SetItem("name", "Road 1"))];
            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<GmlFeature> StreamGmlFeaturesAsync(
            int layerId,
            FeatureQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class FailingUploadCloudStorage : ICloudFileStorage
    {
        public CloudStorageProvider Provider => CloudStorageProvider.Local;
        public string? ObjectKeyPrefix => null;

        public Task<UploadResult> UploadAsync(FileUploadRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(UploadResult.CreateFailure("disk full"));

        public Task<UploadResult> UploadAsync(ByteArrayUploadRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(UploadResult.CreateFailure("disk full"));

        public Task<BatchUploadResult> UploadBatchAsync(BatchUploadRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Stream?> DownloadAsync(string fileId, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);
        public Task<byte[]?> DownloadBytesAsync(string fileId, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
        public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<int> DeleteBatchAsync(string batchId, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<bool> ExistsAsync(string fileId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<CloudFile?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default) => Task.FromResult<CloudFile?>(null);
        public Task<string?> GetPresignedUrlAsync(string fileId, TimeSpan? expiresIn = null, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<(string Url, string FileId)?> GetPresignedUploadUrlAsync(string fileName, string contentType, TimeSpan? expiresIn = null, string? folder = null, CancellationToken cancellationToken = default) => Task.FromResult<(string, string)?>(null);
        public Task<IReadOnlyList<CloudFile>> ListFilesAsync(string? folder = null, int maxResults = 1000, bool includeMetadata = true, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CloudFile>>([]);
        public Task<UploadProgress?> GetUploadProgressAsync(string uploadId, CancellationToken cancellationToken = default) => Task.FromResult<UploadProgress?>(null);
        public Task<bool> CancelUploadAsync(string uploadId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<IReadOnlyList<UploadProgress>> GetActiveUploadsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<UploadProgress>>([]);
        public Task<int> CleanupExpiredFilesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class InMemoryUniversalProgressStore : IUniversalProgressStore
    {
        private readonly Dictionary<string, IOperationProgress> _items = new(StringComparer.Ordinal);

        public Task SetProgressAsync(string operationId, IOperationProgress progress, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _items[operationId] = progress;
            return Task.CompletedTask;
        }

        public Task<ProgressCompareAndSetResult> TrySetProgressAsync(OperationProgressWrite write, OperationStatus expectedStatus, CancellationToken cancellationToken = default)
        {
            _items[write.OperationId] = write.Progress;
            return Task.FromResult(ProgressCompareAndSetResult.Updated);
        }

        public Task<ProgressCompareAndSetResult> TryReplaceProgressAsync(OperationProgressWrite write, IOperationProgress? expectedProgress, CancellationToken cancellationToken = default)
        {
            _items[write.OperationId] = write.Progress;
            return Task.FromResult(ProgressCompareAndSetResult.Updated);
        }

        public Task<TProgress?> GetProgressAsync<TProgress>(string operationId, CancellationToken cancellationToken = default)
            where TProgress : class, IOperationProgress
            => Task.FromResult(_items.TryGetValue(operationId, out var val) ? val as TProgress : null);

        public Task<IOperationProgress?> GetProgressAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_items.TryGetValue(operationId, out var val) ? val : null);

        public Task DeleteProgressAsync(string operationId, CancellationToken cancellationToken = default)
        {
            _items.Remove(operationId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> GetActiveOperationIdsAsync(OperationType? operationType = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(_items.Keys.ToList());

        public Task<IReadOnlyList<TProgress>> GetActiveOperationsAsync<TProgress>(OperationType operationType, CancellationToken cancellationToken = default)
            where TProgress : class, IOperationProgress
            => Task.FromResult<IReadOnlyList<TProgress>>(_items.Values.OfType<TProgress>().ToList());
    }

    private sealed class StubUploadProgressStore : IUploadProgressStore
    {
        public Task SetProgressAsync(string uploadId, UploadProgress progress, TimeSpan? ttl = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> TrySetUnlessEndedAsync(UploadProgress progress, TimeSpan ttl, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<UploadProgress?> GetProgressAsync(string uploadId, CancellationToken cancellationToken = default) => Task.FromResult<UploadProgress?>(null);
        public Task DeleteProgressAsync(string uploadId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetActiveUploadIdsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<UploadProgress>> GetActiveUploadsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<UploadProgress>>([]);
    }

    private sealed class StubExportExecutionContext(string operationId) : IJobExecutionContext
    {
        public string OperationId => operationId;
        public Task ReportProgressAsync(double? percentComplete, string? phase, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
