// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;

namespace Honua.Worker.Gdal.Tests;

public sealed partial class GdalMultidimCoverageExecutorTests
{
    [UnitTest]
    public async Task Execute_TransientHttp503WithUnableToOpen_ReturnsRetryableScanFailed()
    {
        var runner = FakeGdalCommandRunner.Failing(
            1,
            "ERROR 11: HTTP response code: 503 - Service Unavailable\ngdalmdiminfo failed - unable to open '/vsis3/b/k.nc'.");
        var executor = NewExecutor(runner, out _);

        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "AwsS3"),
            ("bucket", "b"),
            ("objectKey", "k.nc"));
        var result = await executor.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorCode.Should().Be(Honua.Core.Features.Raster.Multidimensional.Domain.MultidimensionalCoverageProblemCodes.ScanFailed);
        result.IsRetryable.Should().BeTrue();
    }
}
