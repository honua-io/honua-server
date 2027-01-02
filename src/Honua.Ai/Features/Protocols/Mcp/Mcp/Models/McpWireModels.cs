// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Ai.Protocols.Mcp.Models;

internal sealed class McpJsonRpcRequest
{
    [JsonPropertyName("jsonrpc")]
    public string? JsonRpc { get; set; }

    [JsonPropertyName("id")]
    public JsonElement? Id { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("params")]
    public JsonElement? Params { get; set; }
}

internal sealed class McpJsonRpcResponse
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; set; } = "2.0";

    [JsonPropertyName("id")]
    public JsonElement? Id { get; set; }

    [JsonPropertyName("result")]
    public JsonElement? Result { get; set; }

    [JsonPropertyName("error")]
    public McpJsonRpcError? Error { get; set; }
}

internal sealed class McpJsonRpcError
{
    [JsonPropertyName("code")]
    public int Code { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("data")]
    public McpErrorData? Data { get; set; }
}

internal sealed class McpErrorData
{
    [JsonPropertyName("supported")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Supported { get; set; }

    [JsonPropertyName("requested")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Requested { get; set; }

    [JsonPropertyName("dataTrust")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataTrust { get; set; }

    // The reason a failure gave, which can quote stored text, so it travels as marked data and not as the message.
    [JsonPropertyName("detail")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; set; }

    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("requiresReauthentication")]
    public bool? RequiresReauthentication { get; set; }

    [JsonPropertyName("approvalRequired")]
    public bool? ApprovalRequired { get; set; }

    // What the caller can do next, in plain words: the grant to request, the proposal to wait on,
    // the argument to correct. Set for every refusal the shared mapper produces.
    [JsonPropertyName("nextAction")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextAction { get; set; }

    [JsonPropertyName("policyRef")]
    public string? PolicyRef { get; set; }

    [JsonPropertyName("studioAuthorizationCode")]
    public string? StudioAuthorizationCode { get; set; }

    [JsonPropertyName("proposalId")]
    public string? ProposalId { get; set; }

    [JsonPropertyName("resourceUri")]
    public string? ResourceUri { get; set; }

    [JsonPropertyName("conflictingJobId")]
    public string? ConflictingJobId { get; set; }

    [JsonPropertyName("currentGeneration")]
    public long? CurrentGeneration { get; set; }

    [JsonPropertyName("retryable")]
    public bool? Retryable { get; set; }

    [JsonPropertyName("retryAfterSeconds")]
    public int? RetryAfterSeconds { get; set; }

    [JsonPropertyName("correlationId")]
    public string? CorrelationId { get; set; }

    [JsonPropertyName("exceptionType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExceptionType { get; set; }

    [JsonPropertyName("missingDependency")]
    public string? MissingDependency { get; set; }

    [JsonPropertyName("capability")]
    public string? Capability { get; set; }

    [JsonPropertyName("missingEntitlement")]
    public string? MissingEntitlement { get; set; }

    [JsonPropertyName("remediation")]
    public string? Remediation { get; set; }

    [JsonPropertyName("remediationRef")]
    public string? RemediationRef { get; set; }

    [JsonPropertyName("violations")]
    public IReadOnlyList<McpValidationViolation>? Violations { get; set; }
}

internal sealed class McpValidationViolation
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("fieldPath")]
    public string? FieldPath { get; set; }
}

internal sealed class McpJsonRpcNotification
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; set; } = "2.0";

    [JsonPropertyName("method")]
    public string Method { get; set; } = string.Empty;

    [JsonPropertyName("params")]
    public JsonElement? Params { get; set; }
}

// notifications/message params (MCP logging utility); data is the structured payload.
internal sealed class McpLogMessageParams
{
    [JsonPropertyName("level")]
    public string Level { get; set; } = string.Empty;

    [JsonPropertyName("logger")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Logger { get; set; }

    [JsonPropertyName("data")]
    public JsonElement Data { get; set; }
}

internal sealed class McpSetLevelParams
{
    [JsonPropertyName("level")]
    public string? Level { get; set; }
}

// -----------------------------------------------------------------------
// MCP protocol payloads
// -----------------------------------------------------------------------

internal sealed class McpInitializeParams
{
    [JsonPropertyName("protocolVersion")]
    public string? ProtocolVersion { get; set; }

    [JsonPropertyName("capabilities")]
    public JsonElement? Capabilities { get; set; }

    [JsonPropertyName("clientInfo")]
    public McpClientInfo? ClientInfo { get; set; }
}

internal sealed class McpClientInfo
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }
}

internal sealed class McpInitializeResult
{
    [JsonPropertyName("protocolVersion")]
    public string ProtocolVersion { get; set; } = string.Empty;

    [JsonPropertyName("capabilities")]
    public McpServerCapabilities Capabilities { get; set; } = new();

    [JsonPropertyName("serverInfo")]
    public McpServerInfo ServerInfo { get; set; } = new();

    [JsonPropertyName("instructions")]
    public required string Instructions { get; init; }

    [JsonPropertyName("_meta")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public McpInitializeResultMeta? Meta { get; set; }
}

internal sealed class McpInitializeResultMeta
{
    [JsonPropertyName("honua.io/session-mode")]
    public string SessionMode { get; set; } = string.Empty;
}

internal sealed class McpServerCapabilities
{
    [JsonPropertyName("extensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? Extensions { get; set; }

    [JsonPropertyName("tools")]
    public McpCapabilityFlag Tools { get; set; } = new();

    [JsonPropertyName("resources")]
    public McpCapabilityFlag Resources { get; set; } = new();

    [JsonPropertyName("prompts")]
    public McpCapabilityFlag Prompts { get; set; } = new();

    // Present ({}) only while the server-initiated stream can carry notifications/message.
    [JsonPropertyName("logging")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public McpEmptyCapability? Logging { get; set; }
}

internal sealed class McpEmptyCapability;

internal sealed class McpCapabilityFlag
{
    [JsonPropertyName("listChanged")]
    public bool ListChanged { get; set; }
}

internal sealed class McpServerInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "honua.operator.mcp";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "v1";
}

internal sealed class McpListParams
{
    [JsonPropertyName("cursor")]
    public string? Cursor { get; set; }
}

internal sealed class McpToolsListResult
{
    [JsonPropertyName("tools")]
    public IReadOnlyList<McpToolDescriptor> Tools { get; set; } = [];

    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; set; }
}

internal sealed class McpToolDescriptor
{
    private JsonElement? _outputSchema;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("inputSchema")]
    public JsonElement InputSchema { get; set; }

    [JsonPropertyName("outputSchema")]
    public JsonElement? OutputSchema
    {
        get => _outputSchema;
        set => _outputSchema = value is null
            ? null
            : Tools.McpToolOutputSchemas.IncludeErrorEnvelope(value.Value);
    }

    [JsonPropertyName("annotations")]
    public McpToolAnnotations? Annotations { get; set; }

    [JsonPropertyName("_meta")]
    public JsonElement? Meta { get; set; }
}

internal sealed class McpToolAnnotations
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("readOnlyHint")]
    public bool? ReadOnlyHint { get; set; }

    [JsonPropertyName("destructiveHint")]
    public bool? DestructiveHint { get; set; }

    [JsonPropertyName("idempotentHint")]
    public bool? IdempotentHint { get; set; }

    [JsonPropertyName("openWorldHint")]
    public bool? OpenWorldHint { get; set; }
}

internal sealed class McpToolsCallParams
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("arguments")]
    public JsonElement? Arguments { get; set; }

    [JsonPropertyName("_meta")]
    public JsonElement? Meta { get; set; }

    // MRTR retry fields (SEP-2322); only modern requests may carry them.
    [JsonPropertyName("inputResponses")]
    public JsonElement InputResponses { get; set; }

    [JsonPropertyName("requestState")]
    public JsonElement RequestState { get; set; }
}

internal sealed class McpToolsCallResult
{
    [JsonPropertyName("content")]
    public IReadOnlyList<McpContentBlock> Content { get; set; } = [];

    [JsonPropertyName("isError")]
    public bool IsError { get; set; }

    [JsonPropertyName("structuredContent")]
    public JsonElement? StructuredContent { get; set; }

    [JsonPropertyName("_meta")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public McpDataTrustMeta? Meta { get; init; }

    // Set only by McpRequestContinuation; the dispatcher writes it as an input_required result.
    [JsonIgnore]
    public Mrtr.McpInputRequired? InputRequired { get; init; }
}

internal sealed class McpContentBlock
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "text";

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("data")]
    public string? Data { get; set; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; set; }

    [JsonPropertyName("uri")]
    public string? Uri { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

internal sealed class McpResourcesListResult
{
    [JsonPropertyName("resources")]
    public IReadOnlyList<McpResourceDescriptor> Resources { get; set; } = [];

    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; set; }
}

internal sealed class McpResourceDescriptor
{
    [JsonPropertyName("uri")]
    public string Uri { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("mimeType")]
    public string MimeType { get; set; } = "application/json";
}

internal sealed class McpResourceTemplatesListResult
{
    [JsonPropertyName("resourceTemplates")]
    public IReadOnlyList<McpResourceTemplateDescriptor> ResourceTemplates { get; set; } = [];

    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; set; }
}

internal sealed class McpResourceTemplateDescriptor
{
    [JsonPropertyName("uriTemplate")]
    public string UriTemplate { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("mimeType")]
    public string MimeType { get; set; } = "application/json";
}

internal sealed class McpResourcesReadParams
{
    [JsonPropertyName("uri")]
    public string? Uri { get; set; }

    [JsonPropertyName("cursor")]
    public string? Cursor { get; set; }

    [JsonPropertyName("maxChars")]
    public int? MaxChars { get; set; }
}

internal sealed class McpResourcesReadResult
{
    [JsonPropertyName("contents")]
    public IReadOnlyList<McpResourceContent> Contents { get; set; } = [];

    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; set; }
}

internal sealed class McpResourceContent
{
    [JsonPropertyName("uri")]
    public string Uri { get; set; } = string.Empty;

    [JsonPropertyName("mimeType")]
    public string MimeType { get; set; } = "application/json";

    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    [JsonPropertyName("blob")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Blob { get; set; }

    [JsonPropertyName("_meta")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public McpDataTrustMeta? Meta { get; set; }
}

internal sealed class McpDataTrustMeta
{
    [JsonPropertyName("dataTrust")]
    public required string DataTrust { get; init; }

    [JsonPropertyName("boundary")]
    public required string Boundary { get; init; }
}

// -----------------------------------------------------------------------
// MCP prompts (prompts/list, prompts/get)
// -----------------------------------------------------------------------

internal sealed class McpPromptsListResult
{
    [JsonPropertyName("prompts")]
    public IReadOnlyList<McpPromptDescriptor> Prompts { get; set; } = [];

    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; set; }
}

internal sealed class McpPromptDescriptor
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("arguments")]
    public IReadOnlyList<McpPromptArgument> Arguments { get; set; } = [];
}

internal sealed class McpPromptArgument
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("required")]
    public bool Required { get; set; }
}

internal sealed class McpPromptsGetParams
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("arguments")]
    public Dictionary<string, string>? Arguments { get; set; }
}

internal sealed class McpPromptGetResult
{
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("messages")]
    public IReadOnlyList<McpPromptMessage> Messages { get; set; } = [];
}

internal sealed class McpPromptMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = "user";

    [JsonPropertyName("content")]
    public McpContentBlock Content { get; set; } = new();
}
