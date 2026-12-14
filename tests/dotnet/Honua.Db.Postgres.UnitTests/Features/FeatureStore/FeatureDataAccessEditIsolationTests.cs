// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureDataAccessEditIsolationTests
{
    private static readonly Feature Row = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "x"));

    [Fact]
    public void SelectEditIsolationLevel_SingleOrderedUpdate_ReadsTheLatestCommittedRow()
    {
        var batch = FeatureEditBatch.Create(operations: [FeatureEditOperation.Update(Row)], rollbackOnFailure: true);

        FeatureDataAccess.SelectEditIsolationLevel(batch).Should().Be(IsolationLevel.ReadCommitted);
    }

    [Fact]
    public void SelectEditIsolationLevel_SingleUnorderedUpdate_ReadsTheLatestCommittedRow()
    {
        var batch = FeatureEditBatch.Create(updates: [Row], rollbackOnFailure: true);

        FeatureDataAccess.SelectEditIsolationLevel(batch).Should().Be(IsolationLevel.ReadCommitted);
    }

    [Fact]
    public void SelectEditIsolationLevel_SeveralOrderedOperations_KeepOneSnapshot()
    {
        var batch = FeatureEditBatch.Create(
            operations: [FeatureEditOperation.Update(Row), FeatureEditOperation.Delete(2)],
            rollbackOnFailure: true);

        FeatureDataAccess.SelectEditIsolationLevel(batch).Should().Be(IsolationLevel.RepeatableRead);
    }
}
