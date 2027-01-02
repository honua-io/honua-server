// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Security.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Mrtr;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed partial class PublishedOperationTool : IMcpTool, IMcpInputRequiredTool, IChecksOwnArgumentNames
{
    public const string NamePrefix = "honua_op_";

    public const string AdminNamePrefix = "honua_admin_";

    // Matches the full-catalog publication guard: a published tool accepts secret references,
    // never a plaintext password, token, or api key. secretReference and secretType stay.
    [GeneratedRegex(
        "password|passphrase|secret|credential|token|api[-_]?key|private[-_]?key",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SecretValueInputName();

    // Request routing fields and the preview flag are read from the arguments directly.
    private static readonly string[] RoutingArgumentNames = ["dryRun", "connectionId", "serviceName"];

    private readonly OperationDescriptor _descriptor;
    private readonly string _catalogVersion;
    private readonly ILogger _logger;
    private readonly JsonElement _inputSchema;
    private readonly HashSet<string> _acceptedArgumentNames;

    public PublishedOperationTool(
        OperationDescriptor descriptor,
        string catalogVersion,
        ILogger logger)
    {
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _catalogVersion = catalogVersion ?? string.Empty;
        _logger = logger;
        Name = ProjectName(descriptor.OperationId);
        _inputSchema = BuildInputSchema(
            descriptor.InputSchema.Select(parameter => parameter with
            {
                Name = McpConnectionDiscoveryProjection.InputName(descriptor.OperationId, parameter.Name),
                Title = McpInputDescriptions.Describe(descriptor.OperationId, parameter.Name, parameter.Title)
            }).ToArray(), descriptor.Policy.SupportsDryRun);
        _acceptedArgumentNames = new HashSet<string>(
            descriptor.InputSchema.Select(parameter => McpConnectionDiscoveryProjection.InputName(descriptor.OperationId, parameter.Name)),
            StringComparer.Ordinal);
        // Routing fields stay accepted even when the descriptor does not declare them.
        foreach (var routingName in RoutingArgumentNames)
        {
            _acceptedArgumentNames.Add(routingName);
        }
    }

    public string Name { get; }

    internal bool HasApprovalMapper { get; init; }

    // In-client approval resumes only the proposal-only path; its decision is unchanged.
    public bool Resumes(McpRequestStateKind kind) => kind == McpRequestStateKind.Approval && RequiresProposalSubmission;

    public string WorkflowFamily => _descriptor.Category switch
    {
        "planning" => McpTelemetry.WorkflowFamily.Planning,
        "execution" => McpTelemetry.WorkflowFamily.Execution,
        "results" or "admin" => McpTelemetry.WorkflowFamily.Results,
        _ => McpTelemetry.WorkflowFamily.Lifecycle,
    };

    public McpToolSideEffectClass SideEffectClass =>
        _descriptor.Policy.SideEffectClass == OperationSideEffectClass.ReadOnly
            ? McpToolSideEffectClass.ReadOnly
            : McpToolSideEffectClass.ProposesChange;

    public bool IsDeterministic =>
        _descriptor.Policy.Determinism == OperationDeterminism.Deterministic;

    private bool IsRuntimeDynamic =>
        _descriptor.Policy.Determinism == OperationDeterminism.RuntimeDynamic;

    private bool IsFolderOperation => FolderToolName(_descriptor.OperationId) is not null;

    // Staged imports, admin operations, and control-plane operations require admin authority.
    private bool RequiresAdminAuthorization =>
        IsFolderOperation
        || _descriptor.OperationId.StartsWith("admin.", StringComparison.Ordinal)
        || _descriptor.OperationId.StartsWith("control-plane.", StringComparison.Ordinal)
        || _descriptor.OperationId.StartsWith("dataset.stage.", StringComparison.Ordinal)
        || string.Equals(_descriptor.Category, "admin", StringComparison.OrdinalIgnoreCase)
        || string.Equals(_descriptor.Category, "control-plane", StringComparison.OrdinalIgnoreCase)
        || _descriptor.Policy.BlastRadiusClass == OperationBlastRadiusClass.DeploymentScope;

    private bool RequiresPlatformAdminAuthorization =>
        _descriptor.OperationId.StartsWith("control-plane.", StringComparison.Ordinal)
        || string.Equals(_descriptor.Category, "control-plane", StringComparison.OrdinalIgnoreCase)
        || _descriptor.Policy.BlastRadiusClass == OperationBlastRadiusClass.DeploymentScope;

    private bool RequiresProposalSubmission =>
        _descriptor.ApprovalModel == OperationApprovalModel.OperatorGate
        && (HasApprovalMapper
            || IsFolderOperation
            || _descriptor.OperationId is "admin.api-key.create" or "admin.api-key.revoke"
            || AgentApprovalRule.IsGated(_descriptor.OperationId));

    private bool CanSubmitProposal(HttpContext httpContext) =>
        RequiresProposalSubmission
        || (_descriptor.ApprovalModel == OperationApprovalModel.OperatorGate
            && HasRegisteredApprovalMapper(httpContext));

    private bool HasRegisteredApprovalMapper(HttpContext httpContext)
    {
        var mappers = httpContext.RequestServices?.GetServices<IOperationApprovalRequestMapper>();
        return mappers is not null
            && mappers.Count(mapper => string.Equals(mapper.OperationId, _descriptor.OperationId, StringComparison.Ordinal)) == 1;
    }

    // Deterministic AND read-only invocations are the only ones safe to cache: a
    // cache must never skip a side effect or return a stale AI turn.
    private bool IsCacheable =>
        IsDeterministic
        && _descriptor.Policy.SideEffectClass == OperationSideEffectClass.ReadOnly;

    private static string? FolderToolName(string operationId) => operationId switch
    {
        "folder.list" => "honua_list_folders",
        "folder.create" => "honua_create_folder",
        "folder.update" => "honua_update_folder",
        "folder.delete" => "honua_delete_folder",
        "service.move" => "honua_move_service",
        _ => null
    };

    public static string ProjectName(string operationId)
    {
        if (FolderToolName(operationId) is { } folderToolName) return folderToolName;
        if (operationId == McpConnectionDiscoveryProjection.TablesOperationId)
            return "honua_admin_connection_tables_list";

        if (operationId == McpConnectionDiscoveryProjection.LayersOperationId)
            return "honua_admin_connection_layers_list";

        var isAdminOperation = operationId.StartsWith("admin.", StringComparison.Ordinal);
        var operationName = isAdminOperation ? operationId["admin.".Length..] : operationId;
        var sanitized = new char[operationName.Length];
        for (var i = 0; i < operationName.Length; i++)
        {
            var c = operationName[i];
            sanitized[i] = char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_';
        }

        var prefix = isAdminOperation
            ? AdminNamePrefix
            : NamePrefix;
        return prefix + new string(sanitized);
    }

    public McpToolDescriptor Describe()
    {
        if (McpConnectionDiscoveryProjection.Contains(_descriptor.OperationId))
            return McpConnectionDiscoveryProjection.Describe(_descriptor.OperationId, Name, _inputSchema);

        var readOnly = _descriptor.Policy.SideEffectClass == OperationSideEffectClass.ReadOnly;
        var acceptsLoadMode = _descriptor.InputSchema.Any(static parameter =>
            string.Equals(parameter.Name, "loadMode", StringComparison.OrdinalIgnoreCase));
        var destructive =
            _descriptor.ApprovalModel == OperationApprovalModel.OperatorGate
            || _descriptor.Policy.SideEffectClass == OperationSideEffectClass.DestroysState
            || _descriptor.Policy.BlastRadiusClass == OperationBlastRadiusClass.DeploymentScope
            || acceptsLoadMode;

        var title = _descriptor.Title;
        var annotations = readOnly
            ? McpToolAnnotationSets.ReadOnly(title)
            // Non-read-only descriptors mutate state: idempotent only when they neither
            // destroy state nor reach deployment scope.
            : McpToolAnnotationSets.Write(title, destructive, idempotent: !destructive);

        var determinismNote = IsRuntimeDynamic
            ? (readOnly ? " Reports live runtime status; not cacheable." : string.Empty)
            : IsDeterministic
            ? " AI-free, deterministic: identical inputs yield identical, param-keyed-cached results."
            : " AI-assisted.";

        return new McpToolDescriptor
        {
            Name = Name,
            Title = title,
            Description = _descriptor.Description
                + " Published operation '" + _descriptor.OperationId
                + "'; policy decision point checked every invocation"
                + " (allow / require-approval / dry-run-first / deny)."
                + (RequiresProposalSubmission
                    ? " Submits a proposal only; never mutates. Execution requires one human approval in Console with an interactive sign-in (the requester may approve unless self-approval is disabled)."
                    : string.Empty)
                + determinismNote,
            InputSchema = _inputSchema,
            OutputSchema = McpToolOutputSchemas.OperationToolOutputSchema,
            Annotations = annotations,
        };
    }

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("PublishedOperation");
        McpLog.ToolInvoked(_logger, Name, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await EnsureOperationAuthorizationAsync(httpContext, principal, cancellationToken).ConfigureAwait(false);

        // Before resume, policy, cache or proposal: a misspelled argument must not
        // become a silent no-op proposal that a human is then asked to approve.
        ValidateArgumentNames(arguments);
        if (httpContext.RequestServices.GetService<IRequestSecretReferenceResolver>()?.RefusalFor(
                ReadString(arguments, "secretReference")) is { } secretReferenceRefusal)
        {
            return McpToolHelpers.ErrorResult(new GeoprocessingValidationException(secretReferenceRefusal));
        }

        var dryRun = ReadBool(arguments, "dryRun");
        if (dryRun && !_descriptor.Policy.SupportsDryRun)
        {
            return McpToolHelpers.ErrorResult(new GeoprocessingValidationException(
                $"Operation '{_descriptor.OperationId}' does not support dry-run execution."));
        }

        // Supported previews use normal dispatch so configured preview restrictions
        // still apply. Only mutations are submitted as approval proposals.
        var canSubmitProposal = CanSubmitProposal(httpContext);
        var supportedPreview = canSubmitProposal && dryRun && _descriptor.Policy.SupportsDryRun;
        var proposalOnly = canSubmitProposal && !supportedPreview;
        var requester = new ApprovalRequester(_descriptor.OperationId, McpAuthorizationHelper.ResolveActorId(principal));
        if (proposalOnly && await ApprovalContinuation.TryResumeAsync(httpContext, requester, cancellationToken).ConfigureAwait(false) is { } resumed)
        {
            return resumed;
        }

        if (_descriptor.ApprovalModel == OperationApprovalModel.OperatorGate && !proposalOnly && !supportedPreview)
        {
            // Fail closed: there is no transport-neutral approval proof from the unified
            // runtime to check here. The MCP adapter must not implement an approval lane
            // or invoke an operation that requires one.
            return McpToolHelpers.ErrorResult(new GeoprocessingApprovalRequiredException(
                $"operations/{_descriptor.OperationId}"));
        }

        // The policy context is resolved BEFORE the cache is consulted because it is
        // part of the cache key. A hit still re-checks scope authority and, when a
        // policy decision point is composed, that gate, so a narrowed token cannot
        // reuse an allow cached for a broader token.
        var context = new OperationPolicyContext
        {
            PrincipalId = McpAuthorizationHelper.ResolveActorId(principal),
            TenantId = httpContext.RequestServices.GetService<ITenantContext>()?.TenantId,
            SchemaName = httpContext.RequestServices.GetService<ISchemaContext>()?.CurrentSchema,
            AuthorizationOutcome = "authorized",
            Tier = ResolveTier(httpContext),
            Roles = AgentPrincipal.EffectiveRoles(httpContext),
            ScopeGoverned = OperatorScopeCatalog.IsScopeGoverned(principal),
            RecognizedScopes = OperatorScopeCatalog.CollectRecognizedScopes(principal)
                .OrderBy(scope => scope, StringComparer.Ordinal)
                .ToArray(),
        };

        var parameters = ReadParameters(arguments);
        var connectionId = ReadString(arguments, "connectionId");
        var serviceName = ReadString(arguments, "serviceName");
        var request = new OperationRequest
        {
            OperationId = _descriptor.OperationId,
            ConnectionId = connectionId,
            ServiceName = serviceName,
            Parameters = parameters,
            DryRun = dryRun,
        };

        if (proposalOnly && dryRun)
        {
            return McpToolHelpers.ErrorResult(new GeoprocessingValidationException("Dry-run requests cannot be submitted for approval."));
        }

        if (proposalOnly)
        {
            context = BindProposalIdentity(httpContext, request, context);
        }

        var cacheKey = !proposalOnly && IsCacheable && !dryRun
            ? IPublishedOperationCache.BuildKey(
                _descriptor.OperationId,
                _catalogVersion,
                parameters,
                context,
                connectionId,
                serviceName)
            : null;

        if (cacheKey is not null && OperationScopeMapping.ExceedsScopeAuthority(request, context))
        {
            return OperationResult(ScopeDeniedOutput());
        }

        // Deterministic, read-only cache hit: identical inputs from the identical
        // principal context → identical result, no re-execution. Scope was checked
        // above; a composed policy decision point is checked again before the hit
        // is returned.
        if (cacheKey is not null)
        {
            var cache = httpContext.RequestServices.GetService<IPublishedOperationCache>();
            var hit = cache?.TryGet(cacheKey);
            if (hit is not null)
            {
                var policy = httpContext.RequestServices.GetService<IOperationPolicyDecisionPoint>();
                if (policy is not null)
                {
                    var decision = await policy
                        .EvaluateAsync(_descriptor, request, context, cancellationToken)
                        .ConfigureAwait(false);
                    if (decision.Kind != PolicyDecisionKind.Allow)
                    {
                        return OperationResult(PolicyGateOutput(decision));
                    }
                }

                var envelopeFactory = httpContext.RequestServices.GetService<IOperationEnvelopeFactory>();
                if (envelopeFactory is null || string.IsNullOrWhiteSpace(hit.OperationInstanceId))
                {
                    return OperationResult(Failure("The cached result was not returned because the durable operation envelope runtime is unavailable."));
                }

                var envelope = await envelopeFactory.CompleteCacheHitAsync(
                        _descriptor.OperationId,
                        context,
                        hit.OperationInstanceId,
                        hit.AuditId,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (envelope.Status != OperationHandleStatus.Completed)
                {
                    return OperationResult(Project(envelope, cacheKey));
                }

                return OperationResult(ProjectCacheHit(hit, envelope));
            }
        }

        var invoker = httpContext.RequestServices.GetService<IOperationInvoker>();
        if (invoker is null)
        {
            return McpToolHelpers.ErrorResult(
                new InvalidOperationException("The operations toolset is unavailable (no IOperationInvoker is registered in this composition)."));
        }

        OperationHandle handle;
        if (proposalOnly)
        {
            if (invoker is not IOperationProposalSubmitter proposer)
            {
                return McpToolHelpers.ErrorResult(new InvalidOperationException("The proposal-only operation runtime is unavailable."));
            }
            handle = await proposer.ProposeAsync(request, context, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            handle = await invoker.SubmitAsync(request, context, cancellationToken).ConfigureAwait(false);
        }
        if (McpConnectionDiscoveryProjection.Contains(_descriptor.OperationId))
            return McpConnectionDiscoveryProjection.CreateResult(_descriptor.OperationId, handle);

        var output = Project(handle, cacheKey);

        // Cache only a completed, deterministic, read-only result — never a
        // requires-approval / denied / failed outcome, and never a side effect.
        if (cacheKey is not null && handle.Status == OperationHandleStatus.Completed)
        {
            httpContext.RequestServices.GetService<IPublishedOperationCache>()?.Set(cacheKey, output);
        }

        return (proposalOnly ? ApprovalContinuation.TryRequest(httpContext, handle) : null)
            ?? OperationResult(output);
    }

    private static McpToolsCallResult OperationResult(McpOperationToolOutput output)
    {
        var result = McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpOperationToolOutput);
        result.IsError = string.Equals(output.Status, OperationHandleStatus.Failed.ToString(), StringComparison.Ordinal)
            || string.Equals(output.Status, OperationHandleStatus.Denied.ToString(), StringComparison.Ordinal);
        return result;
    }

    private OperationPolicyContext BindProposalIdentity(HttpContext httpContext, OperationRequest request, OperationPolicyContext context)
    {
        if (!httpContext.Request.Headers.TryGetValue("Idempotency-Key", out var values)) return context;
        var key = values.Count == 1 ? values[0] : null;
        if (key is not { Length: > 0 and <= 128 } || key.Any(c => c is < '!' or > '~'))
            throw new GeoprocessingValidationException("Idempotency-Key must be one bounded printable value.");

        // The canonical proposal runtime owns mode/actor/tenant scoping and the full
        // typed request fingerprint. This adapter adds only its discovery-version binding.
        return context with
        {
            IdempotencyKey = key,
            IdempotencyRequestHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_catalogVersion))),
        };
    }

    private async Task EnsureOperationAuthorizationAsync(
        HttpContext httpContext,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        if (!RequiresAdminAuthorization)
        {
            return;
        }

        if (!await OperationAdminAuthorization.IsAuthorizedAsync(
                httpContext,
                principal,
                _descriptor.Policy.SideEffectClass,
                cancellationToken).ConfigureAwait(false))
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "Caller is not authorized to invoke admin operations.");
        }

        if (RequiresPlatformAdminAuthorization)
        {
            var tenantOptions = httpContext.RequestServices.GetService<IOptions<TenantContextOptions>>()?.Value;
            if (!PlatformAdminAuthorization.IsAuthorized(principal, tenantOptions))
            {
                var operation = OperationScopeMapping.TryResolve(
                    new OperationRequest { OperationId = _descriptor.OperationId },
                    out var resolvedOperation)
                    ? resolvedOperation
                    : (OperatorOperation?)null;
                throw new GeoprocessingAuthorizationException(
                    requiresAuthentication: false,
                    message: "Platform administration requires a platform administrator when multi-tenancy is enabled.",
                    resourceType: OperatorResourceType.Deployment,
                    operation: operation,
                    policyCode: "platform_admin_required");
            }
        }
    }

    private McpOperationToolOutput ScopeDeniedOutput()
    {
        var now = DateTimeOffset.UtcNow;
        return Project(new OperationHandle
        {
            OperationInstanceId = $"opinst-{Guid.NewGuid():N}",
            OperationId = _descriptor.OperationId,
            CorrelationId = $"corr-{Guid.NewGuid():N}",
            Status = OperationHandleStatus.Denied,
            PolicyDecision = PolicyDecisionKind.Deny,
            AuthorizationOutcome = OperationAuthorizationOutcomes.ScopeDeniedBeforeAcceptance,
            CreatedAt = now,
            UpdatedAt = now,
            Reason = "Operation exceeds the caller's OAuth scope authority.",
        }, cacheKey: null);
    }

    private McpOperationToolOutput PolicyGateOutput(PolicyDecision decision)
    {
        var now = DateTimeOffset.UtcNow;
        var status = decision.Kind switch
        {
            PolicyDecisionKind.RequireApproval => OperationHandleStatus.RequiresApproval,
            PolicyDecisionKind.DryRunFirst => OperationHandleStatus.DryRunRequired,
            PolicyDecisionKind.Deny => OperationHandleStatus.Denied,
            _ => OperationHandleStatus.Failed,
        };
        return Project(new OperationHandle
        {
            OperationInstanceId = $"opinst-{Guid.NewGuid():N}",
            OperationId = _descriptor.OperationId,
            CorrelationId = $"corr-{Guid.NewGuid():N}",
            Status = status,
            PolicyDecision = decision.Kind,
            CreatedAt = now,
            UpdatedAt = now,
            Reason = decision.Reason ?? decision.Kind.ToString(),
        }, cacheKey: null);
    }

    private McpOperationToolOutput Project(OperationHandle handle, string? cacheKey) => new()
    {
        Status = handle.Status.ToString(),
        RequiresApproval = handle.Status == OperationHandleStatus.RequiresApproval,
        Deterministic = IsDeterministic,
        CacheHit = false,
        CacheKey = cacheKey,
        OperationId = handle.OperationId,
        OperationInstanceId = handle.OperationInstanceId,
        HandleId = handle.HandleId,
        ProposalId = handle.ProposalId,
        CorrelationId = handle.CorrelationId,
        AuditId = handle.AuditId,
        CreatedAt = handle.CreatedAt,
        UpdatedAt = handle.UpdatedAt,
        AuthorizationOutcome = handle.AuthorizationOutcome,
        PolicyOutcome = handle.PolicyDecision?.ToString(),
        JobId = handle.JobId,
        ApprovalLane = handle.ApprovalLane,
        MetadataRevision = handle.MetadataRevision,
        Summary = handle.Result?.Summary,
        Message = handle.Reason,
        Details = handle.Result?.Details ?? new Dictionary<string, string>(StringComparer.Ordinal),
        ResourceIds = handle.ResourceIds,
        EvidenceRefs = handle.EvidenceRefs,
    };

    private static McpOperationToolOutput ProjectCacheHit(McpOperationToolOutput payload, OperationHandle envelope) => new()
    {
        Status = envelope.Status.ToString(),
        RequiresApproval = false,
        Deterministic = payload.Deterministic,
        CacheHit = true,
        CacheKey = payload.CacheKey,
        OperationId = envelope.OperationId,
        OperationInstanceId = envelope.OperationInstanceId,
        HandleId = envelope.HandleId,
        CorrelationId = envelope.CorrelationId,
        AuditId = envelope.AuditId,
        CreatedAt = envelope.CreatedAt,
        UpdatedAt = envelope.UpdatedAt,
        AuthorizationOutcome = envelope.AuthorizationOutcome,
        PolicyOutcome = payload.PolicyOutcome,
        Summary = payload.Summary,
        Message = payload.Message,
        Details = new Dictionary<string, string>(payload.Details, StringComparer.Ordinal),
        ResourceIds = new Dictionary<string, string>(payload.ResourceIds, StringComparer.Ordinal),
        EvidenceRefs = envelope.EvidenceRefs,
    };

    private McpOperationToolOutput Failure(string message) => new()
    {
        Status = OperationHandleStatus.Failed.ToString(),
        OperationId = _descriptor.OperationId,
        Deterministic = IsDeterministic,
        Message = message,
    };

    private static string? ResolveTier(HttpContext httpContext)
    {
        // Tier is resolved from the running edition so the policy decision point can
        // apply tier-aware rules. Resolved leniently: a host without licensing wired
        // (a lightweight test host) leaves the tier null, i.e. Community pass-through.
        var licensing = httpContext.RequestServices.GetService<ILicenseEntitlementService>();
        return licensing?.GetSnapshot().Edition.ToString().ToLowerInvariant();
    }

    private void ValidateArgumentNames(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } supplied)
        {
            return;
        }

        // The operation descriptor can accept plaintext credentials for other transports.
        // MCP advertises references only, so reject hidden secret fields before dispatch
        // rather than letting a manually constructed tools/call bypass that contract.
        // This check runs first so its message stays specific and never echoes a value.
        if (supplied.EnumerateObject().Any(property => IsSecretValueInput(property.Name)))
        {
            throw new GeoprocessingValidationException(
                "Inline credentials are not accepted by published MCP tools; use a secretReference.");
        }

        var unknown = supplied.EnumerateObject()
            .Select(property => property.Name)
            .Where(name => !_acceptedArgumentNames.Contains(name))
            .ToArray();
        if (unknown.Length > 0)
        {
            throw McpDeclaredArgumentGuard.Refusal(Name, unknown);
        }
    }

    private Dictionary<string, string?> ReadParameters(JsonElement? arguments)
    {
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal);
        // codeql[cs/linq/missed-where]: copies only arguments the caller actually supplied
        foreach (var parameter in _descriptor.InputSchema)
        {
            var inputName = McpConnectionDiscoveryProjection.InputName(_descriptor.OperationId, parameter.Name);
            if (arguments is { ValueKind: JsonValueKind.Object } args && args.TryGetProperty(inputName, out _))
            {
                parameters[parameter.Name] = ReadString(arguments, inputName);
            }
        }

        return parameters;
    }

    private static string? ReadString(JsonElement? arguments, string name)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } args
            || !args.TryGetProperty(name, out var property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => null,
            _ => property.GetRawText(),
        };
    }

    private static bool ReadBool(JsonElement? arguments, string name)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } args
            || !args.TryGetProperty(name, out var property))
        {
            return false;
        }

        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(property.GetString(), out var parsed) => parsed,
            _ => throw new GeoprocessingValidationException($"Argument '{name}' must be a boolean."),
        };
    }

    // Builds JSON Schema from the descriptor's AOT-safe constrained schema model.
    private static JsonElement BuildInputSchema(IReadOnlyList<OperationParameterDescriptor> parameters, bool supportsDryRun)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "object");

            writer.WriteStartObject("properties");
            foreach (var parameter in parameters)
            {
                if (IsSecretValueInput(parameter.Name))
                {
                    continue;
                }

                writer.WriteStartObject(parameter.Name);
                WriteSchema(writer, parameter.Schema, parameter.Title);

                writer.WriteEndObject();
            }
            if (supportsDryRun)
            {
                writer.WriteStartObject("dryRun");
                writer.WriteString("type", "boolean");
                writer.WriteString("description", "Execute the operation as a dry run without committing side effects.");
                writer.WriteEndObject();
            }

            writer.WriteEndObject();

            writer.WriteStartArray("required");
            foreach (var parameter in parameters.Where(parameter => parameter.Required && !IsSecretValueInput(parameter.Name)))
            {
                writer.WriteStringValue(parameter.Name);
            }

            writer.WriteEndArray();
            // Calls with undeclared arguments are refused (-32602), so say so up front.
            writer.WriteBoolean("additionalProperties", false);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static bool IsSecretValueInput(string name) =>
        SecretValueInputName().IsMatch(name)
        && !name.EndsWith("Reference", StringComparison.Ordinal)
        && !name.EndsWith("Type", StringComparison.Ordinal);

    private static void WriteSchema(Utf8JsonWriter writer, Honua.Core.Features.WorkflowPackages.Domain.WorkflowSchemaDefinition schema, string? description = null)
    {
        var schemaDescription = string.IsNullOrWhiteSpace(description) ? schema.Description : description;
        if (!string.IsNullOrWhiteSpace(schemaDescription)) writer.WriteString("description", schemaDescription);
        var type = schema.Type switch
        {
            Honua.Core.Features.WorkflowPackages.Domain.WorkflowSchemaValueType.WholeNumber => "integer",
            Honua.Core.Features.WorkflowPackages.Domain.WorkflowSchemaValueType.DecimalNumber => "number",
            Honua.Core.Features.WorkflowPackages.Domain.WorkflowSchemaValueType.Flag => "boolean",
            Honua.Core.Features.WorkflowPackages.Domain.WorkflowSchemaValueType.List => "array",
            Honua.Core.Features.WorkflowPackages.Domain.WorkflowSchemaValueType.Structured => "object",
            _ => "string"
        };
        if (schema.AllowsNull)
        {
            writer.WriteStartArray("type");
            writer.WriteStringValue(type);
            writer.WriteStringValue("null");
            writer.WriteEndArray();
        }
        else
        {
            writer.WriteString("type", type);
        }
        if (!string.IsNullOrWhiteSpace(schema.Format)) writer.WriteString("format", schema.Format);
        if (schema.Minimum is { } minimum) writer.WriteNumber("minimum", minimum);
        if (schema.EnumValues.Count > 0)
        {
            writer.WriteStartArray("enum");
            foreach (var value in schema.EnumValues) writer.WriteStringValue(value);
            writer.WriteEndArray();
        }
        if (schema.Items is not null)
        {
            writer.WriteStartObject("items");
            WriteSchema(writer, schema.Items);
            writer.WriteEndObject();
        }
        if (schema.Properties.Count > 0)
        {
            writer.WriteStartObject("properties");
            foreach (var property in schema.Properties)
            {
                writer.WriteStartObject(property.Key);
                WriteSchema(writer, property.Value);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        if (schema.RequiredProperties.Count > 0)
        {
            writer.WriteStartArray("required");
            foreach (var property in schema.RequiredProperties) writer.WriteStringValue(property);
            writer.WriteEndArray();
        }
    }
}
