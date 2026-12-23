// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Honua.Server.Tests.Features.Forms;

// Submissions whose outcome depends on the row already stored in the target layer.
public sealed partial class FormSubmissionServiceTests
{
    private const long StoredFeatureId = 101;

    private static readonly FeatureEditResult UpdateLostToConcurrentWrite = FeatureEditResult.Rollback(
        updateResults: ImmutableArray.Create(EditOperationResult.PreconditionFailed(StoredFeatureId)));

    [UnitTest]
    public async Task SubmitAsync_UpdateLosesARaceOnce_IsCheckedAndWrittenAgainOnTheNewRow()
    {
        var hooks = new RecordingStoredRowHooks();
        using var requestServices = CreateRequestServices(hooks);
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Update]);
        var batches = new List<FeatureEditBatch>();
        FakeFeatureWriter writer = null!;
        writer = new FakeFeatureWriter
        {
            ResultsBeforeFinal = new([UpdateLostToConcurrentWrite]),
            Result = FeatureEditResult.Success(0, 1, 0),
            OnApplyEdits = () => batches.Add(writer.LastBatch!.Value),
        };
        var reader = ReaderHoldingTheStoredRow();
        reader.QueryAsync(TargetLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(StoredRow("first-writer"), StoredRow("second-writer"));
        var service = CreateService(store, writer, new() { FeatureReader = reader });
        var submission = CreateSubmission("race-once", FormSubmissionOperations.Update, targetFeatureId: StoredFeatureId);

        var response = await SubmitAsync(service, store, CreateContext(submission, requestServices));

        response.Status.Should().Be("accepted");
        batches.Should().HaveCount(2);
        batches.Select(static batch => batch.Preconditions.Single().ExpectedStateToken).Should().OnlyHaveUniqueItems();
        hooks.BeforeCalls.Should().Be(2);
        hooks.AfterBatches.Should().ContainSingle()
            .Which.Preconditions.Single().ExpectedStateToken.Should().Be(batches[1].Preconditions.Single().ExpectedStateToken);
        store.CompletedResponse!.Status.Should().Be("accepted");
        store.DeleteCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SubmitAsync_TargetDeletedDuringARace_IsRejectedAsNotFound()
    {
        using var requestServices = CreateRequestServices(new RecordingStoredRowHooks());
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Update]);
        var writer = new FakeFeatureWriter { Result = UpdateLostToConcurrentWrite };
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(TargetLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(StoredRow("first-writer"), QueryResult<Feature>.Create(0, []));
        // The row is there when each attempt starts and gone when the second one reads it for the edit gate.
        var stored = Feature.Create(StoredFeatureId, null, ImmutableDictionary<string, object?>.Empty);
        reader.GetAsync(TargetLayerId, StoredFeatureId, Arg.Any<CancellationToken>()).Returns(stored, stored, (Feature?)null);
        var service = CreateService(store, writer, new() { FeatureReader = reader });
        var submission = CreateSubmission("race-deleted", FormSubmissionOperations.Update, targetFeatureId: StoredFeatureId);

        var response = await SubmitAsync(service, store, CreateContext(submission, requestServices));

        response.Status.Should().Be("rejected");
        response.ValidationIssues.Should().ContainSingle(issue => issue.Code == "targetFeatureNotFound");
        writer.ApplyEditsCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task SubmitAsync_RecheckAfterALostRaceThrows_ReleasesTheClaimForAResend()
    {
        using var requestServices = CreateRequestServices(new RecordingStoredRowHooks());
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Update]);
        var writer = new FakeFeatureWriter { Result = UpdateLostToConcurrentWrite };
        var reader = ReaderHoldingTheStoredRow();
        reader.QueryAsync(TargetLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => StoredRow("first-writer"), _ => throw new IOException("Read failed."));
        var service = CreateService(store, writer, new() { FeatureReader = reader });
        var submission = CreateSubmission("race-recheck-fails", FormSubmissionOperations.Update, targetFeatureId: StoredFeatureId);

        var response = await SubmitAsync(service, store, CreateContext(submission, requestServices));

        response.Retry!.Retryable.Should().BeTrue();
        store.DeleteCalls.Should().Be(1);
        store.CompleteCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SubmitAsync_DeleteLosesARace_ReleasesTheClaimForAResend()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Delete]);
        var writer = new FakeFeatureWriter
        {
            Result = FeatureEditResult.Rollback(
                deleteResults: ImmutableArray.Create(EditOperationResult.PreconditionFailed(StoredFeatureId))),
        };
        var service = CreateService(store, writer);
        var submission = CreateSubmission("delete-race", FormSubmissionOperations.Delete, targetFeatureId: StoredFeatureId);

        var response = await SubmitAsync(service, store, CreateContext(submission, requestServices));

        response.Status.Should().Be("failed");
        response.Retry!.Retryable.Should().BeTrue();
        writer.ApplyEditsCalls.Should().Be(1);
        store.DeleteCalls.Should().Be(1);
        store.CompleteCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SubmitAsync_NonOwnerUpdateBreakingTheStoredSubtypeDomain_IsDeniedWithoutNamingTheSubtype()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Update]);
        var writer = new FakeFeatureWriter();
        var service = CreateService(store, writer, new()
        {
            FeatureReader = ReaderWithOwner("another-user"),
            OwnerPolicy = EnabledOwnerPolicy,
            Subtypes = SubtypeRestrictingNameFor("another-user"),
        });
        var submission = CreateSubmission("other-subtype", FormSubmissionOperations.Update, targetFeatureId: StoredFeatureId);
        var context = CreateContext(submission, requestServices);

        var response = await SubmitAsync(service, store, context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        response.ValidationIssues.Should().ContainSingle(issue => issue.Code == "ownerEditDenied")
            .Which.Message.Should().NotContain("Restricted");
        writer.ApplyEditsCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SubmitAsync_OwnerUpdateBreakingTheStoredSubtypeDomain_ReportsTheFieldRule()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Update]);
        var service = CreateService(store, new FakeFeatureWriter(), new()
        {
            FeatureReader = ReaderWithOwner("field-user"),
            OwnerPolicy = EnabledOwnerPolicy,
            Subtypes = SubtypeRestrictingNameFor("field-user"),
        });
        var submission = CreateSubmission("own-subtype", FormSubmissionOperations.Update, targetFeatureId: StoredFeatureId);
        var context = CreateContext(submission, requestServices);

        var response = await SubmitAsync(service, store, context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        response.ValidationIssues.Should().ContainSingle(issue => issue.Code == "targetFieldRuleViolated")
            .Which.Message.Should().Contain("Restricted");
    }

    [UnitTest]
    public async Task SubmitAsync_UpdateToAMissingFeatureWithoutAnOwnerPolicy_IsRejectedAsNotFound()
    {
        using var requestServices = CreateRequestServices(new RecordingStoredRowHooks());
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Update]);
        var writer = new FakeFeatureWriter();
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(TargetLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(0, []));
        var service = CreateService(store, writer, new() { FeatureReader = reader });
        var submission = CreateSubmission("missing-target", FormSubmissionOperations.Update, targetFeatureId: StoredFeatureId);
        var context = CreateContext(submission, requestServices);

        var response = await SubmitAsync(service, store, context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        response.ValidationIssues.Should().ContainSingle(issue => issue.Code == "targetFeatureNotFound");
        writer.ApplyEditsCalls.Should().Be(0);
    }

    private static QueryResult<Feature> StoredRow(string owner)
        => QueryResult<Feature>.Create(1,
            [Feature.Create(StoredFeatureId, null, ImmutableDictionary<string, object?>.Empty.Add("owner", owner))]);

    private static MetadataV2Subtypes SubtypeRestrictingNameFor(string owner) => new()
    {
        SubtypeField = "owner",
        Subtypes =
        [
            new MetadataV2Subtype
            {
                Code = JsonSerializer.SerializeToElement(owner),
                Name = "Restricted",
                FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>(StringComparer.OrdinalIgnoreCase)
                {
                    ["name"] = new()
                    {
                        Domain = new MetadataV2FieldDomain
                        {
                            Type = "codedValue",
                            CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement("A"), Name = "A" }],
                        },
                    },
                },
            },
        ],
    };

    private sealed class RecordingStoredRowHooks : IFeatureEditHooks
    {
        public int BeforeCalls { get; private set; }

        public List<FeatureEditBatch> AfterBatches { get; } = [];

        public bool HasHooks => true;

        public Task<IReadOnlyList<FeatureEditHookRejection>> RunBeforeAsync(
            FeatureEditHookScope scope, FeatureEditBatch batch, CancellationToken cancellationToken)
        {
            BeforeCalls++;
            return Task.FromResult<IReadOnlyList<FeatureEditHookRejection>>([]);
        }

        public Task RunAfterAsync(FeatureEditHookScope scope, FeatureEditOutcome outcome, CancellationToken cancellationToken)
        {
            AfterBatches.Add(outcome.Batch);
            return Task.CompletedTask;
        }
    }
}
