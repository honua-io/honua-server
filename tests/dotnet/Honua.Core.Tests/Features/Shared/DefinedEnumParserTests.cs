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
    [InlineData("Running,Queued")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("NoSuchStatus")]
    public void ParseOrNull_ValueThatNamesNoSingleMember_ReturnsNull(string? value)
    {
        Assert.Null(DefinedEnumParser.ParseOrNull<ExecutionJobStatus>(value));
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("succeeded")]
    [InlineData(" Succeeded ")]
    public void ParseOrNull_MemberNameInAnyCase_ReturnsTheMember(string value)
    {
        Assert.Equal(ExecutionJobStatus.Succeeded, DefinedEnumParser.ParseOrNull<ExecutionJobStatus>(value));
    }
}
