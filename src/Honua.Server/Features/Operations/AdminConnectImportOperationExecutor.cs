// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.RateLimiting;

namespace Honua.Server.Features.Operations;

internal sealed class AdminConnectImportDependencies
{
    public required IHttpClientFactory HttpClientFactory { get; init; }

    public required IHttpContextAccessor HttpContextAccessor { get; init; }

    public required IAdminApiKeyStore AdminApiKeyStore { get; init; }

    public required TimeProvider Clock { get; init; }

    public required OperationLineageAttestationStore LineageAttestationStore { get; init; }

    public required IRequestSecretReferenceResolver SecretReferences { get; init; }

    public IImportJobService? ImportJobs { get; init; }
}

internal sealed class AdminConnectImportOperationExecutor(
    AdminConnectImportOperationCatalog.Definition definition,
    AdminConnectImportDependencies dependencies) : IOperationExecutor, IOperationDryRunExecutor
{
    public const string HttpClientName = "admin-connect-import-operation-loopback";
    public string OperationId => definition.OperationId;

    public Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var descriptor = AdminConnectImportOperationCatalog.Descriptors.Single(item => item.OperationId == OperationId);
        var routeNames = RouteNames(definition.Path);
        if (definition.SupportsDryRun && !string.IsNullOrWhiteSpace(definition.DryRunPath))
        {
            routeNames.UnionWith(RouteNames(definition.DryRunPath));
        }

        var missing = descriptor.InputSchema.Where(static parameter => parameter.Required)
            .Where(parameter => !request.Parameters.TryGetValue(parameter.Name, out var value) || string.IsNullOrWhiteSpace(value))
            .Select(parameter => $"Required parameter '{parameter.Name}' is missing.").ToArray();
        var messages = missing.ToList();
        foreach (var routeName in routeNames)
        {
            if (request.Parameters.TryGetValue(routeName, out var routeValue) && !string.IsNullOrWhiteSpace(routeValue)
                && AdminOperationRequestValidator.RouteError(routeName, routeValue) is { } routeError)
            {
                messages.Add(routeError);
            }
        }
        // Read-only connection tests take the same credential body as create/update. An inline
        // password is rejected there too; callers pass secretReference instead.
        // The check is case-insensitive so "Password" cannot bypass the ordinal dictionary lookup.
        if (AdminConnectImportApprovalPayload.HasInlinePassword(request.Parameters))
        {
            messages.Add("Inline passwords cannot be persisted for approval; use secretReference.");
        }
        var secretReference = request.Parameters
            .FirstOrDefault(static pair => string.Equals(pair.Key, "secretReference", StringComparison.OrdinalIgnoreCase)).Value;
        if (dependencies.SecretReferences.RefusalFor(secretReference) is { } refusal)
        {
            messages.Add(refusal);
        }
        if (request.Parameters.TryGetValue("file", out var encodedFile) && !string.IsNullOrWhiteSpace(encodedFile))
        {
            try { _ = Convert.FromBase64String(encodedFile); }
            catch (FormatException) { messages.Add("The file parameter must be base64-encoded binary content."); }
        }
        return Task.FromResult(new OperationValidation { IsValid = messages.Count == 0, Status = messages.Count == 0 ? "valid" : "invalid", Messages = messages });
    }

    public async Task<OperationHandle> SubmitAsync(OperationRequest request, OperationPolicyContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var current = dependencies.HttpContextAccessor.HttpContext ?? throw new InvalidOperationException("Admin operations require an active authenticated request.");
        var template = request.DryRun && definition.SupportsDryRun ? definition.DryRunPath! : definition.Path;
        var routeNames = RouteNames(template);
        var path = AdminOperationRequestValidator.BindPath(request, template);
        var queryNames = AdminConnectImportOperationCatalog.QueryParametersFor(OperationId);
        var query = request.Parameters
            .Where(pair => !routeNames.Contains(pair.Key)
                && pair.Value is not null
                && (definition.Method == HttpMethod.Get || queryNames.Contains(pair.Key)))
            .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!)}")
            .ToArray();
        var localPort = current.Connection.LocalPort;
        if (localPort <= 0)
            throw new InvalidOperationException("Admin operation replay requires a local server port.");
        var scheme = current.Features.Get<Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature>() is null
            ? Uri.UriSchemeHttp : Uri.UriSchemeHttps;
        var uri = new UriBuilder(scheme, IPAddress.Loopback.ToString(), localPort, $"/api/v1/admin{path}")
        {
            Query = string.Join('&', query)
        }.Uri;
        AdminOperationRequestValidator.EnsureNormalizedLoopbackPathMatchesTemplate($"/api/v1/admin{template}", uri);
        using var message = new HttpRequestMessage(definition.Method, uri);
        message.Headers.Host = current.Request.Host.Value;
        // The replay reads the caller's isolated test schema; hosts honor the header only with HONUA_TEST_SCHEMA_HEADERS on.
        CopyHeader(current, message, "X-Honua-Test-Schema");
        AdminOperationLoopbackTls.PinServedCertificate(message, current);
        var authorizedUrlImport = (OperationId is "admin.import.upload-url" or "admin.import.upload-object") &&
            current.User.Identity?.IsAuthenticated == true &&
            !string.IsNullOrWhiteSpace(context.OperationInstanceId) &&
            !string.IsNullOrWhiteSpace(context.AuditId) &&
            TryResolveImportLoadMode(request, out var importLoadMode) &&
            await ImportAdminAuthorization.IsAuthorizedAsync(
                new ImportAuthorizationRequest(current, current.User, importLoadMode),
                cancellationToken).ConfigureAwait(false);
        AdminApiKeyRecord? executionCredential = null;
        if (!string.IsNullOrWhiteSpace(context.ApprovedProposalId) || authorizedUrlImport)
        {
            var issued = await dependencies.AdminApiKeyStore.CreateAsync(
                authorizedUrlImport ? $"import-operation:{context.OperationInstanceId}" : $"approved-operation:{context.ApprovedProposalId}",
                AdminApiKeyPermission.CreateApprovedOperationGrants(definition.Method.Method, uri.AbsolutePath, context.TenantId),
                dependencies.Clock.GetUtcNow().AddMinutes(5),
                context.PrincipalId,
                cancellationToken).ConfigureAwait(false);
            executionCredential = issued.Record;
            message.Headers.TryAddWithoutValidation("X-API-Key", issued.Key);
            if (!string.IsNullOrWhiteSpace(context.TenantId))
                message.Headers.TryAddWithoutValidation("X-Honua-Tenant", context.TenantId);
        }
        else if (definition.SideEffect == OperationSideEffectClass.ReadOnly
            && !AdminApiKeyPermission.IsSafeMethod(definition.Method.Method)
            && !AdminApiKeyPermission.IsAuthorized(current.User, definition.Method.Method, uri.AbsolutePath))
        {
            // A read-scoped caller is authorized for the semantic read, but the Admin route is POST
            // and would reject admin:read. Mint a single-use credential for this exact route instead
            // of forwarding a key that cannot call it, and do not widen that credential to other routes.
            var issued = await dependencies.AdminApiKeyStore.CreateAsync(
                $"read-operation:{OperationId}",
                AdminApiKeyPermission.CreateApprovedOperationGrants(definition.Method.Method, uri.AbsolutePath, context.TenantId),
                dependencies.Clock.GetUtcNow().AddMinutes(5),
                context.PrincipalId,
                cancellationToken).ConfigureAwait(false);
            executionCredential = issued.Record;
            message.Headers.TryAddWithoutValidation("X-API-Key", issued.Key);
            if (!string.IsNullOrWhiteSpace(context.TenantId))
                message.Headers.TryAddWithoutValidation("X-Honua-Tenant", context.TenantId);
        }
        else
        {
            if (current.Request.Headers.Authorization is { Count: > 0 } authorization)
                message.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization.ToString());
            CopyHeader(current, message, "X-API-Key");
            CopyHeader(current, message, "X-Honua-Tenant");
        }
        HttpResponseMessage response;
        try
        {
            var admission = authorizedUrlImport && executionCredential is not null &&
                current.Features.Get<RateLimitAdmission>() is not null
                ? new OperationLoopbackAdmission(executionCredential.Id, definition.Method.Method, uri.AbsolutePath, context.TenantId)
                : null;
            OperationLineageHeaders.Apply(
                message, new OperationLoopbackHop(context, current) { Admission = admission }, dependencies.LineageAttestationStore);
            if (definition.Method != HttpMethod.Get && definition.Method != HttpMethod.Delete)
            {
                var bodyExcluded = new HashSet<string>(routeNames, StringComparer.Ordinal);
                bodyExcluded.UnionWith(queryNames);
                message.Content = definition.ContentType == "multipart/form-data" ? BuildMultipart(request, bodyExcluded) : BuildJson(request, bodyExcluded, OperationId);
            }
            response = await dependencies.HttpClientFactory.CreateClient(HttpClientName).SendAsync(message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (executionCredential is not null)
                await ApprovedOperationCredentialRevocation.RevokeAsync(
                    dependencies.AdminApiKeyStore, executionCredential.Id).ConfigureAwait(false);
        }
        using (response)
        {
            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return BuildOperationHandle(new LoopbackOutcome(response, current, payload), context);
        }
    }

    private OperationHandle BuildOperationHandle(LoopbackOutcome outcome, OperationPolicyContext context)
    {
        var (response, current, payload) = outcome;
        var now = dependencies.Clock.GetUtcNow();
        var instanceId = context.OperationInstanceId ?? $"opinst-{Guid.NewGuid():N}";
        var correlationId = context.CorrelationId ?? $"corr-{Guid.NewGuid():N}";
        var queued = response.StatusCode == HttpStatusCode.Accepted;
        var resources = queued ? ReadQueuedResources(payload) : new Dictionary<string, string>(StringComparer.Ordinal);
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["statusCode"] = ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["response"] = payload
        };
        if (!response.IsSuccessStatusCode)
        {
            AdminLoopbackRetryability.Apply(response, current, details);
        }

        return new OperationHandle
        {
            OperationInstanceId = instanceId,
            OperationId = OperationId,
            CorrelationId = correlationId,
            Status = queued ? OperationHandleStatus.Queued : response.IsSuccessStatusCode ? OperationHandleStatus.Completed : OperationHandleStatus.Failed,
            JobId = resources.GetValueOrDefault("jobId"),
            ResourceIds = resources,
            CreatedAt = now,
            UpdatedAt = now,
            Reason = response.IsSuccessStatusCode ? null : AdminApiFailureReason.Describe(context, $"Admin API returned HTTP {(int)response.StatusCode} ({response.StatusCode})", payload),
            Result = new OperationResultSummary
            {
                Summary = $"{definition.Title} {(queued ? "queued" : response.IsSuccessStatusCode ? "completed" : "failed")}.",
                Details = details
            }
        };
    }

    private readonly record struct LoopbackOutcome(HttpResponseMessage Response, HttpContext Current, string Payload);

    public async Task<OperationStatus> GetStatusAsync(OperationHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        var status = handle.Status;
        var reason = handle.Reason;
        if (handle.Status is OperationHandleStatus.Queued or OperationHandleStatus.Running &&
            dependencies.ImportJobs is not null)
        {
            if (string.IsNullOrWhiteSpace(handle.JobId))
            {
                status = OperationHandleStatus.Indeterminate;
                reason = "Queued import did not record a job id.";
            }
            else
            {
                var progress = await dependencies.ImportJobs.GetProgressAsync(handle.JobId, cancellationToken).ConfigureAwait(false);
                if (progress is null)
                {
                    status = OperationHandleStatus.Indeterminate;
                    reason = "Queued import job is no longer present.";
                }
                else
                {
                    status = progress.Status switch
                    {
                        ImportStatus.Completed => OperationHandleStatus.Completed,
                        ImportStatus.Failed => OperationHandleStatus.Failed,
                        ImportStatus.Cancelled => OperationHandleStatus.Cancelled,
                        ImportStatus.Processing => OperationHandleStatus.Running,
                        ImportStatus.Queued => OperationHandleStatus.Queued,
                        _ => OperationHandleStatus.Indeterminate,
                    };
                    if (progress.Status == ImportStatus.Failed)
                    {
                        reason = ImportSourceValues.DescribeFailure(progress.ErrorCode);
                    }
                }
            }
        }

        return new OperationStatus
        {
            OperationInstanceId = handle.OperationInstanceId,
            OperationId = OperationId,
            CorrelationId = handle.CorrelationId,
            AuditId = handle.AuditId,
            ProposalId = handle.ProposalId,
            CreatedAt = handle.CreatedAt,
            UpdatedAt = handle.UpdatedAt,
            AuthorizationOutcome = handle.AuthorizationOutcome,
            PolicyDecision = handle.PolicyDecision,
            Status = status,
            Result = handle.Result,
            JobId = handle.JobId,
            ApprovalLane = handle.ApprovalLane,
            MetadataRevision = handle.MetadataRevision,
            Reason = reason,
            ResourceIds = handle.ResourceIds,
            EvidenceRefs = handle.EvidenceRefs,
        };
    }

    private static HashSet<string> RouteNames(string path) => path.Split('/').Where(static segment => segment.StartsWith('{') && segment.EndsWith('}')).Select(static segment => segment[1..^1]).ToHashSet(StringComparer.Ordinal);
    private static void CopyHeader(HttpContext current, HttpRequestMessage message, string name) { if (current.Request.Headers.TryGetValue(name, out var values) && values.Count > 0) message.Headers.TryAddWithoutValidation(name, values.ToArray()); }

    internal static StringContent BuildJson(OperationRequest request, HashSet<string> routeNames, string operationId)
    {
        var schemas = AdminConnectImportOperationCatalog.Descriptors.Single(item => item.OperationId == operationId)
            .InputSchema.ToDictionary(static item => item.Name, static item => item.Schema.Type, StringComparer.Ordinal);
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var pair in request.Parameters.Where(pair => !routeNames.Contains(pair.Key) && pair.Value is not null))
            {
                writer.WritePropertyName(pair.Key);
                if (schemas.GetValueOrDefault(pair.Key) == Honua.Core.Features.WorkflowPackages.Domain.WorkflowSchemaValueType.Text)
                    writer.WriteStringValue(pair.Value);
                else
                {
                    try { using var value = JsonDocument.Parse(pair.Value!); value.RootElement.WriteTo(writer); }
                    catch (JsonException) { writer.WriteStringValue(pair.Value); }
                }
            }
            writer.WriteEndObject();
        }
        return new StringContent(Encoding.UTF8.GetString(buffer.WrittenSpan), Encoding.UTF8, "application/json");
    }

    internal static MultipartFormDataContent BuildMultipart(OperationRequest request, HashSet<string> routeNames)
    {
        var content = new MultipartFormDataContent();
        foreach (var pair in request.Parameters.Where(pair => !routeNames.Contains(pair.Key) && pair.Value is not null))
        {
            HttpContent part = pair.Key == "file"
                ? new ByteArrayContent(Convert.FromBase64String(pair.Value!))
                : new StringContent(pair.Value!, Encoding.UTF8);
            if (pair.Key == "file")
            {
                // Upload validation requires a part MIME type; the importer detects the format from the file name.
                part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                content.Add(part, pair.Key, request.Parameters.GetValueOrDefault("fileName") ?? "upload.bin");
            }
            else if (pair.Key == "fileName") continue;
            else content.Add(part, pair.Key);
        }
        return content;
    }

    private static bool TryResolveImportLoadMode(OperationRequest request, out ImportLoadMode loadMode)
    {
        var rawLoadMode = request.Parameters
            .FirstOrDefault(static pair => string.Equals(pair.Key, "loadMode", StringComparison.OrdinalIgnoreCase))
            .Value;
        switch (rawLoadMode?.Trim().ToLowerInvariant())
        {
            case null or "" or "createonly":
                loadMode = ImportLoadMode.CreateOnly;
                return true;
            case "createvalidated":
                loadMode = ImportLoadMode.CreateValidated;
                return true;
            case "append":
                loadMode = ImportLoadMode.Append;
                return true;
            case "replace":
                loadMode = ImportLoadMode.Replace;
                return true;
            default:
                loadMode = default;
                return false;
        }
    }

    internal static Dictionary<string, string> ReadQueuedResources(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var resources = new Dictionary<string, string>(StringComparer.Ordinal);
        // codeql[cs/linq/missed-where]: keeps only the string properties present on this payload
        foreach (var name in new[] { "jobId", "statusUrl", "cancelUrl" })
            if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                resources[name] = value.GetString()!;
        return resources;
    }
}
