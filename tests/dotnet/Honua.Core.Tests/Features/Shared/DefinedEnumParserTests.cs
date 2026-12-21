// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Shared.Services;

namespace Honua.Core.Tests.Features.Shared;

public sealed class DefinedEnumParserTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("999")]
    [InlineData("-1")]
    [InlineData("+2")]
    [InlineData("Succeeded,Failed")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("NoSuchStatus")]
    public void TryParse_ValueThatNamesNoSingleMember_ReturnsFalse(string? value)
    {
        Assert.False(DefinedEnumParser.TryParse<ExecutionJobStatus>(value, out _));
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("succeeded")]
    [InlineData(" Succeeded ")]
    public void TryParse_MemberNameInAnyCase_ReturnsTheMember(string value)
    {
        Assert.True(DefinedEnumParser.TryParse<ExecutionJobStatus>(value, out var parsed));
        Assert.Equal(ExecutionJobStatus.Succeeded, parsed);
    }
}
