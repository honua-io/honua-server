// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using TestProtocols = Honua.TestKit.Constants.ProtocolNames;

namespace Honua.Server.Tests.Features.Protocols.OData.Services;

[Protocol(TestProtocols.ODataV4)]
public sealed class ODataInvalidQueryExceptionTests
{
    [UnitTest]
    public void IsInvalidQueryException_RejectedArgument_IsTheCallersError()
        => ODataUtilityService.IsInvalidQueryException(new ArgumentException("Unknown field 'x'.")).Should().BeTrue();

    [UnitTheory]
    [InlineData(typeof(ArgumentNullException))]
    [InlineData(typeof(ArgumentOutOfRangeException))]
    public void IsInvalidQueryException_NullOrRangeGuard_IsAServerDefect(Type exceptionType)
        => ODataUtilityService.IsInvalidQueryException((Exception)Activator.CreateInstance(exceptionType)!).Should().BeFalse();
}
