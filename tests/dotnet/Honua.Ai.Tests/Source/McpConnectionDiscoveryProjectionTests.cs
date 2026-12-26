// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed class McpConnectionDiscoveryProjectionTests
{
    private static readonly string[] ConnectionFields = ["id", "name", "provider", "isActive", "status"];
    private static readonly string[] TableFields = ["schema", "table", "geometryColumn", "geometryType", "estimatedRows"];
    private const string Canary = "private-upstream-value";

    [UnitTheory]
    [InlineData(McpConnectionDiscoveryProjection.ConnectionsOperationId,
        """{"data":[{"connectionId":"123","name":"catalog","provider":"postgis","isActive":true,"healthStatus":"Healthy","password":"private-upstream-value","connectionString":"private-upstream-value","encryptedConnectionString":"private-upstream-value","credentialReference":"private-upstream-value","host":"private-upstream-value","username":"private-upstream-value","extra":{"secret":"private-upstream-value"}}],"message":"private-upstream-value"}""")]
    [InlineData(McpConnectionDiscoveryProjection.TablesOperationId,
        """{"tables":[{"schema":"public","table":"parcels","geometryColumn":null,"geometryType":null,"estimatedRows":null,"columns":[{"name":"private-upstream-value"}],"password":"private-upstream-value","connectionString":"private-upstream-value"}],"hiddenSchemas":["archive"],"hiddenSchemasReason":"private-upstream-value","secret":"private-upstream-value"}""")]
    [InlineData("admin.connections.layers.list",
        """{"data":{"items":[{"storageLayerId":47,"layerName":"parcels","schema":"public","table":"parcels","serviceName":"catalog","enabled":true,"password":"private-upstream-value","connectionString":"private-upstream-value","extra":{"secret":"private-upstream-value"}}],"page":1,"pageSize":50,"total":1},"message":"private-upstream-value"}""")]
    public void CreateResult_UpstreamAddsSensitiveFields_SerializesOnlyTheAllowlist(string operationId, string response)
    {
        var result = McpConnectionDiscoveryProjection.CreateResult(operationId, Handle(operationId, response));

        result.IsError.Should().BeFalse();
        var structured = result.StructuredContent
            ?? throw new Xunit.Sdk.XunitException("Expected structured content.");
        structured.GetRawText().Should().NotContain(Canary);
        result.Content.Should().OnlyContain(block => block.Text != null && !block.Text.Contains(Canary));
        var arrayName = operationId switch
        {
            McpConnectionDiscoveryProjection.ConnectionsOperationId => "data",
            "admin.connections.layers.list" => "layers",
            _ => "tables"
        };
        var row = structured.GetProperty(arrayName)[0];
        row.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(
            arrayName switch
            {
                "data" => ConnectionFields,
                "layers" => ["layerId", "layerName", "schema", "table", "serviceName", "enabled"],
                _ => TableFields
            });
        if (arrayName == "data")
        {
            row.GetProperty("isActive").GetBoolean().Should().BeTrue();
        }
        if (arrayName == "tables")
        {
            structured.GetProperty("hiddenSchemas").EnumerateArray().Select(item => item.GetString())
                .Should().Equal("archive");
            structured.GetProperty("hiddenSchemasReason").GetString()
                .Should().Be(TableDiscoveryResponse.HiddenSchemasExplanation);
        }
        if (arrayName == "layers")
        {
            row.GetProperty("layerId").GetInt32().Should().Be(47);
            structured.GetProperty("total").GetInt32().Should().Be(1);
        }
    }

    [UnitTheory]
    [InlineData("400", "Invalid connection identifier", "Connection identifier is invalid.")]
    [InlineData("403", "Connection access denied", "Connection discovery is not authorized.")]
    [InlineData("404", "Connection not found", "Connection was not found.")]
    [InlineData("422", "Connection cannot be used", "Connection cannot be used.")]
    [InlineData("503", "Data connection inactive", "Connection is inactive.")]
    [InlineData("503", "Connection credentials unavailable", "Connection credentials are unavailable and the connection cannot be used.")]
    [InlineData("503", "Database Connection Unavailable", "Connection is unreachable.")]
    public void CreateResult_KnownProblemTitle_ReturnsDistinctSafeReasonWithoutUpstreamDetail(
        string statusCode, string title, string expectedMessage)
    {
        var operationId = McpConnectionDiscoveryProjection.TablesOperationId;
        var payload = $"{{\"title\":\"{title}\",\"detail\":\"{Canary}\"}}";
        var handle = Handle(operationId, payload) with
        {
            Status = OperationHandleStatus.Failed,
            Result = new OperationResultSummary
            {
                Summary = Canary,
                Details = new Dictionary<string, string> { ["statusCode"] = statusCode, ["response"] = payload },
            },
        };

        var result = McpConnectionDiscoveryProjection.CreateResult(operationId, handle);

        result.IsError.Should().BeTrue();
        result.StructuredContent.Should().NotBeNull();
        result.StructuredContent!.Value.GetRawText().Should().NotContain(Canary).And.Contain(expectedMessage);
        result.Content.Should().OnlyContain(block => block.Text != null && !block.Text.Contains(Canary));
    }

    [UnitTheory]
    [InlineData(OperationHandleStatus.Failed, "{\"message\":\"private-upstream-value\"}")]
    [InlineData(OperationHandleStatus.Denied, "{\"message\":\"private-upstream-value\"}")]
    [InlineData(OperationHandleStatus.Completed, "{\"data\":[{\"connectionId\":{\"secret\":\"private-upstream-value\"}}]}")]
    [InlineData(OperationHandleStatus.Completed, "private-upstream-value")]
    public void CreateResult_FailureOrMalformedPayload_NeverSerializesUpstreamDetails(OperationHandleStatus status, string response)
    {
        var operationId = McpConnectionDiscoveryProjection.ConnectionsOperationId;
        var result = McpConnectionDiscoveryProjection.CreateResult(operationId,
            Handle(operationId, response) with { Status = status });

        result.IsError.Should().BeTrue();
        var structured = result.StructuredContent
            ?? throw new Xunit.Sdk.XunitException("Expected structured content.");
        structured.GetRawText().Should().NotContain(Canary);
        result.Content.Should().OnlyContain(block => block.Text != null && !block.Text.Contains(Canary));
    }

    [UnitTheory]
    [InlineData(McpConnectionDiscoveryProjection.ConnectionsOperationId)]
    [InlineData(McpConnectionDiscoveryProjection.TablesOperationId)]
    [InlineData("admin.connections.layers.list")]
    public void ScopeAuthority_ConnectionDiscovery_RequiresReadAuthority(string operationId)
    {
        var request = new OperationRequest { OperationId = operationId };
        foreach (var scope in new[] { OperatorScopeCatalog.Read, OperatorScopeCatalog.Full })
            OperationScopeMapping.ExceedsScopeAuthority(request, new OperationPolicyContext
            {
                ScopeGoverned = true,
                RecognizedScopes = [scope],
            }).Should().BeFalse(scope);
        foreach (var scopes in new[] { Array.Empty<string>(), new[] { OperatorScopeCatalog.Discover }, new[] { OperatorScopeCatalog.Create } })
            OperationScopeMapping.ExceedsScopeAuthority(request, new OperationPolicyContext
            {
                ScopeGoverned = true,
                RecognizedScopes = scopes,
            }).Should().BeTrue(string.Join(',', scopes));
    }

    private static OperationHandle Handle(string operationId, string response) => new()
    {
        OperationId = operationId,
        OperationInstanceId = "test-instance",
        CorrelationId = "test-correlation",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Status = OperationHandleStatus.Completed,
        Reason = Canary,
        ResourceIds = new Dictionary<string, string> { ["secret"] = Canary },
        EvidenceRefs = [Canary],
        Result = new OperationResultSummary
        {
            Summary = Canary,
            Details = new Dictionary<string, string> { ["response"] = response, ["secret"] = Canary },
        },
    };
}
