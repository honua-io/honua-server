// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class OperationCoverageTests
{
    [ArchitectureTest]
    public void AllRegisteredOperations_HaveIntegrationTests()
    {
        var operations = OperationRegistry.All;
        operations.Should().NotBeEmpty("OperationRegistry must expose registered operations");

        var testedOperations = CollectIntegrationTestOperations();
        testedOperations.Should().NotBeEmpty("integration tests must declare at least one [InterfaceOperation] attribute");

        var missing = operations
            .Where(op => !testedOperations.Contains(FormatKey(op.Protocol, op.Operation)))
            .Select(op => FormatKey(op.Protocol, op.Operation))
            .OrderBy(key => key)
            .ToArray();

        missing.Should().BeEmpty(
            "every registered operation in OperationRegistry must have at least one " +
            "integration test tagged with [InterfaceOperation]. " +
            "Add [InterfaceOperation(protocol, operation)] to an [IntegrationTest] method.");
    }

    private static HashSet<string> CollectIntegrationTestOperations()
    {
        // Server.Tests plus every extracted Honua.Protocols.<X>.Tests assembly:
        // e.g. the Mcp operation tests now live in Honua.Protocols.Mcp.Tests.
        var operations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var method in ArchitectureTestHelpers.IntegrationTestMethods())
        {
            foreach (var attr in method.GetCustomAttributes(typeof(InterfaceOperationAttribute), inherit: true).Cast<InterfaceOperationAttribute>())
            {
                operations.Add(FormatKey(attr.Protocol, attr.Operation));
            }
        }

        return operations;
    }

    private static string FormatKey(string protocol, string operation) =>
        $"{protocol}::{operation}";
}
