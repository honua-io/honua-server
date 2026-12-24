// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpWorkflowViewTests
{
    [GeneratedRegex("etag|if-match|version|revision|generation", RegexOptions.IgnoreCase)]
    private static partial Regex ConcurrencyTokenName();

    [GeneratedRegex("Source: (honua_[a-z0-9_]+)")]
    private static partial Regex NamedSourceTool();

    [UnitTest]
    public async Task PublishedTools_RequiredConcurrencyToken_NamesAPublishedReadThatReturnsIt()
    {
        await using var provider = BuildLiveProvider();
        var surface = BuildFullSurface(provider.GetServices<IMcpToolSource>().ToArray());
        var tools = (await surface.GetAllToolsAsync()).OfType<PublishedOperationTool>()
            .Select(static tool => tool.Describe()).ToDictionary(static tool => tool.Name, StringComparer.Ordinal);
        var descriptors = await DescriptorsByToolNameAsync(provider);

        var tokens = tools.Values.SelectMany(RequiredConcurrencyTokens).ToArray();

        tokens.Select(static token => token.Tool).Should().Contain(
            ["honua_admin_metadata_layer_discovery_set", "honua_admin_metadata_service_discovery_set"]);
        tokens.Where(token => !NamesAPublishedReadThatReturnsIt(token)).Should().BeEmpty(
            "an agent can fill a required concurrency token only from a published read-only tool that the description names");

        bool NamesAPublishedReadThatReturnsIt((string Tool, string Parameter, string Description) token)
        {
            var source = NamedSourceTool().Match(token.Description).Groups[1].Value;
            return tools.TryGetValue(source, out var read)
                && read.Annotations?.ReadOnlyHint == true
                && descriptors[source].OutputSchema.Any(output => Returns(output.Name, output.Schema, ReturnedName(token.Parameter)));
        }
    }

    private static string ReturnedName(string parameter) => parameter switch
    {
        "If-Match" => "etag",
        "expectedRevisionId" => "revisionId",
        _ => parameter,
    };

    private static bool Returns(string name, WorkflowSchemaDefinition? schema, string expected) =>
        name == expected
        || (schema is not null
            && (schema.Properties.Any(property => Returns(property.Key, property.Value, expected))
                || Returns(string.Empty, schema.Items, expected)));

    private static IEnumerable<(string Tool, string Parameter, string Description)> RequiredConcurrencyTokens(
        Honua.Ai.Protocols.Mcp.Models.McpToolDescriptor tool)
    {
        if (!tool.InputSchema.TryGetProperty("required", out var required))
        {
            return [];
        }

        var properties = tool.InputSchema.GetProperty("properties");
        return required.EnumerateArray().Select(static name => name.GetString()!)
            .Where(static name => ConcurrencyTokenName().IsMatch(name))
            .Select(name => (tool.Name, name, Description(properties.GetProperty(name))))
            .ToArray();
    }

    private static string Description(JsonElement property) =>
        property.TryGetProperty("description", out var description) ? description.GetString()! : string.Empty;

    private static async Task<Dictionary<string, IOperationDescriptor>> DescriptorsByToolNameAsync(IServiceProvider provider)
    {
        var descriptors = new Dictionary<string, IOperationDescriptor>(StringComparer.Ordinal);
        foreach (var source in provider.GetServices<IOperationDescriptorProvider>())
        {
            foreach (var descriptor in await source.ListDescriptorsAsync())
            {
                descriptors[PublishedOperationTool.ProjectName(descriptor.OperationId)] = descriptor;
            }
        }

        return descriptors;
    }
}
