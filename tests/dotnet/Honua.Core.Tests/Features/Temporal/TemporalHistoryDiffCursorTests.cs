// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.Temporal.Domain;
using Honua.Core.Features.Temporal.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Temporal;

public sealed class TemporalHistoryDiffCursorTests
{
    [UnitTest]
    public void CollectDistinctObjectIds_RetainsCreatedAndDeletedFeatureForPaginationCursor()
    {
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<TemporalChangeRecord> rows =
        [
            new(1, 10, TemporalChangeKind.Insert, now, null),
            new(2, 10, TemporalChangeKind.Delete, now, null),
            new(3, 20, TemporalChangeKind.Update, now, null),
            new(4, 30, TemporalChangeKind.Update, now, null),
        ];

        var collect = typeof(TemporalHistoryService)
            .GetMethod("CollectDistinctObjectIds", BindingFlags.NonPublic | BindingFlags.Static)!;
        var collapse = typeof(TemporalHistoryService)
            .GetMethod("CollapseByObjectId", BindingFlags.NonPublic | BindingFlags.Static)!;

        var rawIds = (List<long>)collect.Invoke(null, [rows])!;
        var collapsed = (System.Collections.ICollection)collapse.Invoke(null, [rows])!;

        rawIds.Should().Equal(10L, 20L, 30L);
        collapsed.Count.Should().Be(2);
    }
}
