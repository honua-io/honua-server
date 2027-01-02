// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Exceptions;
using Honua.Core.Features.Capabilities;
using Honua.Geoprocessing;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Progress;
using Honua.Infrastructure.Services;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Polly.CircuitBreaker;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpErrorMappingTests
{
    private const int JsonRpcServerError = -32000;
    private const int JsonRpcInvalidParams = -32602;
    private const int JsonRpcMethodNotFound = -32601;
    private const int JsonRpcInvalidRequest = -32600;
    private const int JsonRpcParseError = -32700;
    private const int JsonRpcResourceNotFound = -32002;

    [UnitTest]
    public void PublishedLayerNotNamedException_MapsToInvalidArgument()
    {
        var error = McpErrorMapper.Map(new PublishedLayerNotNamedException("parcels"));

        error.Data!.Code.Should().Be(McpErrorMapper.Codes.InvalidArgument);
        error.Message.Should().Contain("parcels");
    }

    [UnitTest]
    public void AddTo_ARefusedRequest_NamesTheRequestIdThatFindsItInTheLog()
    {
        var context = new DefaultHttpContext();
        var refusal = new PublishedLayerNotNamedException("parcels");

        var error = McpFailureTrace.AddTo(McpErrorMapper.Map(refusal), refusal, context);

        error.Data!.CorrelationId.Should().Be(AuditContextResolver.ResolveCorrelationId(context)).And.NotBeNullOrEmpty();
        error.Data.ExceptionType.Should().BeNull();
    }

    [UnitTest]
    public async Task WriteSingleAsync_ATransportError_NamesTheRequestId()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var response = new McpJsonRpcResponse { Id = McpEndpointExtensions.JsonNullId, Error = McpErrorMapper.InvalidRequest("bad") };

        await McpEndpointExtensions.WriteSingleAsync(context, response, CancellationToken.None, 400);

        response.Error!.Data!.CorrelationId.Should().Be(AuditContextResolver.ResolveCorrelationId(context)).And.NotBeNullOrEmpty();
    }

    [UnitTest]
    public void AuthorizationException_RequiringAuthentication_MapsToUnauthenticatedWithReauthFlag()
    {
        var error = McpErrorMapper.Map(new GeoprocessingAuthorizationException(requiresAuthentication: true));

        error.Code.Should().Be(JsonRpcServerError);
        error.Data.Should().NotBeNull();
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unauthenticated);
        error.Data.RequiresReauthentication.Should().BeTrue();
    }

    [UnitTest]
    public void AuthorizationException_WithoutAuthenticationRequirement_MapsToPermissionDenied()
    {
        var error = McpErrorMapper.Map(new GeoprocessingAuthorizationException(requiresAuthentication: false));

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.PermissionDenied);
        error.Data.RequiresReauthentication.Should().BeNull();
    }

    [UnitTest]
    public void ResourceAccessDeniedException_MapsToPermissionDeniedWithNextAction()
    {
        var error = McpErrorMapper.Map(new Honua.Core.Exceptions.ResourceAccessDeniedException());

        error.Code.Should().Be(JsonRpcServerError);
        error.Message.Should().Be("The operation is not permitted for this resource.");
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.PermissionDenied);
        error.Data.RequiresReauthentication.Should().BeNull();
        error.Data.NextAction.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void AuthorizationException_ScopeDenial_MapsToInsufficientScopeDistinctFromPermissionDenied()
    {
        // A scope denial must be a distinct structured reason from a grant denial so an
        // operator can tell an under-scoped agent token apart from an under-privileged principal.
        var error = McpErrorMapper.Map(new GeoprocessingAuthorizationException(
            requiresAuthentication: false,
            "The access token's scopes do not permit 'Execute' on Process.",
            denialReason: AuthorizationDenialReason.InsufficientScope));

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.InsufficientScope);
        error.Data.Code.Should().NotBe(McpErrorMapper.Codes.PermissionDenied);
        error.Data.RequiresReauthentication.Should().BeNull(
            "an insufficient scope is not fixed by re-authenticating; a differently-scoped token is required");
    }

    [UnitTest]
    public void ApprovalRequiredException_MapsToFailedPreconditionWithPolicyRef()
    {
        var error = McpErrorMapper.Map(new GeoprocessingApprovalRequiredException("policy/publish"));

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.FailedPrecondition);
        error.Data.ApprovalRequired.Should().BeTrue();
        error.Data.PolicyRef.Should().Be("policy/publish");
    }

    [UnitTest]
    public void NotFoundException_MapsToResourceNotFoundJsonRpcCode()
    {
        var error = McpErrorMapper.Map(new GeoprocessingNotFoundException("job-missing"));

        // MCP 2025-03-26 reserves -32002 for resource-not-found signals so
        // clients can distinguish missing records from generic server errors.
        error.Code.Should().Be(JsonRpcResourceNotFound);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.NotFound);
    }

    [UnitTest]
    public void PreconditionFailedException_MapsToFailedPreconditionWithoutApproval()
    {
        var error = McpErrorMapper.Map(new GeoprocessingPreconditionFailedException("already terminal"));

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.FailedPrecondition);
        error.Data.ApprovalRequired.Should().BeNull();
        error.Data.PolicyRef.Should().BeNull();
    }

    [UnitTest]
    public void ValidationException_MapsToInvalidArgumentWithInvalidParamsCode()
    {
        var error = McpErrorMapper.Map(new GeoprocessingValidationException("steps cannot be empty"));

        error.Code.Should().Be(JsonRpcInvalidParams);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.InvalidArgument);
    }

    [UnitTest]
    public void StoreUnavailableException_WithDependencyReceipt_MapsToUnavailableWithMissingDependency()
    {
        // A local install may run without a durable job store, so its absence
        // is a deployment fact, not a blip. The envelope must name the missing dependency,
        // the capability it disables, and the remediation — and must NOT be marked retryable,
        // because retrying cannot help until an operator changes the install.
        var error = McpErrorMapper.Map(new GeoprocessingStoreUnavailableException());

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        error.Data.Retryable.Should().BeFalse();
        error.Data.MissingDependency.Should().Be(CapabilityUnavailableCodes.SystemDatabaseDependency);
        error.Data.Capability.Should().Be(CapabilityUnavailableCodes.DurableJobsCapability);
        error.Data.Remediation.Should().Be(CapabilityUnavailableCodes.SystemDatabaseRemediation);
        error.Data.RemediationRef.Should().Be(CapabilityUnavailableCodes.SystemDatabaseRemediationRef);
    }

    [UnitTest]
    public void StoreUnavailableException_ToolResultEnvelope_CarriesCapabilityUnavailableReceipt()
    {
        // MCP tools report failures as an isError result with a structured envelope rather than
        // a JSON-RPC error, so the receipt has to survive that projection too — otherwise the
        // agent-facing surface is the one place that loses it.
        var result = Honua.Ai.Protocols.Mcp.Tools.McpToolHelpers.ErrorResult(
            new GeoprocessingStoreUnavailableException());

        result.IsError.Should().BeTrue();
        var structured = result.StructuredContent!.Value;
        structured.GetProperty("code").GetString().Should().Be(McpErrorMapper.Codes.Unavailable);
        structured.GetProperty("retryable").GetBoolean().Should().BeFalse();
        structured.GetProperty("missingDependency").GetString()
            .Should().Be(CapabilityUnavailableCodes.SystemDatabaseDependency);
        structured.GetProperty("capability").GetString()
            .Should().Be(CapabilityUnavailableCodes.DurableJobsCapability);
        structured.GetProperty("remediationRef").GetString()
            .Should().Be(CapabilityUnavailableCodes.SystemDatabaseRemediationRef);
        structured.GetProperty("error").GetProperty("kind").GetString()
            .Should().Be("PreconditionFailed", "nothing executed, so this is not an execution failure");
    }

    [UnitTest]
    public void AdmissionException_PartitionCapFull_MapsToRetryableUnavailableWithRetryAfter()
    {
        var error = McpErrorMapper.Map(PartitionCapDenial());

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        error.Data.Retryable.Should().BeTrue();
        error.Data.RetryAfterSeconds.Should().Be(30);
        error.Data.PolicyRef.Should().Be("concurrency:geoprocessing:per-partition");
        error.Message.Should().Contain("Partition active job limit reached (10/10)").And.Contain("Queued and running jobs");
    }

    [UnitTest]
    public void AdmissionException_RateWindow_DoesNotBlameActiveJobs()
    {
        var error = McpErrorMapper.Map(new GeoprocessingAdmissionException(
            Honua.Core.Features.Geoprocessing.Domain.ExecutionAdmissionOutcome.Throttled,
            Honua.Core.Features.Geoprocessing.Domain.ExecutionAdmissionDimension.Rate,
            "rate:geoprocessing:per-principal",
            "Submission rate exceeded.",
            retryAfterSeconds: 5));

        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        error.Message.Should().Be("Submission rate exceeded. Retry after 5 seconds.");
    }

    [UnitTest]
    public void AdmissionException_ToolResultEnvelope_CarriesRetryAfterInsteadOfInternal()
    {
        var structured = Honua.Ai.Protocols.Mcp.Tools.McpToolHelpers.ErrorResult(PartitionCapDenial()).StructuredContent!.Value;

        structured.GetProperty("code").GetString().Should().Be(McpErrorMapper.Codes.Unavailable);
        structured.GetProperty("retryable").GetBoolean().Should().BeTrue();
        structured.GetProperty("retryAfterSeconds").GetInt32().Should().Be(30);
        structured.GetProperty("policyRef").GetString().Should().Be("concurrency:geoprocessing:per-partition");
    }

    private static GeoprocessingAdmissionException PartitionCapDenial() => new(
        Honua.Core.Features.Geoprocessing.Domain.ExecutionAdmissionOutcome.Denied,
        Honua.Core.Features.Geoprocessing.Domain.ExecutionAdmissionDimension.Concurrency,
        "concurrency:geoprocessing:per-partition",
        "Partition active job limit reached (10/10).",
        retryAfterSeconds: 30);

    [UnitTest]
    public void StoreUnavailableException_IncompleteSubstrate_NamesTheMissingQueue()
    {
        // Store without queue: submissions would persist and never drain, so the refusal names the
        // queue rather than blaming an absent Redis.
        var error = McpErrorMapper.Map(
            GeoprocessingStoreUnavailableException.ForCause(DurableJobSubstrateCause.RuntimeIncomplete));

        error.Data!.MissingDependency.Should().Be(CapabilityUnavailableCodes.JobQueueDependency);
        error.Data.MissingEntitlement.Should().BeNull();
    }

    [UnitTest]
    public void StoreUnavailableException_WithoutDependencyReceipt_StaysRetryableAndCarriesNoDependency()
    {
        // Other adapters reuse this exception as a generic "upstream unavailable" channel
        // (geocoding providers, style catalog). Those carry no install-level receipt, so they
        // keep the retryable semantics and advertise no missing dependency.
        var error = McpErrorMapper.Map(
            new GeoprocessingStoreUnavailableException("The geocoding provider is unavailable."));

        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        error.Data.Retryable.Should().BeTrue();
        error.Data.MissingDependency.Should().BeNull();
        error.Data.Capability.Should().BeNull();
    }

    [UnitTest]
    public void SessionCapacityReached_PreservesDelayAndCorrelationMetadata()
    {
        var error = McpErrorMapper.SessionCapacityReached(5, "mcp-capacity-correlation");

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        error.Data.Retryable.Should().BeTrue();
        error.Data.RetryAfterSeconds.Should().Be(5);
        error.Data.CorrelationId.Should().Be("mcp-capacity-correlation");
    }

    [UnitTest]
    public void IdempotencyConflictException_MapsToAlreadyExists()
    {
        var error = McpErrorMapper.Map(new GeoprocessingIdempotencyConflictException());

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.AlreadyExists);
    }

    [UnitTest]
    public void InvalidOperationException_MapsToInternal()
    {
        var error = McpErrorMapper.Map(new InvalidOperationException("bad state"));

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Internal);
        // The raw exception message is deliberately not surfaced to MCP clients
        // (it can leak internal state); the mapper returns a sanitized message.
        error.Message.Should().Be("An internal MCP operation failed.");
    }

    [UnitTest]
    public void UnknownException_MapsToGenericInternalWithSanitizedMessage()
    {
        var error = McpErrorMapper.Map(new TimeoutException("leaking internal detail"));

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Internal);
        error.Message.Should().NotContain("leaking internal detail");
    }

    [UnitTest]
    public void InvalidArgumentFactory_UsesInvalidParamsJsonRpcCode()
    {
        var error = McpErrorMapper.InvalidArgument("missing method");

        error.Code.Should().Be(JsonRpcInvalidParams);
        error.Message.Should().Be("missing method");
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.InvalidArgument);
    }

    [UnitTest]
    public void ResourceNotFoundFactory_UsesResourceNotFoundJsonRpcCode()
    {
        var error = McpErrorMapper.ResourceNotFound("unknown resource 'honua://jobs/missing'");

        error.Code.Should().Be(JsonRpcResourceNotFound);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.NotFound);
    }

    [UnitTest]
    public void MethodNotFoundFactory_UsesMethodNotFoundJsonRpcCode()
    {
        var error = McpErrorMapper.MethodNotFound("unknown method 'frobnicate'");

        error.Code.Should().Be(JsonRpcMethodNotFound);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.NotFound);
    }

    [UnitTest]
    public void InvalidRequestFactory_UsesInvalidRequestJsonRpcCode()
    {
        var error = McpErrorMapper.InvalidRequest("jsonrpc must be \"2.0\".");

        error.Code.Should().Be(JsonRpcInvalidRequest);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.InvalidArgument);
    }

    [UnitTest]
    public void ParseErrorFactory_UsesParseErrorJsonRpcCode()
    {
        var error = McpErrorMapper.ParseError("unexpected token at position 3");

        error.Code.Should().Be(JsonRpcParseError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.InvalidArgument);
    }

    [UnitTest]
    public void UnauthenticatedFactory_EmitsReauthSignal()
    {
        var error = McpErrorMapper.Unauthenticated();

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unauthenticated);
        error.Data.RequiresReauthentication.Should().BeTrue();
    }

    [UnitTest]
    public void InvalidTokenFactory_EmitsUnauthenticatedWithReauthSignal()
    {
        // A presented-but-invalid bearer token (bad signature, expired, wrong issuer, or an
        // audience minted for another resource) is an RFC 6750 invalid_token rejection. It
        // shares the unauthenticated code and re-authentication signal with the no-credential
        // case so a client reacts identically.
        var error = McpErrorMapper.InvalidToken();

        error.Code.Should().Be(JsonRpcServerError);
        error.Message.Should().Contain("X-API-Key").And.Contain("administrator")
            .And.Contain("Authorization: Bearer").And.Contain("identity provider");
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unauthenticated);
        error.Data.RequiresReauthentication.Should().BeTrue();
    }

    [UnitTest]
    public void ServiceUnavailableException_WithRetryAfter_MapsToRetryableUnavailableWithDelay()
    {
        var error = McpErrorMapper.Map(new ServiceUnavailableException("database pool saturated", retryAfterSeconds: 12));

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        error.Data.Retryable.Should().BeTrue();
        error.Data.RetryAfterSeconds.Should().Be(12);
        error.Message.Should().NotContain("database pool saturated").And.Contain("12 seconds");
    }

    [UnitTest]
    public void TemporaryStorageLimitExceededException_MapsToRetryableUnavailableWithDelay()
    {
        var error = McpErrorMapper.Map(new TemporaryStorageLimitExceededException("storage full", retryAfterSeconds: 60));

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        error.Data.Retryable.Should().BeTrue();
        error.Data.RetryAfterSeconds.Should().Be(60);
        error.Message.Should().NotContain("storage full").And.Contain("60 seconds");
    }

    [UnitTest]
    public void BrokenCircuitException_MapsToRetryableUnavailableWithoutLeakingInternalDetails()
    {
        var error = McpErrorMapper.Map(new BrokenCircuitException("circuit open on 10.0.0.5:5432"));

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        error.Data.Retryable.Should().BeTrue();
        error.Data.RetryAfterSeconds.Should().BeNull();
        error.Message.Should().NotContain("10.0.0.5");
    }

    [UnitTest]
    public void DistributedProgressStateUnavailableException_MapsToRetryableUnavailable()
    {
        var error = McpErrorMapper.Map(
            new DistributedProgressStateUnavailableException("shared-state://internal:5432 refused"));

        error.Code.Should().Be(JsonRpcServerError);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        error.Data.Retryable.Should().BeTrue();
        error.Message.Should().NotContain("shared-state://internal");
    }

    [UnitTest]
    public async Task WriteSingleAsync_RetryableJsonRpcAndToolErrors_EmitRetryableAndRetryAfterHeaders()
    {
        var rpcContext = new DefaultHttpContext();
        rpcContext.Response.Body = new MemoryStream();
        var rpcResponse = new McpJsonRpcResponse
        {
            Id = McpEndpointExtensions.JsonNullId,
            Error = McpErrorMapper.Map(new ServiceUnavailableException("overloaded", retryAfterSeconds: 7))
        };

        await McpEndpointExtensions.WriteSingleAsync(rpcContext, rpcResponse, CancellationToken.None);

        rpcContext.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
        rpcContext.Response.Headers.RetryAfter.ToString().Should().Be(7.ToString(CultureInfo.InvariantCulture));

        var toolContext = new DefaultHttpContext();
        toolContext.Response.Body = new MemoryStream();
        var toolResult = Honua.Ai.Protocols.Mcp.Tools.McpToolHelpers.ErrorResult(
            new ServiceUnavailableException("overloaded", retryAfterSeconds: 9));
        var toolJson = JsonSerializer.SerializeToElement(toolResult, McpJsonContext.Default.McpToolsCallResult);
        var toolResponse = new McpJsonRpcResponse
        {
            Id = McpEndpointExtensions.JsonNullId,
            Result = toolJson
        };

        await McpEndpointExtensions.WriteSingleAsync(toolContext, toolResponse, CancellationToken.None);

        toolContext.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
        toolContext.Response.Headers.RetryAfter.ToString().Should().Be("9");
    }

    [UnitTest]
    public void WithCorrelationId_PopulatesMissingAndPreservesExistingCorrelationId()
    {
        var missing = McpErrorMapper.WithCorrelationId(McpErrorMapper.MethodNotFound("nope"), "corr-123");
        missing.Data!.CorrelationId.Should().Be("corr-123");

        var nullData = McpErrorMapper.WithCorrelationId(new McpJsonRpcError { Code = JsonRpcInvalidRequest, Message = "bad" }, "corr-456");
        nullData.Data!.CorrelationId.Should().Be("corr-456");

        var existing = McpErrorMapper.WithCorrelationId(McpErrorMapper.SessionCapacityReached(5, "corr-existing"), "corr-new");
        existing.Data!.CorrelationId.Should().Be("corr-existing");
    }

    [UnitTest]
    public async Task DispatchAsync_NonInternalError_CarriesRequestCorrelationId()
    {
        var surface = new McpDataAccessSurface([], [], Microsoft.Extensions.Logging.Abstractions.NullLogger<McpDataAccessSurface>.Instance);
        var context = new DefaultHttpContext();
        context.Response.Headers["X-Correlation-ID"] = "corr-mcp-789";

        using var idDoc = JsonDocument.Parse("1");
        var response = await surface.DispatchAsync(
            context,
            new McpJsonRpcRequest
            {
                JsonRpc = "2.0",
                Id = idDoc.RootElement.Clone(),
                Method = "unknown/method"
            },
            CancellationToken.None);

        response.Should().NotBeNull();
        response!.Error.Should().NotBeNull();
        response.Error!.Data!.CorrelationId.Should().Be("corr-mcp-789");
    }

    [UnitTest]
    public void SqlDivisionByZero_MapsToInvalidArgumentWithSameMessageAsHttp()
    {
        var dbException = new FakeSqlStateException("division by zero", "22012");
        var error = McpErrorMapper.Map(new InvalidOperationException("wrapper", dbException));

        error.Code.Should().Be(JsonRpcInvalidParams);
        error.Data!.Code.Should().Be(McpErrorMapper.Codes.InvalidArgument);
        error.Message.Should().Be(ExceptionMapper.GetDataExceptionMessage(dbException));
        error.Message.Should().Contain("Division by zero");
    }

    private sealed class FakeSqlStateException(string message, string sqlState)
        : System.Data.Common.DbException(message)
    {
        public override string? SqlState { get; } = sqlState;
    }
}
