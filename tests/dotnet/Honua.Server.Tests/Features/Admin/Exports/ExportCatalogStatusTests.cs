// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Progress;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin.Exports;

public sealed class ExportCatalogStatusTests
{
    [UnitTest]
    public void Status_FirstJobCancelled_IsCancelledWithAReason()
    {
        var job = Job(OperationStatus.Cancelled, errorMessage: null);

        ExportCatalog.Status(current: null, versionIds: [], job).Should().Be(ExportResponse.Cancelled);
        ExportCatalog.Message(job).Should().Be(ExportCatalog.CancelledMessage);
    }

    [UnitTest]
    public void Message_CancelledJobWithRecordedReason_KeepsTheReason()
    {
        ExportCatalog.Message(Job(OperationStatus.Cancelled, "Cancelled by operator.")).Should().Be("Cancelled by operator.");
    }

    [UnitTest]
    public void Status_FirstJobFailed_StaysFailedWithItsMessage()
    {
        var job = Job(OperationStatus.Failed, "Tile operation failed.");

        ExportCatalog.Status(current: null, versionIds: [], job).Should().Be(ExportResponse.Failed);
        ExportCatalog.Message(job).Should().Be("Tile operation failed.");
    }

    [UnitTest]
    public void Status_CancelledJobAfterUnpublish_StaysUnpublished()
    {
        ExportCatalog.Status(current: null, versionIds: ["v1"], Job(OperationStatus.Cancelled, errorMessage: null))
            .Should().Be(ExportResponse.Unpublished);
    }

    private static TileOperationProgress Job(OperationStatus status, string? errorMessage)
        => TileOperationProgress.CreateInitial(
            "job-1", TileCacheExecutionSpecBuilder.ExportOperation, "svc", 0, "WebMercatorQuad") with
        {
            Status = status,
            ErrorMessage = errorMessage
        };
}
