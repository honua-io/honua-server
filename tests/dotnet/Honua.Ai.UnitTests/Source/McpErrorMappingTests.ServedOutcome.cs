// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Exceptions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpErrorMappingTests
{
    [UnitTheory]
    [InlineData(McpErrorMapper.Codes.Internal, StatusCodes.Status500InternalServerError)]
    [InlineData(McpErrorMapper.Codes.Unavailable, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(McpErrorMapper.Codes.FailedPrecondition, StatusCodes.Status500InternalServerError)]
    public async Task WriteSingleAsync_JsonRpcServerError_RecordsServedOutcomeError(string code, int expectedStatus)
    {
        var context = CreateWriteContext();
        var response = new McpJsonRpcResponse
        {
            Id = JsonSerializer.SerializeToElement("req-1"),
            Error = new McpJsonRpcError
            {
                Code = McpErrorMapper.JsonRpcServerError,
                Message = "server failure",
                Data = new McpErrorData { Code = code }
            }
        };

        await McpEndpointExtensions.WriteSingleAsync(context, response, CancellationToken.None);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        ServedOutcome.ResolveStatusCode(context).Should().Be(expectedStatus);
    }

    [UnitTest]
    public async Task WriteSingleAsync_ToolCallSourceSchemaDriftError_RecordsServedOutcomeError()
    {
        var context = CreateWriteContext();
        var toolResult = McpToolHelpers.ErrorResult(new SourceSchemaDriftException("schema drifted"));
        var response = new McpJsonRpcResponse
        {
            Id = JsonSerializer.SerializeToElement("req-drift"),
            Result = JsonSerializer.SerializeToElement(toolResult, McpJsonContext.Default.McpToolsCallResult)
        };

        await McpEndpointExtensions.WriteSingleAsync(context, response, CancellationToken.None);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        ServedOutcome.ResolveStatusCode(context).Should().Be(StatusCodes.Status500InternalServerError);
    }

    [UnitTheory]
    [InlineData(McpErrorMapper.Codes.InvalidArgument)]
    [InlineData(McpErrorMapper.Codes.NotFound)]
    [InlineData(McpErrorMapper.Codes.PermissionDenied)]
    public async Task WriteSingleAsync_ClientError_LeavesServedOutcomeAt200(string code)
    {
        var context = CreateWriteContext();
        var response = new McpJsonRpcResponse
        {
            Id = JsonSerializer.SerializeToElement("req-client"),
            Error = new McpJsonRpcError
            {
                Code = McpErrorMapper.JsonRpcInvalidParams,
                Message = "client mistake",
                Data = new McpErrorData { Code = code }
            }
        };

        await McpEndpointExtensions.WriteSingleAsync(context, response, CancellationToken.None);

        ServedOutcome.ResolveStatusCode(context).Should().Be(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task WriteSingleAsync_ApprovalRequiredPrecondition_LeavesServedOutcomeAt200()
    {
        var context = CreateWriteContext();
        var response = new McpJsonRpcResponse
        {
            Id = JsonSerializer.SerializeToElement("req-approval"),
            Error = McpErrorMapper.Map(new GeoprocessingApprovalRequiredException("policy", "Approval needed", "prop-1"))
        };

        await McpEndpointExtensions.WriteSingleAsync(context, response, CancellationToken.None);

        ServedOutcome.ResolveStatusCode(context).Should().Be(StatusCodes.Status200OK);
    }

    private static DefaultHttpContext CreateWriteContext()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        return context;
    }
}
