// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.TestKit.Attributes;
using NSubstitute;
using ProgressStatus = Honua.Core.Features.Infrastructure.Domain.OperationStatus;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishJobTests
{
    [UnitTest]
    public async Task Executor_QueuedPublish_PreservesResultAttributionThroughStatusRefreshes()
    {
        var jobs = Substitute.For<ILayerPublishJobs>();
        jobs.SubmitAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<LayerPublishRequest>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(new LayerPublishAdmission(
                LayerPublishAdmissionKind.Queued, null, "abc", 12, "/api/v1/admin/connections/roads/layers/jobs/abc"));
        var request = Operation();
        request = request with
        {
            Parameters = new Dictionary<string, string?>(request.Parameters)
            {
                ["publishResultSourceJobId"] = "source-job", ["publishResultArtifactId"] = "source-artifact",
            },
        };

        var handle = await Executor(jobs).SubmitAsync(request, Policy());

        Assert.Equal(OperationHandleStatus.Queued, handle.Status);
        Assert.Equal("source-job", handle.Result!.Details["publishResultSourceJobId"]);
        jobs.GetAsync("abc", Arg.Any<CancellationToken>()).Returns(new LayerPublishJobProgress
        {
            OperationId = "abc", Status = ProgressStatus.Completed, RowsMaterialized = 12, RowsTotal = 12,
            LayerId = 7, StartedAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow,
        });
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var status = await Executor(jobs).GetStatusAsync(handle);
            Assert.Equal(OperationHandleStatus.Completed, status.Status);
            Assert.Equal("source-job", status.Result!.Details["publishResultSourceJobId"]);
            Assert.Equal("source-artifact", status.Result.Details["publishResultArtifactId"]);
            handle = handle with { Status = status.Status, Result = status.Result };
        }
    }
}
