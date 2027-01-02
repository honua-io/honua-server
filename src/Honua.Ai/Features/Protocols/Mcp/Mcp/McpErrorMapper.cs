// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Grounding.Domain;
using Honua.Core.Features.Publishing.Content;
using Honua.Core.Exceptions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Ai.Grounding;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;

namespace Honua.Ai.Protocols.Mcp;

internal static class McpErrorMapper
{
    private const string AuthenticationGuidance = "Use a scoped API key in X-API-Key, obtained from your Honua administrator, "
        + "or an OAuth access token in Authorization: Bearer from your configured identity provider. "
        + "If this server offers OAuth sign-in, " + McpProtectedResourceMetadata.RoutePath + " lists its authorization servers.";

    public static class Codes
    {
        public const string Unauthenticated = "unauthenticated";
        public const string PermissionDenied = "permission_denied";

        public const string InsufficientScope = "insufficient_scope";
        public const string FailedPrecondition = "failed_precondition";
        public const string NotFound = "not_found";
        public const string InvalidArgument = "invalid_argument";
        public const string InvalidRequestState = "invalid_request_state";
        public const string Unavailable = "unavailable";
        public const string AlreadyExists = "already_exists";
        public const string Cancelled = "cancelled";
        public const string Internal = "internal";
    }

    // A cancelled transport request never claims tool completion or durable job cancellation.
    public static McpJsonRpcError RequestCancelled() => new()
    {
        Code = -32800,
        Message = "Request cancelled before completion.",
        Data = new McpErrorData { Code = Codes.Cancelled }
    };

    public static McpJsonRpcError RequestRegistryUnavailable() => new()
    {
        Code = JsonRpcServerError,
        Message = "The active request registry is unavailable.",
        Data = new McpErrorData { Code = Codes.Unavailable, Retryable = true }
    };

    public static McpJsonRpcError RequestCapacityReached(int retryAfterSeconds = 5) => new()
    {
        Code = JsonRpcServerError,
        Message = "The active request limit was reached for this session or principal. Retry shortly.",
        Data = new McpErrorData
        {
            Code = Codes.Unavailable,
            Retryable = true,
            RetryAfterSeconds = retryAfterSeconds,
        }
    };

    public static McpJsonRpcError SessionEnded() => new()
    {
        Code = JsonRpcServerError,
        Message = "The MCP session is no longer active. Send 'initialize' to start a new session.",
        Data = new McpErrorData { Code = Codes.FailedPrecondition }
    };

    public static int? ResolveServerErrorStatusCode(McpJsonRpcResponse response)
    {
        if (response.Error?.Data is { } errorData)
        {
            return MapServerErrorCode(errorData.Code, errorData.ApprovalRequired == true);
        }

        return ResolveToolResultServerErrorStatusCode(response.Result);
    }

    private static int? ResolveToolResultServerErrorStatusCode(JsonElement? resultElement)
    {
        if (resultElement is not { ValueKind: JsonValueKind.Object } result
            || !result.TryGetProperty("isError", out var isError)
            || isError.ValueKind != JsonValueKind.True
            || !result.TryGetProperty("structuredContent", out var structured)
            || structured.ValueKind != JsonValueKind.Object
            || !structured.TryGetProperty("code", out var codeElement)
            || codeElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var approvalRequired = structured.TryGetProperty("approvalRequired", out var approval)
            && approval.ValueKind == JsonValueKind.True;
        return MapServerErrorCode(codeElement.GetString(), approvalRequired);
    }

    private static int? MapServerErrorCode(string? code, bool approvalRequired) => code switch
    {
        Codes.Unavailable => StatusCodes.Status503ServiceUnavailable,
        Codes.Internal => StatusCodes.Status500InternalServerError,
        Codes.FailedPrecondition when !approvalRequired => StatusCodes.Status500InternalServerError,
        _ => null,
    };

    public const int JsonRpcParseError = -32700;

    public const int JsonRpcInvalidRequest = -32600;

    public const int JsonRpcMethodNotFound = -32601;

    public const int JsonRpcInvalidParams = -32602;

    public const int JsonRpcServerError = -32000;

    public const int JsonRpcResourceNotFound = -32002;

    public static McpJsonRpcError Map(Exception ex) => McpRefusalNextAction.Apply(MapException(ex));

    private static McpJsonRpcError MapException(Exception ex) => ex switch
    {
        GeoprocessingAuthorizationException authEx when authEx.RequiresAuthentication => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = $"{authEx.Message} {AuthenticationGuidance}",
            Data = new McpErrorData
            {
                Code = Codes.Unauthenticated,
                RequiresReauthentication = true,
                StudioAuthorizationCode = authEx.PolicyCode
            }
        },

        GeoprocessingAuthorizationException authEx when authEx.DenialReason == AuthorizationDenialReason.InsufficientScope => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = authEx.Message,
            Data = new McpErrorData
            {
                Code = Codes.InsufficientScope,
                StudioAuthorizationCode = authEx.PolicyCode
            }
        },

        GeoprocessingAuthorizationException authEx => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = authEx.Message,
            Data = new McpErrorData
            {
                Code = Codes.PermissionDenied,
                StudioAuthorizationCode = authEx.PolicyCode
            }
        },

        ResourceAccessDeniedException => MapResourceAccessDenied(),

        GeoprocessingApprovalRequiredException approvalEx => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = approvalEx.Message,
            Data = new McpErrorData
            {
                Code = Codes.FailedPrecondition,
                ApprovalRequired = true,
                PolicyRef = approvalEx.PolicyRef,
                // When the gated plan was persisted as a proposal (ADR-0064),
                // surface its id and the honua://proposals/{id} resume resource so an
                // agent can poll until a human resolves it instead of dead-ending.
                ProposalId = approvalEx.ProposalId,
                ResourceUri = approvalEx.ProposalId == null
                    ? null
                    : McpResourceUris.ProposalUri(approvalEx.ProposalId)
            }
        },

        GeoprocessingNotFoundException notFoundEx => new McpJsonRpcError
        {
            Code = JsonRpcResourceNotFound,
            Message = notFoundEx.Message,
            Data = new McpErrorData
            {
                Code = Codes.NotFound
            }
        },

        GeoprocessingPreconditionFailedException preconditionEx => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = preconditionEx.Message,
            Data = new McpErrorData
            {
                Code = Codes.FailedPrecondition,
            }
        },

        PublishedLayerNotNamedException layerNotNamed => InvalidArgument(layerNotNamed.Message),

        GeoprocessingValidationException validationEx => new McpJsonRpcError
        {
            Code = JsonRpcInvalidParams,
            Message = validationEx.Message,
            Data = new McpErrorData
            {
                Code = Codes.InvalidArgument
            }
        },

        // When the refusal names a dependency the install never composed
        // (for example the PostgreSQL system database), carry the machine-readable receipt and mark it
        // NOT retryable — retrying cannot help until an operator changes the deployment.
        CapabilityUnavailableException capabilityEx => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = capabilityEx.Message,
            Data = new McpErrorData
            {
                Code = Codes.Unavailable,
                Retryable = false,
                MissingDependency = capabilityEx.MissingDependency,
                Capability = capabilityEx.Capability,
                Remediation = capabilityEx.Remediation,
                RemediationRef = capabilityEx.RemediationRef,
            }
        },

        GeoprocessingStoreUnavailableException storeEx => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = storeEx.Message,
            Data = new McpErrorData
            {
                Code = Codes.Unavailable,
                Retryable = !storeEx.HasDependencyReceipt,
                MissingDependency = storeEx.MissingDependency,
                Capability = storeEx.CapabilityId,
                Remediation = storeEx.Remediation,
                RemediationRef = storeEx.RemediationRef
            }
        },

        RoutingSolveBudgetExceededException => MapRoutingSolveBudgetExceeded(ex),

        RoutingSolveCapacityExceededException => MapRoutingSolveCapacityExceeded(ex),

        GeoprocessingIdempotencyConflictException conflictEx => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = conflictEx.Message,
            Data = new McpErrorData
            {
                Code = Codes.AlreadyExists,
                ConflictingJobId = conflictEx.ConflictingJobId
            }
        },

        GeoprocessingAdmissionException admissionEx => MapAdmission(admissionEx),

        GroundingException groundingEx => MapGrounding(groundingEx),

        RasterRenderingUnavailableException or SourceSchemaDriftException => MapFailedPrecondition(ex),

        ContentPublicationDependencyException dependencyEx => MapContentPublicationDependency(dependencyEx),

        DataConnectionInactiveException => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = DataConnectionInactiveException.ClientMessage,
            Data = new McpErrorData { Code = Codes.FailedPrecondition }
        },

        // Must run before InvalidOperationException because data exceptions (for example
        // SQLSTATE 22012 divide-by-zero) come from caller filters/expressions against row data.
        _ when ExceptionMapper.GetDataExceptionMessage(ex) is { } dataMessage => InvalidArgument(dataMessage),

        // Must run before InvalidOperationException because transient database failures
        // can arrive wrapped in an InvalidOperationException from data/pool layers.
        _ when ExceptionMapper.IsRetryableServiceUnavailable(ex) => MapRetryableServiceUnavailable(ex),

        Tools.StacCatalogRequestException stacEx => MapStacCatalogError(stacEx),

        TemporaryStorageLimitExceededException => MapRetryableServiceUnavailable(ex),

        InvalidOperationException => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = "An internal MCP operation failed.",
            Data = new McpErrorData
            {
                Code = Codes.Internal
            }
        },

        _ => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = "An unexpected error occurred while processing the MCP request.",
            Data = new McpErrorData
            {
                Code = Codes.Internal
            }
        }
    };

    private static McpJsonRpcError MapStacCatalogError(Tools.StacCatalogRequestException exception) => new()
    {
        Code = JsonRpcServerError,
        Message = exception.Message,
        Data = new McpErrorData
        {
            Code = Codes.Unavailable,
            Retryable = exception.Retryable
        }
    };

    private static McpJsonRpcError MapResourceAccessDenied() => new()
    {
        Code = JsonRpcServerError,
        Message = "The operation is not permitted for this resource.",
        Data = new McpErrorData
        {
            Code = Codes.PermissionDenied
        }
    };

    private static McpJsonRpcError MapRetryableServiceUnavailable(Exception exception)
    {
        var retryAfterSeconds = ExceptionMapper.GetRetryAfterSeconds(exception);
        return new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = retryAfterSeconds is { } seconds
                ? $"The service is temporarily unavailable. Retry after {seconds} seconds."
                : "The service is temporarily unavailable. Please try again later.",
            Data = new McpErrorData
            {
                Code = Codes.Unavailable,
                Retryable = true,
                RetryAfterSeconds = retryAfterSeconds
            }
        };
    }

    private static McpJsonRpcError MapFailedPrecondition(Exception exception) => new()
    {
        Code = JsonRpcServerError,
        Message = exception.Message,
        Data = new McpErrorData { Code = Codes.FailedPrecondition }
    };

    private static McpJsonRpcError MapRoutingSolveBudgetExceeded(Exception exception) => new()
    {
        Code = JsonRpcInvalidParams,
        Message = exception.Message,
        Data = new McpErrorData { Code = Codes.InvalidArgument }
    };

    private static McpJsonRpcError MapRoutingSolveCapacityExceeded(Exception exception) => new()
    {
        Code = JsonRpcServerError,
        Message = exception.Message,
        Data = new McpErrorData
        {
            Code = Codes.Unavailable,
            Retryable = true,
            RetryAfterSeconds = RoutingSolveCapacityLimiter.RetryAfterSeconds
        }
    };

    private static McpJsonRpcError MapContentPublicationDependency(ContentPublicationDependencyException exception)
        => exception.StatusCode == StatusCodes.Status503ServiceUnavailable
            ? new McpJsonRpcError
            {
                Code = JsonRpcServerError,
                Message = exception.Message,
                Data = new McpErrorData
                {
                    Code = Codes.Unavailable,
                    Retryable = false
                }
            }
            : MapFailedPrecondition(exception);

    private static McpJsonRpcError MapAdmission(GeoprocessingAdmissionException exception) => new()
    {
        Code = JsonRpcServerError,
        Message = exception.DenyingDimension == Honua.Core.Features.Geoprocessing.Domain.ExecutionAdmissionDimension.Concurrency
            ? $"{exception.Message} Queued and running jobs, including your own, count toward this limit; "
                + $"retry after {exception.RetryAfterSeconds} seconds."
            : $"{exception.Message} Retry after {exception.RetryAfterSeconds} seconds.",
        Data = new McpErrorData
        {
            Code = Codes.Unavailable,
            Retryable = exception.RetryAfterSeconds > 0,
            RetryAfterSeconds = exception.RetryAfterSeconds,
            PolicyRef = exception.PolicyRef
        }
    };

    private static McpJsonRpcError MapGrounding(GroundingException exception) => exception.Kind switch
    {
        GroundingErrorKind.EmptyGoal or GroundingErrorKind.UnsupportedWorkflowFamily => new McpJsonRpcError
        {
            Code = JsonRpcInvalidParams,
            Message = exception.Message,
            Data = new McpErrorData { Code = Codes.InvalidArgument }
        },
        GroundingErrorKind.UnknownIntent => new McpJsonRpcError
        {
            Code = JsonRpcResourceNotFound,
            Message = exception.Message,
            Data = new McpErrorData { Code = Codes.NotFound }
        },
        GroundingErrorKind.CatalogUnavailable => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = "Metadata graph is unavailable.",
            Data = new McpErrorData { Code = Codes.Unavailable, Retryable = true }
        },
        _ => new McpJsonRpcError
        {
            Code = JsonRpcServerError,
            Message = exception.Message,
            Data = new McpErrorData { Code = Codes.Internal }
        }
    };

    public static McpJsonRpcError ParseError(string message) => new()
    {
        Code = JsonRpcParseError,
        Message = message,
        Data = new McpErrorData { Code = Codes.InvalidArgument }
    };

    public static McpJsonRpcError InvalidRequest(string message) => new()
    {
        Code = JsonRpcInvalidRequest,
        Message = message,
        Data = new McpErrorData { Code = Codes.InvalidArgument }
    };

    public static McpJsonRpcError MethodNotFound(string message) => new()
    {
        Code = JsonRpcMethodNotFound,
        Message = message,
        Data = new McpErrorData { Code = Codes.NotFound }
    };

    public static McpJsonRpcError InvalidArgument(string message) => McpRefusalNextAction.Apply(new McpJsonRpcError
    {
        Code = JsonRpcInvalidParams,
        Message = message,
        Data = new McpErrorData { Code = Codes.InvalidArgument }
    });

    // One refusal for every requestState failure, so a client learns nothing about which check failed.
    public static McpJsonRpcError InvalidRequestState() => new()
    {
        Code = JsonRpcInvalidParams,
        Message = "The requestState is invalid, expired or does not match this request. "
            + "If the first call filed a proposal, read honua://proposals/{proposalId} for its result. "
            + "Otherwise start the call again without requestState.",
        Data = new McpErrorData { Code = Codes.InvalidRequestState }
    };

    public static McpJsonRpcError ResourceNotFound(string message) => McpRefusalNextAction.Apply(new McpJsonRpcError
    {
        Code = JsonRpcResourceNotFound,
        Message = message,
        Data = new McpErrorData { Code = Codes.NotFound }
    });

    public static McpJsonRpcError Unauthenticated() => McpRefusalNextAction.Apply(new McpJsonRpcError
    {
        Code = JsonRpcServerError,
        Message = $"Authentication is required to use the MCP operator surface. {AuthenticationGuidance}",
        Data = new McpErrorData
        {
            Code = Codes.Unauthenticated,
            RequiresReauthentication = true
        }
    });

    public static McpJsonRpcError InvalidApiKey() => McpRefusalNextAction.Apply(new McpJsonRpcError
    {
        Code = JsonRpcServerError,
        Message = "The API key was refused: it is invalid, expired or revoked. "
            + "Ask your Honua administrator for a new scoped API key and send it in X-API-Key.",
        Data = new McpErrorData
        {
            Code = Codes.Unauthenticated,
            RequiresReauthentication = true
        }
    });

    public static McpJsonRpcError InvalidToken() => McpRefusalNextAction.Apply(new McpJsonRpcError
    {
        Code = JsonRpcServerError,
        Message = $"The bearer token is invalid, expired, or issued for a different resource. {AuthenticationGuidance}",
        Data = new McpErrorData
        {
            Code = Codes.Unauthenticated,
            RequiresReauthentication = true
        }
    });

    public static McpJsonRpcError SessionPrincipalMismatch() => new()
    {
        Code = JsonRpcServerError,
        Message = "The MCP session is bound to a different principal. Re-initialize to obtain a session for the current identity.",
        Data = new McpErrorData
        {
            Code = Codes.PermissionDenied,
            RequiresReauthentication = true
        }
    };

    public static McpJsonRpcError SessionActorRequired() => new()
    {
        Code = JsonRpcServerError,
        Message = "Authenticated MCP sessions require a durable subject or API-key identity.",
        Data = new McpErrorData
        {
            Code = Codes.PermissionDenied,
            RequiresReauthentication = true
        }
    };

    public static McpJsonRpcError SessionCapacityReached(int retryAfterSeconds, string correlationId) => new()
    {
        Code = JsonRpcServerError,
        Message = "The MCP server is at session capacity. Retry shortly.",
        Data = new McpErrorData
        {
            Code = Codes.Unavailable,
            Retryable = true,
            RetryAfterSeconds = retryAfterSeconds,
            CorrelationId = correlationId,
        }
    };

    public static McpJsonRpcError WithCorrelationId(McpJsonRpcError error, string? correlationId)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (string.IsNullOrWhiteSpace(correlationId))
        {
            return error;
        }

        if (error.Data is null)
        {
            error.Data = new McpErrorData { CorrelationId = correlationId };
        }
        else if (string.IsNullOrWhiteSpace(error.Data.CorrelationId))
        {
            error.Data.CorrelationId = correlationId;
        }

        return error;
    }
}
