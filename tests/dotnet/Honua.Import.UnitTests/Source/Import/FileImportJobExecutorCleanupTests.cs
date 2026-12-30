// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Core.Features.Import.Reports;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.ObjectStorage;
using Honua.Import.FileImport.Durable;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Import;

public sealed partial class FileImportJobExecutorCleanupTests
{
    private const long SixGiB = 6L * 1024 * 1024 * 1024;

    [UnitTest]
    public async Task ExecuteAsync_CompletedTickBeforeResult_RemainsProcessingUntilReceiptExists()
    {
        var progress = new MemoryProgress();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var importer = new ScriptedImporter(async (_, token) =>
        {
            await release.Task.WaitAsync(token);
            return ImportResult.CreateSuccess("roads", SupportedFileFormat.GeoPackage, 3,
                physicalTableName: "imp_roads", schema: "imports");
        }, sink => sink!.Report(ImportProgress.CreateInitial("tick", "roads", SupportedFileFormat.GeoPackage) with
        {
            Status = ImportStatus.Completed,
            FeaturesProcessed = 3
        }));
        var execution = ExecuteAsync(new(new RecordingStorage(), importer, SixGiB) { Progress = progress });
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (progress.Last is not ImportProgress { FeaturesProcessed: 3 })
            {
                await Task.Delay(10, budget.Token);
            }

            ((ImportProgress)progress.Last).Status.Should().Be(ImportStatus.Processing);
        }
        finally
        {
            release.TrySetResult();
            await execution;
        }

        var receipt = (ImportProgress)progress.Last!;
        receipt.Schema.Should().Be("imports");
        receipt.PhysicalTableName.Should().Be("imp_roads");
    }

    [UnitTest]
    public async Task SuccessfulImport_ReportsItsCommittedTableSoALateCancelCannotOverrideIt()
    {
        var importer = new ScriptedImporter((_, _) => Task.FromResult(ImportResult.CreateSuccess(
            "roads", SupportedFileFormat.GeoPackage, 3, physicalTableName: "imp_roads_123", schema: "imports")));

        var published = new List<string>();
        PublishedReferences.Value = published;

        var result = await ExecuteAsync(new(new RecordingStorage(), importer, SixGiB));

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        result.CompletedWithCommittedEffects.Should().BeTrue();
        published.Should().Contain("honua:import:job-1:committed");
    }

    [UnitTest]
    public async Task SuccessfulImport_PreservesPhysicalTableReceipt()
    {
        var progress = new MemoryProgress();
        var importer = new ScriptedImporter((_, _) => Task.FromResult(ImportResult.CreateSuccess(
            "roads", SupportedFileFormat.GeoPackage, 3, physicalTableName: "imp_roads_123", schema: "imports")));

        var result = await ExecuteAsync(new(new RecordingStorage(), importer, SixGiB) { Progress = progress });

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        var terminal = progress.Last.Should().BeOfType<ImportProgress>().Subject;
        terminal.Status.Should().Be(ImportStatus.Completed);
        terminal.FeaturesProcessed.Should().Be(3);
        var receipt = JsonSerializer.SerializeToElement(terminal, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        receipt.TryGetProperty("schema", out var schema).Should().BeTrue();
        schema.GetString().Should().Be("imports");
        receipt.TryGetProperty("physicalTableName", out var table).Should().BeTrue();
        table.GetString().Should().Be("imp_roads_123");
    }

    [UnitTest]
    public async Task SuccessfulImport_ReceiptReportsSourceAndStoredCoordinateSystem()
    {
        var progress = new MemoryProgress();
        var importer = new ScriptedImporter((_, _) => Task.FromResult(
            ImportResult.CreateSuccess("roads", SupportedFileFormat.GeoPackage, 3, detectedSrid: 2193) with { SourceSrid = 2193, StoredSrid = 4326, Reprojected = true }));

        await ExecuteAsync(new(new RecordingStorage(), importer, SixGiB) { Progress = progress });

        var receipt = JsonSerializer.SerializeToElement(
            progress.Last.Should().BeOfType<ImportProgress>().Subject,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        receipt.GetProperty("detectedSrid").GetInt32().Should().Be(2193);
        receipt.GetProperty("sourceSrid").GetInt32().Should().Be(2193);
        receipt.GetProperty("storedSrid").GetInt32().Should().Be(4326);
        receipt.GetProperty("reprojected").GetBoolean().Should().BeTrue();
    }

    [UnitTest]
    public async Task StagedCopy_IsDeletedAfterSuccess()
    {
        var storage = new RecordingStorage();
        var importer = new ScriptedImporter((_, _) => Task.FromResult(ImportResult.CreateSuccess("roads", SupportedFileFormat.GeoPackage, 1)));

        var result = await ExecuteAsync(new(storage, importer, SixGiB));

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        storage.Upload!.SizeBytes.Should().Be(SixGiB);
        storage.Upload.TimeToLive.Should().Be(ImportObjectStoreMaterializer.StagedCopyLifetime);
        storage.Deletes.Should().ContainSingle()
            .Which.Should().Be(("staged-copy", CancellationToken.None));
        storage.DeletedWhileScopeAlive.Should().BeTrue();
    }

    [UnitTest]
    public async Task StagedCopy_IsDeletedAfterImportFailure()
    {
        var storage = new RecordingStorage();
        var importer = new ScriptedImporter((_, _) =>
            Task.FromResult(ImportResult.CreateFailure("roads", SupportedFileFormat.GeoPackage, "bad file")));

        var result = await ExecuteAsync(new(storage, importer, SixGiB));

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        storage.Deletes.Should().ContainSingle()
            .Which.FileId.Should().Be("staged-copy");
        storage.Deletes[0].Token.Should().Be(CancellationToken.None);
    }

    [UnitTest]
    public async Task StagedCopy_IsDeletedWhenTheImportIsCancelled()
    {
        var storage = new RecordingStorage();
        using var cancelled = new CancellationTokenSource();
        var importer = new ScriptedImporter((_, token) =>
        {
            cancelled.Cancel();
            throw new OperationCanceledException(token);
        });

        var act = () => ExecuteAsync(new(storage, importer, SixGiB) { CancellationToken = cancelled.Token });

        await act.Should().ThrowAsync<OperationCanceledException>();
        storage.Deletes.Should().ContainSingle()
            .Which.Token.Should().Be(CancellationToken.None);
        storage.DeletedWhileScopeAlive.Should().BeTrue();
    }

    [UnitTest]
    public async Task StagedUpload_IsDeletedAfterTheImportFinishes()
    {
        var storage = new RecordingStorage();
        var importer = new ScriptedImporter((_, _) =>
            Task.FromResult(ImportResult.CreateFailure("roads", SupportedFileFormat.GeoPackage, "bad file")));

        await ExecuteAsync(new(storage, importer, 1) { Request = StagedUpload });

        storage.Deletes.Should().ContainSingle().Which.Should().Be(("upload-copy", CancellationToken.None));
    }

    [UnitTest]
    public async Task StagedUpload_IsKeptWhenTheJobIsCancelledSoARetryCanReadIt()
    {
        var storage = new RecordingStorage();
        using var cancelled = new CancellationTokenSource();
        var importer = new ScriptedImporter((_, token) =>
        {
            cancelled.Cancel();
            throw new OperationCanceledException(token);
        });

        var act = () => ExecuteAsync(new(storage, importer, 1) { Request = StagedUpload, CancellationToken = cancelled.Token });

        await act.Should().ThrowAsync<OperationCanceledException>();
        storage.Deletes.Should().BeEmpty();
    }

    [UnitTest]
    public async Task EveryAttempt_SharesTheJobsIdentitySoItsRowsAreAppendedOnce()
    {
        ImportRequest? imported = null;
        var importer = new ScriptedImporter((request, _) =>
        {
            imported = request;
            return Task.FromResult(ImportResult.CreateSuccess("roads", SupportedFileFormat.GeoPackage, 1));
        });

        await ExecuteAsync(new(new RecordingStorage(), importer, 1) { Request = StagedUpload });

        imported!.AppendOnceId.Should().Be("job-1");
    }

    [UnitTest]
    public async Task EveryAttempt_WithCallerAppendOnceId_KeepsCallerIdentityInsteadOfJobId()
    {
        ImportRequest? imported = null;
        var importer = new ScriptedImporter((request, _) =>
        {
            imported = request;
            return Task.FromResult(ImportResult.CreateSuccess("roads", SupportedFileFormat.GeoPackage, 1));
        });

        await ExecuteAsync(new(new RecordingStorage(), importer, 1)
        {
            Request = StagedUpload with { LoadMode = ImportLoadMode.Append, AppendOnceId = "request:same-key" }
        });

        imported!.AppendOnceId.Should().Be("request:same-key");
    }

    [UnitTest]
    public async Task StagedUpload_IsDeletedOnlyAfterTheResultIsRecorded()
    {
        var progress = new MemoryProgress();
        ImportStatus? statusAtDelete = null;
        var storage = new RecordingStorage { OnDelete = () => statusAtDelete = (progress.Last as ImportProgress)?.Status };
        var importer = new ScriptedImporter((_, _) => Task.FromResult(ImportResult.CreateSuccess("roads", SupportedFileFormat.GeoPackage, 1)));

        await ExecuteAsync(new(storage, importer, 1) { Request = StagedUpload, Progress = progress });

        statusAtDelete.Should().Be(ImportStatus.Completed, "a retry can only read the upload while its staged copy exists");
        storage.Deletes.Should().ContainSingle();
    }

    [UnitTest]
    public async Task RetryAfterTheResultWasRecorded_CompletesTheJobWithoutImportingAgain()
    {
        var progress = new MemoryProgress();
        var imports = 0;
        var importer = new ScriptedImporter((_, _) =>
        {
            imports++;
            return Task.FromResult(ImportResult.CreateSuccess(
                "roads", SupportedFileFormat.GeoPackage, 3, physicalTableName: "imp_roads", schema: "imports"));
        });
        await ExecuteAsync(new(new RecordingStorage(), importer, 1) { Request = StagedUpload, Progress = progress });

        var storage = new RecordingStorage();
        var retried = await ExecuteAsync(new(storage, importer, 1) { Request = StagedUpload, Progress = progress });

        imports.Should().Be(1);
        retried.Status.Should().Be(ExecutionJobStatus.Succeeded);
        retried.CompletedWithCommittedEffects.Should().BeTrue();
        ((ImportProgress)progress.Last!).PhysicalTableName.Should().Be("imp_roads");
        storage.Deletes.Should().ContainSingle("the earlier attempt may have stopped before it deleted the staged copy");
    }

    [UnitTest]
    public async Task StagedUpload_IsDeletedWhenTheLicenseExpiresBecauseTheJobIsNotTriedAgain()
    {
        using var expired = new CancellationTokenSource();
        var storage = new RecordingStorage();
        var importer = new ScriptedImporter(async (_, token) =>
        {
            await expired.CancelAsync();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The import token was not cancelled.");
        });

        var result = await ExecuteAsync(new(storage, importer, 1) { Request = StagedUpload, LicensePolicy = new ExpiringLicense(expired.Token) });

        result.IsRetryable.Should().BeFalse();
        storage.Deletes.Should().ContainSingle();
    }

    private static readonly ImportRequest StagedUpload = new()
    {
        CloudFileId = "upload-copy",
        FileName = "roads.gpkg",
        TableName = "roads",
        SourceKind = "cloud-file",
    };

    private sealed record Execution(RecordingStorage Storage, ScriptedImporter Importer, long FileSize)
    {
        public MemoryProgress? Progress { get; init; }

        public CancellationToken CancellationToken { get; init; }

        public ImportRequest? Request { get; init; }

        public ILicenseOperationPolicy? LicensePolicy { get; init; }

        public Exception? ReadFailure { get; init; }

        public RecordingReportStore Reports { get; } = new();
    }

    private sealed class ExpiringLicense(CancellationToken expired) : ILicenseOperationPolicy
    {
        public bool IsBlocked => expired.IsCancellationRequested;

        public bool InGracePeriod => false;

        public DateTimeOffset? GraceDeadline => null;

        public CancellationToken OperationCancellation => expired;
    }

    private static Task<JobExecutionResult> ExecuteAsync(Execution execution)
    {
        var (storage, importer, fileSize) = execution;
        var request = execution.Request ?? new ImportRequest
        {
            ObjectStoreUri = "s3://bucket/layers/roads.gpkg",
            ObjectStoreETag = "\"pin\"",
            ObjectStoreConnectionId = StaticConnectionResolver.Customer.Id.ToString(),
            FileName = "roads.gpkg",
            TableName = "roads",
            SourceKind = "object-store",
        };
        var parameters = FileImportJobParameters.Build(request, fileSize);
        parameters[FileImportJobParameters.Runner] = "in-process";
        var now = DateTimeOffset.UtcNow;
        var job = new ExecutionJobRecord
        {
            OperationId = "job-1",
            Status = ExecutionJobStatus.Running,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "in-process",
                Kind = ExecutionJobKind.FileImport,
                WorkloadName = "file-import",
                Parameters = parameters,
            },
        };
        var scope = new ProbeScope(execution);
        storage.Scope = scope;
        var executor = new FileImportJobExecutor(
            new SingleScopeFactory(scope),
            execution.Progress ?? new MemoryProgress(),
            NullLogger<FileImportJobExecutor>.Instance,
            licensePolicy: execution.LicensePolicy);
        return executor.ExecuteAsync(job, new RecordingContext("job-1"), execution.CancellationToken);
    }

    private sealed class ScriptedImporter(
        Func<ImportRequest, CancellationToken, Task<ImportResult>> run,
        Action<IProgress<ImportProgress>?>? report = null) : IFileImportService
    {
        public ImportLimits Limits { get; } = new();

        public SupportedFileFormat? DetectFormat(string fileName) => null;

        public string[] GetSupportedExtensions() => [];

        public Task<ImportResult> ImportFileAsync(ImportRequest request, CancellationToken cancellationToken = default)
            => run(request, cancellationToken);

        public Task<ImportResult> ImportFileAsync(
            ImportRequest request,
            IProgress<ImportProgress>? progress,
            CancellationToken cancellationToken = default)
        {
            report?.Invoke(progress);
            return run(request, cancellationToken);
        }

        public Task<FilePreview> PreviewFileAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private static readonly AsyncLocal<List<string>?> PublishedReferences = new();

    private sealed class RecordingContext(string operationId) : IJobExecutionContext
    {
        public string OperationId { get; } = operationId;

        public Task ReportProgressAsync(double? percentComplete, string? phase, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default)
        {
            PublishedReferences.Value?.Add(artifactReference);
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryProgress : IUniversalProgressStore
    {
        public IOperationProgress? Last { get; private set; }

        public Task SetProgressAsync(
            string operationId,
            IOperationProgress progress,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default)
        {
            Last = progress;
            return Task.CompletedTask;
        }

        public Task<ProgressCompareAndSetResult> TrySetProgressAsync(OperationProgressWrite write, OperationStatus expectedStatus, CancellationToken cancellationToken = default)
            => Task.FromResult(ProgressCompareAndSetResult.Updated);

        public Task<TProgress?> GetProgressAsync<TProgress>(string operationId, CancellationToken cancellationToken = default)
            where TProgress : class, IOperationProgress
            => Task.FromResult(Last as TProgress);

        public Task<IOperationProgress?> GetProgressAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(Last);

        public Task DeleteProgressAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<string>> GetActiveOperationIdsAsync(
            OperationType? operationType = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<TProgress>> GetActiveOperationsAsync<TProgress>(
            OperationType operationType,
            CancellationToken cancellationToken = default)
            where TProgress : class, IOperationProgress
            => Task.FromResult<IReadOnlyList<TProgress>>([]);
    }

    private sealed class SingleScopeFactory(ProbeScope scope) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => scope;
    }

    private sealed class ProbeScope : IServiceScope, IAsyncDisposable
    {
        private readonly Execution _execution;

        public ProbeScope(Execution execution)
        {
            _execution = execution;
            ServiceProvider = new ProbeProvider(this);
        }

        public bool Disposed { get; private set; }

        public IServiceProvider ServiceProvider { get; }

        public void Dispose() => Disposed = true;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        private sealed class ProbeProvider(ProbeScope scope) : IServiceProvider
        {
            public object? GetService(Type serviceType)
            {
                if (serviceType == typeof(IImportObjectStoreReader))
                {
                    return new BytesReader(scope._execution.ReadFailure);
                }

                if (serviceType == typeof(ICloudFileStorage))
                {
                    return scope._execution.Storage;
                }

                if (serviceType == typeof(IObjectStorageConnectionResolver))
                {
                    return new StaticConnectionResolver(StaticConnectionResolver.Customer);
                }

                if (serviceType == typeof(IFileImportService))
                {
                    return new ReportingFileImportService(
                        scope._execution.Importer, new ImportRecordStores(scope._execution.Reports, Audit: null),
                        NullLogger<ReportingFileImportService>.Instance);
                }

                return null;
            }
        }
    }

    private sealed class BytesReader(Exception? failure) : IImportObjectStoreReader
    {
        public Task<ImportObjectHead> HeadAsync(ImportObjectLocation location, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<Stream> OpenReadAsync(ImportObjectLocation location, string etag, CancellationToken cancellationToken)
            => failure is null ? Task.FromResult<Stream>(new MemoryStream([1, 2, 3, 4], writable: false)) : Task.FromException<Stream>(failure);
    }

    private sealed class RecordingStorage : ICloudFileStorage
    {
        public FileUploadRequest? Upload { get; private set; }

        public List<(string FileId, CancellationToken Token)> Deletes { get; } = [];

        public bool DeletedWhileScopeAlive { get; private set; }

        public ProbeScope? Scope { get; set; }

        public Action? OnDelete { get; init; }

        public CloudStorageProvider Provider => CloudStorageProvider.AwsS3;

        public Task<UploadResult> UploadAsync(FileUploadRequest request, CancellationToken cancellationToken = default)
        {
            Upload = request;
            return Task.FromResult(UploadResult.CreateSuccess(new CloudFile
            {
                FileId = "staged-copy",
                FileName = request.FileName,
                StoragePath = "imports/staged-copy",
                ContentType = request.ContentType,
                SizeBytes = request.SizeBytes ?? 0,
                UploadedAt = DateTimeOffset.UtcNow,
                Provider = CloudStorageProvider.AwsS3,
            }));
        }

        public Task<UploadResult> UploadAsync(ByteArrayUploadRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<UploadProgress?> GetUploadProgressAsync(string uploadId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> CancelUploadAsync(string uploadId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<UploadProgress>> GetActiveUploadsAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Stream?> DownloadAsync(string fileId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<byte[]?> DownloadBytesAsync(string fileId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken = default)
        {
            OnDelete?.Invoke();
            Deletes.Add((fileId, cancellationToken));
            DeletedWhileScopeAlive = Scope is { Disposed: false };
            return Task.FromResult(true);
        }

        public Task<BatchUploadResult> UploadBatchAsync(BatchUploadRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<int> DeleteBatchAsync(string batchId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<CloudFile?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> ExistsAsync(string fileId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<CloudFile>> ListFilesAsync(
            string? folder = null,
            int maxResults = 1000,
            bool includeMetadata = true,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string?> GetPresignedUrlAsync(string fileId, TimeSpan? expiresIn = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<(string Url, string FileId)?> GetPresignedUploadUrlAsync(
            string fileName,
            string contentType,
            TimeSpan? expiresIn = null,
            string? folder = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<int> CleanupExpiredFilesAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
