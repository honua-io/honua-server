// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.SensorThings.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

/// <summary>
/// Regression tests for SensorThings Batch 4 audit fixes (OGC-01).
/// </summary>
[Protocol(TestProtocols.SensorThings)]
public sealed class AuditFixSensorThingsBatch4Tests
{
    [UnitTest]
    public void StaQueryPlan_DuplicateNestedExpand_MergesStructurallyAndEnforcesNodeBudget_OGC01()
    {
        var translator = new StaFilterTranslator(Substitute.For<IFilterExpressionService>());

        // Valid duplicate expansion with distinct nested children merges structurally
        var mergeCtx = new DefaultHttpContext();
        mergeCtx.Request.QueryString = new QueryString(
            "?$expand=Datastreams($expand=Sensor),Datastreams($expand=ObservedProperty)");
        var mergedResult = StaQueryPlan.Create(mergeCtx.Request, StaEntitySchema.For("Things"), translator);
        mergedResult.IsSuccess.Should().BeTrue();
        var ds = mergedResult.Plan!.Expansions.Should().ContainSingle().Subject;
        ds.Navigation.Should().Be("Datastreams");
        ds.NestedPlan!.Expansions.Select(e => e.Navigation)
            .Should().BeEquivalentTo(["Sensor", "ObservedProperty"]);

        // Adversarial duplicate nested $expand payload must be rejected quickly (no O(k^4) re-parse blowup)
        var inner = string.Join(",", Enumerable.Repeat("ObservedProperty", 12));
        var mid = string.Join(",", Enumerable.Repeat($"Datastreams($expand={inner})", 8));
        var attackCtx = new DefaultHttpContext();
        attackCtx.Request.QueryString = new QueryString($"?$expand={mid}");

        var sw = Stopwatch.StartNew();
        var attackResult = StaQueryPlan.Create(attackCtx.Request, StaEntitySchema.For("Things"), translator);
        sw.Stop();

        attackResult.IsSuccess.Should().BeFalse("excessive duplicate $expand nodes must be rejected by the expansion budget");
        attackResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        sw.ElapsedMilliseconds.Should().BeLessThan(2000, "structural merging + node budget must execute in linear time");
    }
}
