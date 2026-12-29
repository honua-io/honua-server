// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Honua.Alerts;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Rasters.Warp;
using Honua.FileStorage;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.FileStorage;

public sealed class CloudFileStorageWave4HardeningTests
{
    [UnitTest]
    public async Task AwsS3FileStorage_PrefixedProtectedFolder_RefusesDirectBatchAndExpiredDeletes()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response
            {
                S3Objects = [new S3Object { Key = "env-prod/protected/secret.tif" }],
                IsTruncated = false
            });
        var storage = CreateS3Storage(s3, "env-prod", ["protected"]);

        (await storage.DeleteAsync("env-prod/protected/secret.tif")).Should().BeFalse();
        (await storage.DeleteBatchAsync("protected")).Should().Be(0);
        (await storage.CleanupExpiredFilesAsync()).Should().Be(0);
        await s3.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default(string), default(string), default);
        await s3.DidNotReceiveWithAnyArgs().GetObjectMetadataAsync(default(string), default(string), default);
    }

    [UnitTest]
    public async Task AwsS3FileStorage_CancelInFlightUpload_ReportsCancelledNotFailed()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var s3 = Substitute.For<IAmazonS3>();
        s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                return new PutObjectResponse();
            });
        var progressStore = new InMemoryUploadProgressStore();
        var storage = new AwsS3FileStorage(
            CreateS3Options(null, []), NullLogger<AwsS3FileStorage>.Instance, progressStore, s3);

        using var content = new MemoryStream(new byte[128]);
        var request = new FileUploadRequest
        {
            UploadId = "upload-cancel-race",
            Content = content,
            FileName = "sample.tif",
            ContentType = "image/tiff",
            SizeBytes = 128
        };

        var uploadTask = storage.UploadAsync(request);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        (await storage.CancelUploadAsync("upload-cancel-race")).Should().BeTrue();

        var act = async () => await uploadTask;
        await act.Should().ThrowAsync<OperationCanceledException>();

        var progress = await progressStore.GetProgressAsync("upload-cancel-race");
        progress.Should().NotBeNull();
        progress!.Status.Should().Be(OperationStatus.Cancelled);
    }

    [UnitTest]
    public void CogWarpedTileEncoder_Signed32UncoveredPixelWithoutNoData_EncodesZeroNotIntMinValue()
    {
        var values = Enumerable.Repeat(5678.0, 16 * 16).ToArray();
        var mask = Enumerable.Repeat((byte)255, 16 * 16).ToArray();
        values[0] = 1234.0;
        mask[0] = 0;

        var block = new RasterBlock
        {
            Width = 16,
            Height = 16,
            Bands = [values],
            Mask = mask,
            SourceSampleType = RasterSampleType.Signed32,
            BandNames = ["band1"],
            NoData = null
        };
        var extent = new RasterExtent { XMin = 0, YMin = 0, XMax = 16, YMax = 16, Srid = 3857 };
        var encoded = CogWarpedTileEncoder.Encode(block, CreateSigned32Metadata(extent), (CogTileOutputFormat.Tiff, extent));

        encoded.Should().NotBeNull();
        var data = encoded!.Value.Data;
        var intMinBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(intMinBytes, int.MinValue);
        data.AsSpan().IndexOf(intMinBytes).Should().Be(-1);
        var coveredBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(coveredBytes, 5678);
        data.AsSpan().IndexOf(coveredBytes).Should().BeGreaterThan(0);
    }

    private static CogMetadata CreateSigned32Metadata(RasterExtent extent)
        => new(
            Width: 16,
            Height: 16,
            BandCount: 1,
            PixelType: "int32",
            Srid: 3857,
            Compression: "NONE",
            TileWidth: 16,
            TileHeight: 16,
            OverviewLevels: [],
            Extent: extent)
        {
            BitsPerSample = 32,
            PlanarConfiguration = 1,
            PhotometricInterpretation = 1
        };

    [UnitTheory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public async Task AwsLambdaGitOpsDeployBackend_PlanAsync_RejectsNonFiniteCanaryWeight(string weight)
    {
        var aliasClient = Substitute.For<IAwsLambdaAliasClient>();
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);
        var spec = new DeployOperationSpec
        {
            Backend = "aws-lambda-gitops",
            Environment = "prod",
            TargetId = "prod-lambda",
            TargetKind = DeployTargetKind.AwsLambda,
            TargetName = "honua-api",
            DesiredRevision = "42",
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["lambda.alias_name"] = "live",
                ["telemetry.connection"] = "prod-prom",
                ["lambda.canary_weight_percentage"] = weight
            }
        };

        var plan = await backend.PlanAsync(spec);

        plan.IsReadyToSubmit.Should().BeFalse();
        plan.BlockingReasons.Should().Contain(reason => reason.Contains("canary weight", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public async Task AwsLambdaGitOpsDeployBackend_StartAsync_TransientErrorAfterMutation_ReturnsReconciling()
    {
        var aliasClient = Substitute.For<IAwsLambdaAliasClient>();
        aliasClient.GetAliasAsync("honua-api", "live", null, null, Arg.Any<CancellationToken>())
            .Returns(new AwsLambdaAliasState { AliasName = "live", FunctionVersion = "41" });
        aliasClient.UpdateAliasAsync(
                "honua-api", "live", "42", null, null, null, Arg.Any<CancellationToken>())
            .Returns<AwsLambdaAliasState>(_ => throw new AmazonClientException("socket timeout"));
        var backend = new AwsLambdaGitOpsDeployBackend(aliasClient, NullLogger<AwsLambdaGitOpsDeployBackend>.Instance);

        var result = await backend.StartAsync(CreateDeployOperation("42", currentRevision: "41"));

        result.Status.Should().Be(WorkflowOperationStatus.Reconciling);
    }

    [UnitTest]
    public void ExecutionLogEntryBounds_PreservesCanonicalKeysAndHandlesNullFields()
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < 40; i++)
        {
            metadata[$"extra.key.{i:D2}"] = i == 0 ? null! : "value";
        }

        metadata["honua.event.v"] = "1";
        metadata["honua.event.status"] = "succeeded";
        var entry = new ExecutionLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            Level = ExecutionLogLevel.Info,
            Message = null!,
            Metadata = metadata
        };

        var json = ExecutionLogEntryBounds.SerializeBounded(entry);

        json.Should().Contain("honua.event.v");
        json.Should().Contain("honua.event.status");
        json.Should().Contain("honua.log.truncated");
    }

    [UnitTest]
    public void LambdaAliasRecycleRequests_ForwardsRevisionId()
    {
        var update = LambdaAliasRecycleRequests.ForceNewRevision("fn-a", "desc", "rev-1");
        var publish = LambdaAliasRecycleRequests.Publish("fn-a", "rev-2");

        update.RevisionId.Should().Be("rev-1");
        publish.RevisionId.Should().Be("rev-2");
    }

    [UnitTest]
    public void AzureEventGridAlertDeliverySink_NonTransientPayloadExceptions_AreNotRetryable()
    {
        AzureEventGridAlertDeliverySink.ClassifyFailure(new JsonException("bad json")).Retryable.Should().BeFalse();
        AzureEventGridAlertDeliverySink.ClassifyFailure(new ArgumentException("bad arg")).Retryable.Should().BeFalse();
        AzureEventGridAlertDeliverySink.ClassifyFailure(new FormatException("bad fmt")).Retryable.Should().BeFalse();
        AzureEventGridAlertDeliverySink.ClassifyFailure(new InvalidOperationException("bad op")).Retryable.Should().BeFalse();
    }

    [UnitTest]
    public async Task ControlPlaneLambdaEventEndpoint_OversizedPayloadAndInvalidBatchMetadata_AreGuarded()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ControlPlaneLambdaConnectionRelease.HandlerSelectorKey] = ControlPlaneLambdaEventEndpoint.BatchEventHandler
            })
            .Build();
        var targets = Substitute.For<IControlPlaneLambdaEventTargets>();
        var services = new ServiceCollection();
        services.AddLogging();
        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', 300 * 1024)));
        context.Response.Body = new MemoryStream();

        var result = await ControlPlaneLambdaEventEndpoint.HandleAsync(
            context, config, targets, NullLogger.Instance);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);

        using var badSource = JsonDocument.Parse("""{"source":123,"detail":{"jobId":"job-1"}}""");
        ControlPlaneLambdaEventEndpoint.ExtractBatchJobId(badSource).Should().BeNull();
        using var hugeId = JsonDocument.Parse($"{{\"detail\":{{\"jobId\":\"{new string('x', 300)}\"}}}}");
        ControlPlaneLambdaEventEndpoint.ExtractBatchJobId(hugeId).Should().BeNull();
    }

    private static AwsS3FileStorage CreateS3Storage(
        IAmazonS3 client,
        string? keyPrefix,
        string[] protectedFolders)
        => new(CreateS3Options(keyPrefix, protectedFolders), NullLogger<AwsS3FileStorage>.Instance, new InMemoryUploadProgressStore(), client);

    private static IOptions<CloudStorageOptions> CreateS3Options(string? keyPrefix, string[] protectedFolders)
    {
        var options = new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AwsS3,
            AwsS3 = new AwsS3Options
            {
                BucketName = "unit-test-bucket",
                Region = "us-east-1",
                KeyPrefix = keyPrefix
            }
        };
        foreach (var folder in protectedFolders)
        {
            options.DeleteProtectedFolders.Add(folder);
        }

        return Options.Create(options);
    }

    private static WorkflowOperationRecord CreateDeployOperation(string desiredRevision, string? currentRevision)
        => new()
        {
            OperationId = "op-1",
            Kind = WorkflowOperationKind.Deploy,
            Status = WorkflowOperationStatus.Submitted,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "Starting",
            Audit = new OperationAuditInfo(),
            Concurrency = new OperationConcurrencyPolicy { PartitionKey = "prod:lambda", RequiresExclusiveLease = true },
            Deploy = new DeployOperationSpec
            {
                Backend = "aws-lambda-gitops",
                Environment = "prod",
                TargetId = "prod-lambda",
                TargetKind = DeployTargetKind.AwsLambda,
                TargetName = "honua-api",
                DesiredRevision = desiredRevision,
                CurrentRevision = currentRevision,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["lambda.alias_name"] = "live" }
            }
        };
}
