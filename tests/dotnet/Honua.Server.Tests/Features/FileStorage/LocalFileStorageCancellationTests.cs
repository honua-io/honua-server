// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Pipelines;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.FileStorage;

[Collection("Unit")]
public sealed class LocalFileStorageCancellationTests : IDisposable
{
    private const string UploadId = "shared-upload";
    private static readonly TimeSpan PromptCancellation = TimeSpan.FromSeconds(30);

    private readonly string _basePath = Path.Join(Path.GetTempPath(), $"honua-test-{Guid.NewGuid():N}");
    private readonly InMemoryUploadProgressStore _sharedProgress = new();
    private readonly Pipe _incoming = new();
    private readonly LocalFileStorage _receiving;
    private readonly LocalFileStorage _other;

    public LocalFileStorageCancellationTests()
    {
        _receiving = CreateStorage("receiving");
        _other = CreateStorage("other");
    }

    [UnitTest]
    public async Task CancelUploadAsync_UploadReceivedByAnotherInstance_StopsThatUpload()
    {
        var upload = _receiving.UploadAsync(StalledUpload());

        var accepted = await _other.CancelUploadAsync(UploadId);

        accepted.Should().BeTrue();
        (await _other.GetActiveUploadsAsync()).Should().ContainSingle().Which.UploadId.Should().Be(UploadId);
        var stopped = () => upload.WaitAsync(PromptCancellation);
        await stopped.Should().ThrowAsync<OperationCanceledException>();
        (await _other.GetUploadProgressAsync(UploadId))!.Status.Should().Be(OperationStatus.Cancelled);
    }

    [UnitTest]
    public async Task UploadAsync_EarlierUploadWithTheSameIdWasCancelled_IsNotCancelled()
    {
        var first = _receiving.UploadAsync(StalledUpload());
        (await _other.CancelUploadAsync(UploadId)).Should().BeTrue();
        await ((Func<Task>)(() => first.WaitAsync(PromptCancellation))).Should().ThrowAsync<OperationCanceledException>();

        var second = _receiving.UploadAsync(StalledUpload());
        await Task.Delay(TimeSpan.FromSeconds(5));
        await _incoming.Writer.WriteAsync("content"u8.ToArray());
        await _incoming.Writer.CompleteAsync();

        (await second.WaitAsync(PromptCancellation)).Success.Should().BeTrue();
    }

    [UnitTest]
    public async Task CancelUploadAsync_ProgressReportedAfterTheCancellation_DoesNotRestoreTheUpload()
    {
        var upload = _receiving.UploadAsync(StalledUpload() with { Progress = new Progress<UploadProgress>() });
        await _incoming.Writer.WriteAsync(new byte[256]);
        (await _other.CancelUploadAsync(UploadId)).Should().BeTrue();
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        await _incoming.Writer.WriteAsync(new byte[256]);
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        (await _other.GetUploadProgressAsync(UploadId))!.Status.Should().Be(OperationStatus.Cancelled);
        await ((Func<Task>)(() => upload.WaitAsync(PromptCancellation))).Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    public async Task CancelUploadAsync_FinishedOrUnknownUpload_IsRefused()
    {
        await _incoming.Writer.CompleteAsync();
        (await _receiving.UploadAsync(StalledUpload())).Success.Should().BeTrue();

        (await _other.CancelUploadAsync(UploadId)).Should().BeFalse();
        (await _other.CancelUploadAsync("never-started")).Should().BeFalse();
    }

    public void Dispose()
    {
        if (Directory.Exists(_basePath))
        {
            Directory.Delete(_basePath, recursive: true);
        }
    }

    // The body never ends until a test completes the pipe.
    private FileUploadRequest StalledUpload() => new()
    {
        Content = _incoming.Reader.AsStream(leaveOpen: true),
        FileName = "parcels.gpkg",
        ContentType = "application/octet-stream",
        SizeBytes = 1024,
        UploadId = UploadId,
    };

    private LocalFileStorage CreateStorage(string instance) => new(
        Options.Create(new LocalStorageOptions { BasePath = Path.Join(_basePath, instance), CreateDirectoryIfNotExists = true }),
        NullLogger<LocalFileStorage>.Instance,
        _sharedProgress);
}
