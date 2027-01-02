// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class FeatureServerBoundWriterEventsTests
{
    [UnitTheory]
    [InlineData(DatabaseLost.BeforeTheWrite)]
    [InlineData(DatabaseLost.DuringTheWrite)]
    [InlineData(DatabaseLost.DuringTheCommit)]
    public async Task ResolveConflict_WhenTheDatabaseGoesAway_SaysWhetherTheWriteMayBeStored(DatabaseLost lost)
    {
        var fixture = CreateFixtureThatLosesTheDatabase(lost);
        var applier = new FeatureServerReplicaConflictResolutionApplier(
            fixture.Handler,
            Substitute.For<IResourceValidator>(),
            Substitute.For<IFeatureReader>(),
            Substitute.For<IFilterExpressionService>(),
            Microsoft.Extensions.Options.Options.Create(new LimitsOptions()));

        var result = await applier.ApplyAsync(
            new ReplicaConflictResolutionCommand("svc", 0, 42, ReplicaConflictResolutionEffect.DeleteFeature, FeatureStateJson: null));

        fixture.BoundWriter.ApplyCalls.Should().Be(1);
        result.Applied.Should().BeFalse();
        result.CommitOutcomeUnknown.Should().Be(lost == DatabaseLost.DuringTheCommit);
    }

    [UnitTheory]
    [InlineData(DatabaseLost.BeforeTheWrite)]
    [InlineData(DatabaseLost.DuringTheWrite)]
    [InlineData(DatabaseLost.DuringTheCommit)]
    public async Task UploadReplicaEdits_WhenTheDatabaseGoesAway_NamesTheEditsThatMayBeStored(DatabaseLost lost)
    {
        var fixture = CreateFixtureThatLosesTheDatabase(lost);
        var applier = new FeatureServerReplicaEditApplier(fixture.Handler, new EditLimits());

        var result = await applier.ApplyAsync(new ReplicaLayerEditBatch
        {
            ServiceId = "svc",
            PublicLayerId = 0,
            Edits = [new ReplicaUploadEdit(FeatureEditOperationKind.Delete, 42, Payload: null)],
            RollbackOnFailure = true,
        });

        fixture.BoundWriter.ApplyCalls.Should().Be(1);
        result.Failed.Should().BeTrue();
        applier.StoppedByUnavailableDatabase.Should().BeTrue();
        result.IndeterminateEditIndexes.Should().Equal(lost == DatabaseLost.DuringTheCommit ? [0] : Array.Empty<int>());
    }

    private static ApplyEditsFixture CreateFixtureThatLosesTheDatabase(DatabaseLost lost)
        => lost == DatabaseLost.BeforeTheWrite
            ? CreateApplyEditsFixture(boundFailure: new ServiceUnavailableException("Database connection failed."))
            : CreateApplyEditsFixture(FeatureEditResult.Success(0, 0, 0, deleteResults:
            [
                EditOperationResult.Failure("The database went away.", EditOperationResult.DatabaseUnavailableErrorCode, 42)
                    with { IsCommitOutcomeUnknown = lost == DatabaseLost.DuringTheCommit },
            ]));

    public enum DatabaseLost
    {
        BeforeTheWrite,
        DuringTheWrite,
        DuringTheCommit,
    }
}
