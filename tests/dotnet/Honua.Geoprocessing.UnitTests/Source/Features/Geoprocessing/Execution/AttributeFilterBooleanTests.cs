// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class AttributeFilterBooleanTests : ManagedExecutorTestBase
{
    [Theory]
    [InlineData("eq", "true", 1L)]
    [InlineData("eq", "false", 2L)]
    [InlineData("neq", "true", 2L)]
    [InlineData("neq", "false", 1L)]
    [Trait("Tier", "Fast")]
    public async Task AttributeFilter_JsonBooleanAttribute_ComparesByBooleanValue(string op, string operand, long expectedId)
    {
        var input = BuildUri(
            Feature(Point(0, 0), ("id", 1), ("active", true)),
            Feature(Point(1, 1), ("id", 2), ("active", false)));

        var (status, uri) = await RunAsync(
            new AttributeFilterTransformExecutor(Options()),
            AttributeFilterTransformExecutor.HandledProcessId,
            ("input", input), ("field", "active"), ("op", op), ("value", operand));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().ContainSingle()
            .Which.Attributes.GetOptionalValue("id").Should().Be(expectedId);
    }
}
