// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Geoprocessing.UnitTests.Source.Features.Geoprocessing.Execution;

public sealed class AttributeJoinCollisionTests
{
    [UnitTest]
    public void Project_WithoutPrefixOnCollidingField_PreservesLeftValueForMatchedAndUnmatchedRows()
    {
        var left = new Feature(
            new Point(0, 0),
            new AttributesTable { { "id", 1 }, { "status", "keep-me" } });
        var right = new Feature(
            new Point(0, 0),
            new AttributesTable { { "id", 1 }, { "status", "overwrite" }, { "note", "joined" } });
        var method = typeof(AttributeJoinTransformExecutor)
            .GetMethod("Project", BindingFlags.NonPublic | BindingFlags.Static)!;

        var matched = (Feature)method.Invoke(null, [left, right, new[] { "status", "note" }, string.Empty])!;
        var unmatched = (Feature)method.Invoke(null, [left, null, new[] { "status", "note" }, string.Empty])!;

        matched.Attributes["status"].Should().Be("keep-me");
        matched.Attributes["note"].Should().Be("joined");
        unmatched.Attributes["status"].Should().Be("keep-me");
        unmatched.Attributes["note"].Should().BeNull();
    }
}
