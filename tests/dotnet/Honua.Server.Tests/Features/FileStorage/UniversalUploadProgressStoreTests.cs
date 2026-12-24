// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using NSubstitute;

namespace Honua.Server.Tests.Features.FileStorage;

[Collection("Unit")]
public sealed class UniversalUploadProgressStoreTests
{
    private const string UploadId = "shared-upload";
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(1);

    private readonly ComparingInMemoryProgressStore _shared = new();
    private readonly UniversalUploadProgressStore _store;

    public UniversalUploadProgressStoreTests() => _store = new UniversalUploadProgressStore(_shared);

    [UnitTheory]
    [InlineData(OperationStatus.Queued)]
    [InlineData(OperationStatus.Processing)]
    public async Task TrySetUnlessEndedAsync_UnfinishedUpload_StoresTheProgress(OperationStatus stored)
    {
        await _store.SetProgressAsync(UploadId, Progress(stored));

        (await _store.TrySetUnlessEndedAsync(Progress(OperationStatus.Cancelled), Ttl)).Should().BeTrue();

        (await _store.GetProgressAsync(UploadId))!.Status.Should().Be(OperationStatus.Cancelled);
    }

    [UnitTheory]
    [InlineData(OperationStatus.Completed)]
    [InlineData(OperationStatus.Failed)]
    [InlineData(OperationStatus.Cancelled)]
    public async Task TrySetUnlessEndedAsync_EndedUpload_KeepsTheStoredProgress(OperationStatus stored)
    {
        await _store.SetProgressAsync(UploadId, Progress(stored));

        (await _store.TrySetUnlessEndedAsync(Progress(OperationStatus.Processing), Ttl)).Should().BeFalse();

        (await _store.GetProgressAsync(UploadId))!.Status.Should().Be(stored);
    }

    [UnitTest]
    public async Task TrySetUnlessEndedAsync_ExpiredProgress_StoresTheProgress()
    {
        (await _store.TrySetUnlessEndedAsync(Progress(OperationStatus.Processing), Ttl)).Should().BeTrue();

        (await _store.GetProgressAsync(UploadId))!.Status.Should().Be(OperationStatus.Processing);
    }

    [UnitTest]
    public async Task TrySetUnlessEndedAsync_UploadStartsBetweenAttempts_StoresTheProgress()
    {
        var shared = Substitute.For<IUniversalProgressStore>();
        shared.TrySetProgressAsync(Arg.Any<OperationProgressWrite>(), Arg.Any<OperationStatus>(), Arg.Any<CancellationToken>())
            .Returns(
                ProgressCompareAndSetResult.StatusMismatch(Progress(OperationStatus.Queued)),
                ProgressCompareAndSetResult.StatusMismatch(Progress(OperationStatus.Processing)),
                ProgressCompareAndSetResult.Updated);

        var stored = await new UniversalUploadProgressStore(shared)
            .TrySetUnlessEndedAsync(Progress(OperationStatus.Cancelled), Ttl);

        stored.Should().BeTrue();
    }

    private static UploadProgress Progress(OperationStatus status)
        => new() { UploadId = UploadId, FileName = "parcels.gpkg", Status = status };
}
