// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Tiles;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.MapServer;
using Honua.Protocols.GeoServices.MapServer.Tiles;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.Tiles;

[Protocol(TestProtocols.MapServer)]
public sealed class TileExportJobExecutorTests
{
    private static readonly JobSecurityContext DefaultSubmitter = new("user-1", "tenant-a", []);
    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_NoSubmitterSnapshot_FailsBeforeStorageOrGeneration()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var producer = Substitute.For<ITileExportPackageProducer>();
        producer.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        producer.ProduceAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Stream>().WriteAsync(new byte[] { 1, 2, 3 }).AsTask());
        storage.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => UploadResult.CreateSuccess(StoredFile(
                call.Arg<FileUploadRequest>().ObjectKeyOverride!, CreatePlan(), DateTimeOffset.UtcNow.AddHours(2))));
        var executor = CreateExecutor(storage, producer);
        var context = new RecordingContext("export-no-snapshot");

        var result = await executor.ExecuteAsync(JobFor(CreatePlan(), context.OperationId) with { Audit = new OperationAuditInfo() }, context, default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        await storage.DidNotReceiveWithAnyArgs().GetMetadataAsync(default!, default);
        await producer.DidNotReceiveWithAnyArgs().ProduceAsync(default!, default!, default);
    }

    [UnitTheory]
    [InlineData("principal")]
    [InlineData("tenant")]
    [InlineData("claim")]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_DifferentSubmitterSnapshots_UseDistinctArtifactKeys(string changedIdentity)
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var keys = new List<string>();
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => { keys.Add(call.Arg<string>()); return (CloudFile?)null; });
        var executor = CreateExecutor(storage);
        var first = JobFor(CreatePlan(), "export-a") with
        {
            Audit = new OperationAuditInfo { SubmitterSecurityContext = new JobSecurityContext("user-a", "tenant-1", [new JobSecurityClaim("region", "west")]) }
        };
        var second = first with
        {
            OperationId = "export-b",
            Audit = new OperationAuditInfo
            {
                SubmitterSecurityContext = new JobSecurityContext(
                    changedIdentity == "principal" ? "user-b" : "user-a",
                    changedIdentity == "tenant" ? "tenant-2" : "tenant-1",
                    [new JobSecurityClaim("region", changedIdentity == "claim" ? "east" : "west")])
            }
        };

        await executor.ExecuteAsync(first, new RecordingContext(first.OperationId), default);
        await executor.ExecuteAsync(second, new RecordingContext(second.OperationId), default);

        keys.Should().HaveCount(2);
        keys[0].Should().NotBe(keys[1]);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void ArtifactIdentity_DifferentActiveSchemas_ProduceDistinctArtifactKeys()
    {
        var plan = CreatePlan();
        var submitter = new JobSecurityContext("user-a", TenantId: null, []);

        var schemaA = TileExportArtifactIdentity.BuildObjectKey(plan, submitter, activeSchema: "tenant_a");
        var schemaB = TileExportArtifactIdentity.BuildObjectKey(plan, submitter, activeSchema: "tenant_b");
        var defaultSchema = TileExportArtifactIdentity.BuildObjectKey(plan, submitter, activeSchema: null);

        schemaA.Should().NotBe(schemaB);
        schemaA.Should().NotBe(defaultSchema);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public Task ExecuteAsync_InactiveManagedMembership_FailsClosedBeforeProducer()
        => AssertManagedMembershipRejectedAsync(new PrincipalMembership(IsActive: false, Roles: ["analyst"]));

    [UnitTest]
    [Operation(Operations.Export)]
    public Task ExecuteAsync_RemovedManagedRole_FailsClosedBeforeProducer()
        => AssertManagedMembershipRejectedAsync(new PrincipalMembership(IsActive: true, Roles: ["viewer"]));

    private static async Task AssertManagedMembershipRejectedAsync(PrincipalMembership currentMembership)
    {
        var plan = CreatePlan();
        var storage = Substitute.For<ICloudFileStorage>();
        var producer = Substitute.For<ITileExportPackageProducer>();
        producer.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        var membership = Substitute.For<IPrincipalMembershipSource>();
        membership.ResolveMembershipAsync("user-managed", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(currentMembership);
        var fence = Substitute.For<ITileExportSourceFence>();
        fence.SourceKind.Returns(TileExportSourceKind.Map);
        fence.IsAvailableAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var services = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System)
            .AddSingleton(storage).AddSingleton(producer).AddSingleton(fence).AddSingleton(membership)
            .AddSingleton<TileExportJobExecutor>().BuildServiceProvider();
        var job = JobFor(plan, "export-revoked") with
        {
            Audit = new OperationAuditInfo
            {
                SubmitterSecurityContext = new JobSecurityContext("user-managed", "tenant-a",
                [
                    new JobSecurityClaim(JobSecurityContextClaimTypes.ManagedMembershipMarker, JobSecurityContextClaimTypes.ManagedMembershipMarkerValue),
                    new JobSecurityClaim(System.Security.Claims.ClaimTypes.Role, "analyst"),
                ])
            }
        };

        var result = await services.GetRequiredService<TileExportJobExecutor>()
            .ExecuteAsync(job, new RecordingContext(job.OperationId), default);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        await producer.DidNotReceiveWithAnyArgs().ProduceAsync(default!, default!, default);
        await storage.DidNotReceiveWithAnyArgs().GetMetadataAsync(default!, default);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_MapWithReadPolicies_RendersForEachJob()
    {
        var plan = CreatePlan();
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => StoredFile(call.Arg<string>(), plan, DateTimeOffset.UtcNow.AddHours(2)));
        storage.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => UploadResult.CreateSuccess(StoredFile(
                call.Arg<FileUploadRequest>().ObjectKeyOverride!, plan, DateTimeOffset.UtcNow.AddHours(2))));
        var producer = Substitute.For<ITileExportPackageProducer>();
        producer.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        producer.ProduceAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Stream>().WriteAsync(new byte[] { 1 }).AsTask());
        var fence = Substitute.For<ITileExportSourceFence>();
        fence.SourceKind.Returns(TileExportSourceKind.Map);
        fence.IsAvailableAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<CancellationToken>()).Returns(true);
        var policies = Substitute.For<IRlsPolicyStore>();
        policies.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<RlsPolicy>>(
            [new RlsPolicy { Role = "reader", Service = "*", Layer = "*", Attribute = "region", ClaimType = "region" }]));
        var masks = Substitute.For<IFieldMaskPolicyStore>();
        masks.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<FieldMaskPolicy>>([]));
        await using var services = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System)
            .AddSingleton(storage).AddSingleton(producer).AddSingleton(fence)
            .AddSingleton(policies).AddSingleton(masks).AddSingleton<TileExportJobExecutor>()
            .BuildServiceProvider();
        var executor = services.GetRequiredService<TileExportJobExecutor>();

        var first = await executor.ExecuteAsync(JobFor(plan, "export-policy-a"), new RecordingContext("export-policy-a"), default);
        var second = await executor.ExecuteAsync(JobFor(plan, "export-policy-b"), new RecordingContext("export-policy-b"), default);

        first.Status.Should().Be(ExecutionJobStatus.Succeeded);
        second.Status.Should().Be(ExecutionJobStatus.Succeeded);
        await producer.Received(2).ProduceAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>());
        await storage.DidNotReceiveWithAnyArgs().GetMetadataAsync(default!, default);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_MapReadingLiveSourceTable_RendersForEachJob()
    {
        var plan = CreatePlan();
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => StoredFile(call.Arg<string>(), plan, DateTimeOffset.UtcNow.AddHours(2)));
        storage.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => UploadResult.CreateSuccess(StoredFile(
                call.Arg<FileUploadRequest>().ObjectKeyOverride!, plan, DateTimeOffset.UtcNow.AddHours(2))));
        var producer = Substitute.For<ITileExportPackageProducer>();
        producer.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        producer.ProduceAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Stream>().WriteAsync(new byte[] { 1 }).AsTask());
        var fence = Substitute.For<ITileExportSourceFence>();
        fence.SourceKind.Returns(TileExportSourceKind.Map);
        fence.IsAvailableAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<CancellationToken>()).Returns(true);
        fence.ReadsLiveSourceAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<CancellationToken>()).Returns(true);
        var policies = Substitute.For<IRlsPolicyStore>();
        policies.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<RlsPolicy>>([]));
        var masks = Substitute.For<IFieldMaskPolicyStore>();
        masks.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<FieldMaskPolicy>>([]));
        await using var services = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System)
            .AddSingleton(storage).AddSingleton(producer).AddSingleton(fence)
            .AddSingleton(policies).AddSingleton(masks).AddSingleton<TileExportJobExecutor>()
            .BuildServiceProvider();
        var executor = services.GetRequiredService<TileExportJobExecutor>();

        var first = await executor.ExecuteAsync(JobFor(plan, "export-source-a"), new RecordingContext("export-source-a"), default);
        var second = await executor.ExecuteAsync(JobFor(plan, "export-source-b"), new RecordingContext("export-source-b"), default);

        first.Status.Should().Be(ExecutionJobStatus.Succeeded);
        second.Status.Should().Be(ExecutionJobStatus.Succeeded);
        await producer.Received(2).ProduceAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>());
        await storage.DidNotReceiveWithAnyArgs().GetMetadataAsync(default!, default);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void BuildAndTryParse_RoundTripsValidatedPlanWithStableIdentity()
    {
        var plan = CreatePlan();

        var first = TileExportExecutionSpecBuilder.Build(plan);
        var second = TileExportExecutionSpecBuilder.Build(plan);

        first.Kind.Should().Be(ExecutionJobKind.TileExport);
        first.Parameters.Should().Equal(second.Parameters);
        first.Parameters.Should().ContainKey(TileExportJobParameterKeys.ContentIdentity);
        first.Parameters.Values.Should().OnlyContain(static value => value.Length < 1024,
            "execution-job metadata must never embed tile or package bytes");
        TileExportExecutionSpecBuilder.TryParse(first.Parameters, out var parsed, out var error).Should().BeTrue(error);
        parsed.Should().BeEquivalentTo(plan);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void TryParse_InconsistentPlanIdentity_IsRejected()
    {
        var parameters = TileExportExecutionSpecBuilder.Build(CreatePlan()).Parameters
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        parameters[TileExportJobParameterKeys.ZoomLevels] = "0,2,3";

        TileExportExecutionSpecBuilder.TryParse(parameters, out var plan, out var error).Should().BeFalse();

        plan.Should().BeNull();
        error.Should().Contain("identity");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void Build_AdjacentStringBoundaries_ProduceDistinctCanonicalIdentities()
    {
        var first = CreatePlan() with { ResourceId = "ab" };
        var second = CreatePlan() with { ResourceId = "a" };
        second = second with
        {
            Source = ((TileExportMapSourceDescriptor)second.Source) with
            {
                Layers = [new("bc", "default", 1)]
            }
        };

        TileExportArtifactIdentity.Compute(first).Should().NotBe(TileExportArtifactIdentity.Compute(second));
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void Build_ControlCharacterInAnyIdentifier_IsRejected()
    {
        var invalidPlans = new[]
        {
            CreatePlan() with { ResourceId = "world\nbasemap" },
            CreatePlan() with
            {
                Source = ((TileExportMapSourceDescriptor)CreatePlan().Source) with
                {
                    Layers = [new("0\rlayer", "default", 1)]
                }
            },
            CreatePlan() with
            {
                Source = ((TileExportMapSourceDescriptor)CreatePlan().Source) with
                {
                    Layers = [new("0", "default\tstyle", 1)]
                }
            }
        };

        foreach (var plan in invalidPlans)
        {
            FluentActions.Invoking(() => TileExportExecutionSpecBuilder.Build(plan))
                .Should().Throw<ArgumentException>();
        }
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void PackageFormats_AdvertiseOnlyImplementedRuntimeSeams()
    {
        Enum.GetValues<TileExportPackageFormat>().Should().Equal(
            TileExportPackageFormat.Zip,
            TileExportPackageFormat.Tpkx);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void TryParse_UnknownContractKey_IsRejected()
    {
        var parameters = TileExportExecutionSpecBuilder.Build(CreatePlan()).Parameters
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        parameters[TileExportJobParameterKeys.Prefix + "future"] = "ignored-state";

        TileExportExecutionSpecBuilder.TryParse(parameters, out var plan, out var error).Should().BeFalse();

        plan.Should().BeNull();
        error.Should().Contain("exact versioned contract key set");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_UnexpiredMatchingArtifact_ReusesWithoutGeneration()
    {
        var plan = CreatePlan();
        var storage = Substitute.For<ICloudFileStorage>();
        var producer = Substitute.For<ITileExportPackageProducer>();
        producer.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        var key = TileExportArtifactIdentity.BuildObjectKey(plan, DefaultSubmitter);
        storage.GetMetadataAsync(key, Arg.Any<CancellationToken>()).Returns(StoredFile(
            key,
            plan,
            DateTimeOffset.UtcNow.AddHours(2)));
        var context = new RecordingContext("export-reuse");
        var executor = CreateExecutor(storage, producer);

        var result = await executor.ExecuteAsync(JobFor(plan, context.OperationId), context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        context.Artifacts.Should().ContainSingle().Which.Should().Be(key);
        await producer.DidNotReceiveWithAnyArgs().ProduceAsync(default!, default!, default);
        await storage.DidNotReceiveWithAnyArgs().UploadAsync((FileUploadRequest)null!, default);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(3599, true)]
    [InlineData(3600, false)]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_MatchingArtifactRetentionBoundary_RegeneratesOnlyWhenTtlIsShort(
        int remainingSeconds,
        bool shouldRegenerate)
    {
        var now = new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero);
        var plan = CreatePlan() with { RetentionSeconds = 3600 };
        var key = TileExportArtifactIdentity.BuildObjectKey(plan, DefaultSubmitter);
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync(key, Arg.Any<CancellationToken>()).Returns(StoredFile(
            key,
            plan,
            now.AddSeconds(remainingSeconds)));
        storage.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(UploadResult.CreateSuccess(StoredFile(key, plan, now.AddHours(1))));
        var producer = Substitute.For<ITileExportPackageProducer>();
        producer.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        producer.ProduceAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Stream>(1).WriteAsync(new byte[] { 0x01 }).AsTask());
        var context = new RecordingContext("export-retention-boundary");
        var executor = CreateExecutor(storage, new FixedTimeProvider(now), producer);

        var result = await executor.ExecuteAsync(JobFor(plan, context.OperationId), context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        await producer.Received(shouldRegenerate ? 1 : 0).ProduceAsync(
            Arg.Any<TileExportJobPlan>(),
            Arg.Any<Stream>(),
            Arg.Any<CancellationToken>());
        await storage.Received(shouldRegenerate ? 1 : 0)
            .UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_ExpiredArtifact_RegeneratesWithBoundedStorageTtl()
    {
        var plan = CreatePlan() with { RetentionSeconds = 3600 };
        var storage = Substitute.For<ICloudFileStorage>();
        var producer = Substitute.For<ITileExportPackageProducer>();
        producer.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        producer.ProduceAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var stream = call.ArgAt<Stream>(1);
                await stream.WriteAsync(new byte[] { 0x01, 0x02, 0x03 });
            });
        var key = TileExportArtifactIdentity.BuildObjectKey(plan, DefaultSubmitter);
        storage.GetMetadataAsync(key, Arg.Any<CancellationToken>()).Returns(StoredFile(
            key,
            plan,
            DateTimeOffset.UtcNow.AddMinutes(-1)));

        FileUploadRequest? captured = null;
        storage.UploadAsync(Arg.Do<FileUploadRequest>(request => captured = request), Arg.Any<CancellationToken>())
            .Returns(_ => UploadResult.CreateSuccess(StoredFile(key, plan, DateTimeOffset.UtcNow.AddHours(1))));
        var context = new RecordingContext("export-expired");
        var executor = CreateExecutor(storage, producer);

        var result = await executor.ExecuteAsync(JobFor(plan, context.OperationId), context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        captured.Should().NotBeNull();
        captured!.ObjectKeyOverride.Should().Be(key);
        captured.SizeBytes.Should().Be(3);
        captured.TimeToLive.Should().Be(TimeSpan.FromHours(1));
        captured.Metadata[TileExportArtifactIdentity.IdentityMetadataKey].Should()
            .Be(TileExportArtifactIdentity.Compute(plan, DefaultSubmitter));
        context.Artifacts.Should().ContainSingle().Which.Should().Be(key);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_MissingArtifact_GeneratesAndPublishesStableReference()
    {
        var plan = CreatePlan();
        var key = TileExportArtifactIdentity.BuildObjectKey(plan, DefaultSubmitter);
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync(key, Arg.Any<CancellationToken>()).Returns((CloudFile?)null);
        string? scratchViolation = "upload was not called";
        storage.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                scratchViolation = PrivateScratchFileAssertions.OwnerOnlyViolation(call.ArgAt<FileUploadRequest>(0).Content);
                return UploadResult.CreateSuccess(StoredFile(key, plan, DateTimeOffset.UtcNow.AddHours(1)));
            });
        var producer = Substitute.For<ITileExportPackageProducer>();
        producer.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        producer.ProduceAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Stream>(1).WriteAsync(new byte[] { 0x01 }).AsTask());
        var context = new RecordingContext("export-missing");
        var executor = CreateExecutor(storage, producer);

        var result = await executor.ExecuteAsync(JobFor(plan, context.OperationId), context, CancellationToken.None);

        scratchViolation.Should().BeNull();
        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        context.Artifacts.Should().ContainSingle().Which.Should().Be(key);
        await producer.Received(1).ProduceAsync(
            Arg.Is<TileExportJobPlan>(candidate =>
                TileExportArtifactIdentity.Compute(candidate) == TileExportArtifactIdentity.Compute(plan)),
            Arg.Any<Stream>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_ProducerExceedsArtifactLimit_FailsWithoutUpload()
    {
        var plan = CreatePlan() with { MaxArtifactBytes = 8 };
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((CloudFile?)null);
        var producer = Substitute.For<ITileExportPackageProducer>();
        producer.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        producer.ProduceAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var stream = call.ArgAt<Stream>(1);
                await stream.WriteAsync(new byte[9]);
            });
        var executor = CreateExecutor(storage, producer);

        var result = await executor.ExecuteAsync(
            JobFor(plan, "export-too-large"),
            new RecordingContext("export-too-large"),
            CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("artifact limit");
        await storage.DidNotReceiveWithAnyArgs().UploadAsync((FileUploadRequest)null!, default);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_CancelledGeneration_PropagatesWithoutUpload()
    {
        var plan = CreatePlan();
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((CloudFile?)null);
        var producer = Substitute.For<ITileExportPackageProducer>();
        producer.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        producer.ProduceAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromCanceled(call.ArgAt<CancellationToken>(2)));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var executor = CreateExecutor(storage, producer);

        var act = () => executor.ExecuteAsync(
            JobFor(plan, "export-cancel"),
            new RecordingContext("export-cancel"),
            cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await storage.DidNotReceiveWithAnyArgs().UploadAsync((FileUploadRequest)null!, default);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_NoProducer_FailsCleanlyWithoutArtifact()
    {
        var plan = CreatePlan();
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((CloudFile?)null);
        var context = new RecordingContext("export-no-producer");
        var executor = CreateExecutor(storage);

        var result = await executor.ExecuteAsync(JobFor(plan, context.OperationId), context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("producer");
        context.Artifacts.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExecuteAsync_MultipleMatchingProducers_FailsDeterministically()
    {
        var plan = CreatePlan();
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((CloudFile?)null);
        var first = Substitute.For<ITileExportPackageProducer>();
        var second = Substitute.For<ITileExportPackageProducer>();
        first.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        second.CanProduce(Arg.Any<TileExportJobPlan>()).Returns(true);
        var context = new RecordingContext("export-ambiguous-producer");
        var executor = CreateExecutor(storage, first, second);

        var result = await executor.ExecuteAsync(JobFor(plan, context.OperationId), context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("Multiple");
        context.Artifacts.Should().BeEmpty();
        await first.DidNotReceiveWithAnyArgs().ProduceAsync(default!, default!, default);
        await second.DidNotReceiveWithAnyArgs().ProduceAsync(default!, default!, default);
    }

    private static TileExportJobExecutor CreateExecutor(
        ICloudFileStorage storage,
        params ITileExportPackageProducer[] producers)
        => CreateExecutor(storage, TimeProvider.System, producers);

    private static TileExportJobExecutor CreateExecutor(
        ICloudFileStorage storage,
        TimeProvider timeProvider,
        params ITileExportPackageProducer[] producers)
    {
        var fence = Substitute.For<ITileExportSourceFence>();
        fence.SourceKind.Returns(TileExportSourceKind.Map);
        fence.IsAvailableAsync(Arg.Any<TileExportJobPlan>(), Arg.Any<CancellationToken>()).Returns(true);
        var rows = Substitute.For<IRlsPolicyStore>();
        rows.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<RlsPolicy>>([]));
        var masks = Substitute.For<IFieldMaskPolicyStore>();
        masks.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<FieldMaskPolicy>>([]));
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IRlsPolicyStore)).Returns(rows);
        services.GetService(typeof(IFieldMaskPolicyStore)).Returns(masks);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(services);
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(scope);
        return new(storage, producers, [fence], timeProvider, NullLogger<TileExportJobExecutor>.Instance, factory);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task DurableMapExport_WhenServiceMetadataIdDiffersFromName_PassesFenceAndProducerLookup()
    {
        const string serviceName = "Roads";
        const string serviceMetadataId = "svc-publish-Roads";
        var (snapshot, submissionServices) = await CreateRenamedServiceExportServicesAsync(serviceName, serviceMetadataId);
        await using var _ = submissionServices;

        var (plan, buildError) = await InvokeTryBuildDurableMapExportPlanAsync(submissionServices);

        buildError.Should().BeNull();
        plan.Should().NotBeNull();
        plan!.ResourceId.Should().Be(serviceName);

        var spec = TileExportExecutionSpecBuilder.Build(plan);
        TileExportExecutionSpecBuilder.TryParse(spec.Parameters, out var parsed, out var parseError).Should().BeTrue(parseError);
        parsed.Should().NotBeNull();

        var fence = new MapTileExportSourceFence(submissionServices.GetRequiredService<IServiceScopeFactory>());
        (await fence.IsAvailableAsync(parsed!, CancellationToken.None)).Should().BeTrue();

        using var cts = new CancellationTokenSource();
        IMetadataV2GraphProvider cancellingProvider = new CancellingGraphProvider(snapshot, cts);
        await using var producerServices = new ServiceCollection()
            .AddSingleton(cancellingProvider)
            .AddLogging()
            .BuildServiceProvider();
        var producer = new MapTileExportProducer(producerServices.GetRequiredService<IServiceScopeFactory>());
        using var destination = new MemoryStream();

        await FluentActions.Awaiting(() => producer.ProduceAsync(parsed!, destination, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private static async Task<(MetadataV2GraphSnapshot Snapshot, ServiceProvider Services)> CreateRenamedServiceExportServicesAsync(
        string serviceName, string serviceMetadataId)
    {
        var graphProvider = BuildRenamedServiceGraphProvider(serviceName, serviceMetadataId);
        var snapshot = await graphProvider.GetCurrentAsync(CancellationToken.None);

        var routeValidator = Substitute.For<IRouteParameterValidator>();
        routeValidator.ValidateServiceId(Arg.Any<HttpContext>()).Returns(ValidationResult<string>.Success(serviceName));
        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async(serviceName, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(snapshot.Graph.Services[0], snapshot));
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(AccessDecision.Allowed());
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ImmutableArray<string>.Empty));

        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(routeValidator)
            .AddSingleton(resourceValidator)
            .AddSingleton(evaluator)
            .AddSingleton(maskSource)
            .AddSingleton(Options.Create(new LimitsOptions()))
            .AddSingleton(Options.Create(new MapServerDynamicLayersOptions()))
            .AddLogging()
            .BuildServiceProvider();
        return (snapshot, services);
    }

    private static TestMetadataV2GraphProvider BuildRenamedServiceGraphProvider(string serviceName, string serviceMetadataId)
        => new TestMetadataV2GraphBuilder()
            .WithRevision(7)
            .AddResource(
                "res-roads",
                "roads",
                MetadataV2ObjectType.FeatureDataset,
                fields: [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] }],
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    GeometryType = MetadataV2GeometryType.LineString,
                    Bbox = new MetadataV2Bbox { West = -10, South = -10, East = 10, North = 10 },
                })
            .AddStorageBinding("bind-roads", "res-roads", "public.roads", storageLayerId: 7)
            .AddService(serviceMetadataId, serviceName, protocols: [ServiceProtocols.MapServer])
            .AddPublication("pub-roads", serviceMetadataId, "res-roads", layerIndex: 0, storageBindingId: "bind-roads")
            .BuildProvider();

    private sealed class CancellingGraphProvider(MetadataV2GraphSnapshot snapshot, CancellationTokenSource cts)
        : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
        {
            if (revision == snapshot.Revision)
            {
                cts.Cancel();
                return ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
            }

            return ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);
        }
    }

    private static Task<(TileExportJobPlan? Plan, IResult? Error)> InvokeTryBuildDurableMapExportPlanAsync(IServiceProvider services)
    {
        var httpContext = new DefaultHttpContext { RequestServices = services };
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["f"] = "json",
            ["storageFormat"] = "tpkx",
            ["levels"] = "0,1",
            ["exportExtent"] = "-10,-10,10,10",
            ["exportExtentSR"] = "4326",
            ["maxTiles"] = "100",
        };
        var buildMethod = typeof(MapServerEndpoints).GetMethod(
            "TryBuildDurableMapExportPlanAsync",
            BindingFlags.Static | BindingFlags.NonPublic);
        buildMethod.Should().NotBeNull();
        return (Task<(TileExportJobPlan? Plan, IResult? Error)>)buildMethod!
            .Invoke(null, [httpContext, values, CancellationToken.None])!;
    }

    private static TileExportJobPlan CreatePlan()
        => new()
        {
            SourceKind = TileExportSourceKind.Map,
            ResourceId = "world-basemap",
            Source = new TileExportMapSourceDescriptor(
                42,
                [new("0", "default", 1)],
                "provider-revision-9",
                null),
            ZoomLevels = [0, 2],
            West = -180,
            South = -85,
            East = 180,
            North = 85,
            TileImageFormat = "PNG",
            PackageFormat = TileExportPackageFormat.Tpkx,
            MaxTiles = 10_000,
            MaxArtifactBytes = 1024 * 1024,
            RetentionSeconds = 3600
        };

    private static ExecutionJobRecord JobFor(TileExportJobPlan plan, string operationId)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = TileExportExecutionSpecBuilder.Build(plan),
            Audit = new OperationAuditInfo { SubmitterSecurityContext = DefaultSubmitter }
        };
    }

    private static CloudFile StoredFile(string key, TileExportJobPlan plan, DateTimeOffset expiresAt)
        => new()
        {
            FileId = key,
            FileName = Path.GetFileName(key),
            StoragePath = key,
            ContentType = "application/octet-stream",
            SizeBytes = 3,
            UploadedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt,
            Provider = CloudStorageProvider.Local,
            Metadata = ImmutableDictionary<string, string>.Empty.Add(
                TileExportArtifactIdentity.IdentityMetadataKey,
                TileExportArtifactIdentity.Compute(plan, DefaultSubmitter))
        };

    private sealed class RecordingContext(string operationId) : IJobExecutionContext
    {
        public string OperationId { get; } = operationId;
        public List<string> Artifacts { get; } = [];
        public List<(double? Percent, string? Phase)> Progress { get; } = [];

        public Task ReportProgressAsync(
            double? percentComplete,
            string? phase,
            CancellationToken cancellationToken = default)
        {
            Progress.Add((percentComplete, phase));
            return Task.CompletedTask;
        }

        public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default)
        {
            Artifacts.Add(artifactReference);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
