// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed partial class ReplicaSyncClientEditAttributionTests
{
    [UnitTest]
    public async Task ApplyUpload_UnresolvedCustomPublicId_DoesNotAliasUnrelatedRowWithSameStorageId()
    {
        const long unresolvedPublicId = 42;
        const long unrelatedDurablePublicId = 9001;
        var unrelatedChange = ServerChange(objectId: unresolvedPublicId) with
        {
            Operation = FeatureChangeOperation.Delete,
            PublicObjectId = unrelatedDurablePublicId,
        };
        var tracker = new RecordingChangeTracker(unrelatedChange);
        var repository = new RecordingConflictRepository();
        var service = new ReplicaSyncService(tracker, repository, NullLogger<ReplicaSyncService>.Instance);

        var report = await service.ApplyUploadAsync(
            CreateRequest(
                ImmutableArray.Create(
                    new ReplicaUploadEdit(FeatureEditOperationKind.Update, ObjectId: unresolvedPublicId, Payload: null))),
            new PartialFailureEditApplier(committedEditIndexes: [0], failed: false),
            serverStateCapturer: new TokenCapturer(absentObjectIds: unresolvedPublicId));

        report.Conflicts.Should().BeEmpty(
            "an unrelated row whose storage Feature.Id matches an absent custom public id must not alias onto it");
        repository.Upserts.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ApplyUpload_FailedAndIndeterminateSiblingsOnSameObject_MarksFailedSiblingIndeterminate()
    {
        var tracker = new RecordingChangeTracker(ServerChange(objectId: 42));
        var repository = new RecordingConflictRepository();
        var service = new ReplicaSyncService(tracker, repository, NullLogger<ReplicaSyncService>.Instance);

        var applier = new PartialFailureEditApplier(
            committedEditIndexes: [],
            failed: true,
            indeterminateEditIndexes: [0]);

        await service.ApplyUploadAsync(
            CreateRequest(
                ImmutableArray.Create(
                    new ReplicaUploadEdit(FeatureEditOperationKind.Update, ObjectId: 42, Payload: null),
                    new ReplicaUploadEdit(FeatureEditOperationKind.Delete, ObjectId: 42, Payload: null))),
            applier);

        repository.DetectionUpdates.Should().HaveCount(2);
        repository.DetectionUpdates.Should().OnlyContain(
            u => u.ClientEditOutcomeUnknown == true && u.ClientEditApplied != true && u.ClientEditSuperseded != true,
            "when no sibling committed but one sibling has an unknown outcome, the failed sibling must not stay false/false/false");
    }
}
