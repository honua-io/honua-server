// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed class McpArgumentErrorsTests
{
    private const string Prefix = "Tool arguments are not valid";

    [UnitTest]
    public void Describe_WrongTypeAtAField_NamesTheFieldWithoutServerTypes()
    {
        var error = new JsonException(
            "The JSON value could not be converted to System.Int32. Path: $.limit | LineNumber: 0 | BytePositionInLine: 14.",
            "$.limit", 0, 14);

        var message = McpArgumentErrors.Describe(error, Prefix);

        message.Should().Be("Tool arguments are not valid: 'limit' has the wrong type or format.");
        message.Should().NotContain("System.");
    }

    [UnitTest]
    public void Describe_NestedField_KeepsTheArgumentPath()
    {
        var error = new JsonException("The JSON value could not be converted to System.Double.", "$.filters[0].value", 0, 30);

        McpArgumentErrors.Describe(error, Prefix).Should().Be("Tool arguments are not valid: 'filters[0].value' has the wrong type or format.");
    }

    [UnitTest]
    public void Describe_MissingRequiredMembers_NamesEachFieldWithoutTheTargetType()
    {
        var error = new JsonException(
            "JSON deserialization for type 'Honua.Ai.Protocols.Mcp.Models.QueryFeaturesArguments' was missing required properties including: 'serviceId', 'layerId'.");

        var message = McpArgumentErrors.Describe(error, Prefix);

        message.Should().Be("Tool arguments are not valid: 'serviceId', 'layerId' are required.");
        message.Should().NotContain("Honua.");
    }

    [UnitTest]
    public void Describe_UnreadableJsonWithoutAPath_GivesAPlainMessage()
    {
        McpArgumentErrors.Describe(new JsonException("'}' is invalid after a value."), Prefix)
            .Should().Be("Tool arguments are not valid: the JSON could not be read.");
    }
}
