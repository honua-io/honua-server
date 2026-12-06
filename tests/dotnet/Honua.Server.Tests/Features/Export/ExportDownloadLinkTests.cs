// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Progress;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using NSubstitute;

namespace Honua.Server.Tests.Features.Export;

[Protocol(TestProtocols.TestQuality)]
public sealed class ExportDownloadLinkTests
{
    [UnitTest]
    [Operation(Operations.Export)]
    public async Task SignAsync_CompletedExport_SignsAFreshShortLivedLinkOnEveryRead()
    {
        var progressStore = new ComparingInMemoryProgressStore();
        var completed = ExportProgress.CreateInitial("job-1", "csv", "parcels", 0, 2) with
        {
            Status = OperationStatus.Completed,
            ArtifactFileId = "exports/parcels.csv",
            CompletedAt = DateTimeOffset.UtcNow
        };
        await progressStore.SetProgressAsync("job-1", completed);
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetPresignedUrlAsync("exports/parcels.csv", Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns("https://signed.example/first", "https://signed.example/second");
        var reader = new ExecutionJobProgressReader(progressStore, jobStore: null);

        var first = await ProgressDownloadLinks.SignAsync(
            new ProgressLinkSigner(storage, TimeSpan.FromDays(7)), (await reader.ReadAsync("job-1", CancellationToken.None))!, CancellationToken.None);
        var second = await ProgressDownloadLinks.SignAsync(
            new ProgressLinkSigner(storage, TimeSpan.FromDays(7)), (await reader.ReadAsync("job-1", CancellationToken.None))!, CancellationToken.None);

        ((ExportProgress)first).DownloadUrl.Should().Be("https://signed.example/first");
        ((ExportProgress)second).DownloadUrl.Should().Be("https://signed.example/second");
        await storage.Received(2).GetPresignedUrlAsync(
            "exports/parcels.csv",
            Arg.Is<TimeSpan?>(lifetime => lifetime <= TimeSpan.FromHours(1)),
            Arg.Any<CancellationToken>());
        (await progressStore.GetProgressAsync<ExportProgress>("job-1"))!.DownloadUrl
            .Should().BeNull("the stored progress never holds a presigned link");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task SignAsync_RunningExport_IssuesNoLink()
    {
        var running = ExportProgress.CreateInitial("job-2", "csv", "parcels", 0, 2) with
        {
            Status = OperationStatus.Processing,
            ArtifactFileId = "exports/parcels.csv"
        };
        var storage = Substitute.For<ICloudFileStorage>();

        var progress = await ProgressDownloadLinks.SignAsync(new ProgressLinkSigner(storage, TimeSpan.FromDays(7)), running, CancellationToken.None);

        progress.DownloadUrl.Should().BeNull();
        await storage.DidNotReceiveWithAnyArgs().GetPresignedUrlAsync(default!, default, default);
    }
}
