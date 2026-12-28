// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class VolatileOperationSecretStoreTests
{
    private static readonly OperationSecretBinding Binding = new("opi-1", "admin.connection.create", "operator", "tenant-a");

    [UnitTest]
    public void ReadAndConsume_MismatchedReferenceName_ReturnsNullAndPreservesSecret()
    {
        var store = new VolatileOperationSecretStore();
        var reference = store.Store(Binding, "password", "top-secret");
        var wrongName = reference with { Name = "other-secret" };

        store.Read(wrongName, Binding).Should().BeNull();
        store.Consume(wrongName, Binding).Should().BeNull();

        store.Read(reference, Binding).Should().Be("top-secret");
        store.Consume(reference, Binding).Should().Be("top-secret");
        store.Consume(reference, Binding).Should().BeNull();
    }
}
