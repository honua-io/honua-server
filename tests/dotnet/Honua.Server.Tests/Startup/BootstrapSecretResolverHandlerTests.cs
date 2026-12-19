// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Startup;

public sealed class BootstrapSecretResolverHandlerTests
{
    [UnitTest]
    public void CreateHandler_DisablesAutoRedirectAndProxy()
    {
        using var handler = BootstrapSecretResolver.CreateHandler();

        handler.AllowAutoRedirect.Should().BeFalse();
        handler.UseProxy.Should().BeFalse();
    }
}
