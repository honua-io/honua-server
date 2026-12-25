// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Infrastructure;

public sealed class FailureTextTests
{
    [UnitTest]
    public void Unexpected_DatabaseException_DoesNotNameTheDriver()
        => FailureText.Unexpected("Import failed", new DriverException()).Should().Be("Import failed (DatabaseError).");

    private sealed class DriverException() : DbException("secret");
}
