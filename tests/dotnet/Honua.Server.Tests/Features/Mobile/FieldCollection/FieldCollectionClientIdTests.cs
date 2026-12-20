// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Mobile.FieldCollection;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Mobile.FieldCollection;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Features)]
public sealed class FieldCollectionClientIdTests
{
    [UnitTest]
    public void ResolveClientId_WithNulCharacter_ReturnsError()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[FieldCollectionSyncEndpoints.ClientIdHeader] = "device\0evil";

        var resolution = FieldCollectionSyncEndpoints.ResolveClientId(context);

        resolution.Error.Should().NotBeNull();
    }

    [UnitTest]
    public void ResolveClientId_WithControlCharacter_ReturnsError()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[FieldCollectionSyncEndpoints.ClientIdHeader] = "device\r\ninjected";

        var resolution = FieldCollectionSyncEndpoints.ResolveClientId(context);

        resolution.Error.Should().NotBeNull();
    }

    [UnitTest]
    public void ResolveClientId_WithValidHeader_ReturnsTrimmedClientId()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[FieldCollectionSyncEndpoints.ClientIdHeader] = "  field-device-42  ";

        var resolution = FieldCollectionSyncEndpoints.ResolveClientId(context);

        resolution.Error.Should().BeNull();
        resolution.ClientId.Should().Be("field-device-42");
    }
}
