// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.Infrastructure.Authentication;

namespace Honua.Server.Features.Operations;

internal sealed class AdminOperateOperationExecutor : IOperationExecutor, IOperationDryRunExecutor
{
    public const string HttpClientName = "admin-operate-operation-loopback";
    private const string CoordinatedReleaseRollbackOperationId = "admin.metadata.coordinated-releases.rollback";

    private bool IsCoordinatedReleaseRollback =>
        string.Equals(OperationId, CoordinatedReleaseRollbackOperationId, StringComparison.Ordinal);

    private readonly IAdminHttpOperationDefinition _definition;
    private readonly IOperationDescriptor _descriptor;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IAdminApiKeyStore? _adminApiKeyStore;
    private readonly IOperationSecretStore? _operationSecretStore;
    private readonly TimeProvider _clock;
    private readonly OperationLineageAttestationStore _lineageAttestationStore;

    internal ITileCacheJobService? ExportJobs { get; init; }

    public static AdminOperateOperationExecutor Create(
        IServiceProvider services, IAdminHttpOperationDefinition definition, IOperationDescriptor descriptor) => new(
        definition,
        descriptor,
        services.GetRequiredService<IHttpClientFactory>(),
        services.GetRequiredService<IHttpContextAccessor>(),
        services.GetService<IAdminApiKeyStore>(),
        services.GetRequiredService<TimeProvider>(),
        services.GetRequiredService<OperationLineageAttestationStore>(),
        services.GetRequiredService<IOperationSecretStore>())
        {
            ExportJobs = services.GetService<ITileCacheJobService>(),
        };

    public AdminOperateOperationExecutor(IAdminHttpOperationDefinition definition, IOperationDescriptor descriptor,
        IHttpClientFactory httpClientFactory,
        IHttpContextAccessor httpContextAccessor, IAdminApiKeyStore? adminApiKeyStore, TimeProvider clock,
        OperationLineageAttestationStore lineageAttestationStore,
        IOperationSecretStore? operationSecretStore = null)
    {
        _definition = definition;
        _descriptor = descriptor;
        _httpClientFactory = httpClientFactory;
        _httpContextAccessor = httpContextAccessor;
        _adminApiKeyStore = adminApiKeyStore;
        _operationSecretStore = operationSecretStore;
        _clock = clock;
        _lineageAttestationStore = lineageAttestationStore;
    }

    public string OperationId => _definition.OperationId;

    public Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var routeNames = RouteNames(_definition.Path);
        if (_definition.SupportsDryRun && !string.IsNullOrWhiteSpace(_definition.DryRunPath))
        {
            routeNames.UnionWith(RouteNames(_definition.DryRunPath));
        }

        var messages = new List<string>();
        foreach (var parameter in _descriptor.InputSchema)
        {
            var value = request.Parameters.GetValueOrDefault(parameter.Name);
            if (string.IsNullOrWhiteSpace(value))
            {
                if (parameter.Required)
                {
                    messages.Add(routeNames.Contains(parameter.Name)
                        ? $"Required route parameter '{parameter.Name}' is missing."
                        : $"Required parameter '{parameter.Name}' is missing.");
                }
                continue;
            }

            if (routeNames.Contains(parameter.Name)
                && AdminOperationRequestValidator.RouteError(parameter.Name, value) is { } routeError)
            {
                messages.Add(routeError);
                continue;
            }

            var schema = AdminOperateOperationCatalog.GetInputContract(_definition, parameter.Name);
            if (parameter.Schema.Type == WorkflowSchemaValueType.Text)
            {
                ValidateText(value, schema, parameter.Name, messages);
                continue;
            }
            try
            {
                using var document = JsonDocument.Parse(value);
                ValidateValue(document.RootElement, schema, parameter.Name, messages);
            }
            catch (JsonException)
            {
                messages.Add($"Parameter '{parameter.Name}' must contain valid JSON.");
            }
        }

        if (OperationId == "admin.metadata.prevalidate")
        {
            var packageId = request.Parameters.GetValueOrDefault("releasePackageId");
            var inlinePackage = request.Parameters.GetValueOrDefault("releasePackage");
            var hasId = !string.IsNullOrWhiteSpace(packageId);
            var hasInline = !string.IsNullOrWhiteSpace(inlinePackage) && inlinePackage.Trim() != "null";
            if (hasId == hasInline)
                messages.Add("Exactly one of 'releasePackageId' or 'releasePackage' is required.");
            if (hasId && (!Guid.TryParse(packageId, out var id) || id == Guid.Empty))
                messages.Add("Parameter 'releasePackageId' must be a non-empty UUID.");
        }

        if (OperationId == "admin.cache.invalidate")
        {
            var scope = request.Parameters.GetValueOrDefault("scope")?.ToLowerInvariant();
            string[] required = scope switch
            {
                "layer" => ["serviceId", "layerId"],
                "service" => ["serviceId"],
                "collection" => ["collectionId"],
                _ => [],
            };
            foreach (var name in required.Where(name => string.IsNullOrWhiteSpace(request.Parameters.GetValueOrDefault(name)) ||
                (name == "layerId" && request.Parameters.GetValueOrDefault(name)?.Trim() == "null")))
                messages.Add($"Required parameter '{name}' is missing for '{scope}' scope.");
        }

        return Task.FromResult(new OperationValidation
        {
            IsValid = messages.Count == 0,
            Status = messages.Count == 0 ? "valid" : "invalid",
            Messages = messages.ToArray()
        });
    }

    private static void ValidateValue(JsonElement value, JsonElement schema, string path, List<string> messages)
    {
        schema = AdminOperateOperationCatalog.ResolveInputContract(schema);
        if (value.ValueKind == JsonValueKind.Null)
        {
            if (!schema.TryGetProperty("nullable", out var nullable) || !nullable.GetBoolean())
                messages.Add($"Parameter '{path}' cannot be null.");
            return;
        }
        var type = schema.TryGetProperty("type", out var declaredType) ? declaredType.GetString() : "object";
        var valid = type switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "number" => value.ValueKind == JsonValueKind.Number,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => false
        };
        if (!valid)
        {
            messages.Add($"Parameter '{path}' has an invalid JSON type.");
            return;
        }
        if (value.ValueKind == JsonValueKind.String)
            ValidateText(value.GetString()!, schema, path, messages);
        if (value.ValueKind == JsonValueKind.Number && schema.TryGetProperty("format", out var format) &&
            format.GetString() == "int32" && !value.TryGetInt32(out _))
            messages.Add($"Parameter '{path}' must be a 32-bit integer.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required))
            {
                foreach (var name in required.EnumerateArray().Select(static item => item.GetString()!)
                    .Where(name => !value.TryGetProperty(name, out var member) || member.ValueKind == JsonValueKind.Null ||
                        (member.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(member.GetString()))))
                {
                    messages.Add($"Required parameter '{path}.{name}' is missing.");
                }
            }
            if (schema.TryGetProperty("properties", out var properties))
            {
                // codeql[cs/linq/missed-where]: recursively validates only properties the schema declares
                foreach (var property in value.EnumerateObject())
                {
                    if (properties.TryGetProperty(property.Name, out var child))
                        ValidateValue(property.Value, child, $"{path}.{property.Name}", messages);
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
                ValidateValue(item, items, $"{path}[{index++}]", messages);
        }
    }

    private static void ValidateText(string value, JsonElement schema, string path, List<string> messages)
    {
        if (schema.TryGetProperty("enum", out var values) &&
            !values.EnumerateArray().Any(item => item.GetString() == value))
            messages.Add($"Parameter '{path}' is not an allowed value.");
        if (!schema.TryGetProperty("format", out var format)) return;
        if (format.GetString() == "uuid" && !Guid.TryParse(value, out _))
            messages.Add($"Parameter '{path}' must be a UUID.");
        if (format.GetString() == "date-time")
        {
            using var encoded = JsonDocument.Parse("\"" + JsonEncodedText.Encode(value) + "\"");
            if (!encoded.RootElement.TryGetDateTimeOffset(out _))
                messages.Add($"Parameter '{path}' must be an ISO 8601 date-time.");
        }
    }

    public async Task<OperationHandle> SubmitAsync(OperationRequest request, OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var current = _httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("Admin operations require an active authenticated request.");
        request = OperationSecretParameters.Resolve(request, context, _operationSecretStore);
        if (SecretOutputName is not null && _operationSecretStore?.IsAvailable != true)
        {
            throw new InvalidOperationException(
                "Secret-bearing operation execution requires an available operation secret channel.");
        }
        var dryRun = request.DryRun && _definition.SupportsDryRun;
        var template = dryRun ? _definition.DryRunPath! : _definition.Path;
        var path = AdminOperationRequestValidator.BindPath(request, template);
        var method = dryRun ? _definition.DryRunMethod ?? _definition.Method : _definition.Method;
        var uri = BuildLocalUri(current, $"/api/v1/admin{path}", BuildQuery(request));
        AdminOperationRequestValidator.EnsureNormalizedLoopbackPathMatchesTemplate($"/api/v1/admin{template}", uri);
        using var message = new HttpRequestMessage(method, uri);
        OperationLineageHeaders.Apply(message, new OperationLoopbackHop(context, current), _lineageAttestationStore);
        message.Headers.Host = current.Request.Host.Value;
        // The replay reads the caller's isolated test schema; hosts honor the header only with HONUA_TEST_SCHEMA_HEADERS on.
        CopyHeader(current, message, "X-Honua-Test-Schema");
        AdminOperationLoopbackTls.PinServedCertificate(message, current);
        var executionCredential = await ApplyLoopbackCredentialsAsync(
            message, (current, context), cancellationToken).ConfigureAwait(false);

        if (method != HttpMethod.Get)
        {
            if (string.Equals(_definition.ContentType, "application/octet-stream", StringComparison.Ordinal))
            {
                message.Content = new StringContent(request.Parameters.GetValueOrDefault("body") ?? string.Empty, Encoding.UTF8, _definition.ContentType);
            }
            else
            {
                var routeNames = RouteNames(dryRun ? _definition.DryRunPath! : _definition.Path);
                message.Content = new StringContent(
                    SerializeBody(request.Parameters.Where(pair => !routeNames.Contains(pair.Key) && pair.Value is not null)),
                    Encoding.UTF8,
                    "application/json");
            }
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClientFactory.CreateClient(HttpClientName).SendAsync(message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (executionCredential is not null)
                await ApprovedOperationCredentialRevocation.RevokeAsync(
                    _adminApiKeyStore!, executionCredential.Id).ConfigureAwait(false);
        }
        using (response)
        {
            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var operationInstanceId = context.OperationInstanceId ?? $"opinst-{Guid.NewGuid():N}";
            var correlationId = context.CorrelationId ?? $"corr-{Guid.NewGuid():N}";
            var now = _clock.GetUtcNow();
            OperationResultSummary result;
            try
            {
                result = BuildResult(payload, response.IsSuccessStatusCode, operationInstanceId, context);
            }
            catch (OperationSecretPersistenceException)
            {
                return new OperationHandle
                {
                    OperationInstanceId = operationInstanceId,
                    OperationId = OperationId,
                    CorrelationId = correlationId,
                    Status = OperationHandleStatus.Indeterminate,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Reason = "Admin API actuation succeeded, but its one-time secret could not be durably stored.",
                    Result = new OperationResultSummary
                    {
                        Summary = $"{_definition.Title} outcome is indeterminate.",
                        Details = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["response"] = SanitizeResponse(payload),
                        },
                    },
                };
            }
            if (!response.IsSuccessStatusCode)
            {
                var failureDetails = AddStatusCode(result.Details, (int)response.StatusCode);
                AdminLoopbackRetryability.Apply(response, current, failureDetails);
                var status = IsCoordinatedReleaseRollback
                    && response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable
                    ? OperationHandleStatus.Indeterminate
                    : OperationHandleStatus.Failed;
                return new OperationHandle
                {
                    OperationInstanceId = operationInstanceId,
                    OperationId = OperationId,
                    CorrelationId = correlationId,
                    Status = status,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Reason = AdminApiFailureReason.Describe(context, $"Admin API returned HTTP {(int)response.StatusCode} ({response.StatusCode})", payload),
                    Result = result with
                    {
                        Details = failureDetails,
                    }
                };
            }
            var completed = new OperationHandle
            {
                OperationInstanceId = operationInstanceId,
                OperationId = OperationId,
                CorrelationId = correlationId,
                Status = OperationHandleStatus.Completed,
                CreatedAt = now,
                UpdatedAt = now,
                Result = result,
            };
            if (IsCoordinatedReleaseRollback)
            {
                return MapCoordinatedReleaseRollbackOutcome(completed, payload);
            }

            return response.StatusCode == System.Net.HttpStatusCode.Accepted ? AsQueued(completed, payload) : completed;
        }
    }

    private async Task<AdminApiKeyRecord?> ApplyLoopbackCredentialsAsync(
        HttpRequestMessage message,
        (HttpContext Current, OperationPolicyContext Context) target,
        CancellationToken cancellationToken)
    {
        var (current, context) = target;
        var (method, receivedPath) = (message.Method.Method, AdminApiKeyPermission.ReceivedPath(message.RequestUri!.AbsolutePath));
        if (ResolveLoopbackCredentialName(current.User, context, (method, receivedPath)) is { } credentialName)
        {
            var issued = await _adminApiKeyStore!.CreateAsync(
                credentialName, CreateGrants(context, (method, receivedPath)),
                _clock.GetUtcNow().AddMinutes(5), context.PrincipalId, cancellationToken).ConfigureAwait(false);
            message.Headers.TryAddWithoutValidation("X-API-Key", issued.Key);
            if (!string.IsNullOrWhiteSpace(context.TenantId))
                message.Headers.TryAddWithoutValidation("X-Honua-Tenant", context.TenantId);
            return issued.Record;
        }
        if (current.Request.Headers.Authorization is { Count: > 0 } authorization)
            message.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization.ToString());
        CopyHeader(current, message, "X-API-Key");
        CopyHeader(current, message, "X-Honua-Tenant");
        return null;
    }

    // The proposal grant opens no route; it lets the endpoint find whose rights to check.
    private string[] CreateGrants(OperationPolicyContext context, (string Method, string ReceivedPath) route)
    {
        var grants = AdminApiKeyPermission.CreateApprovedOperationGrants(route.Method, route.ReceivedPath, context.TenantId);
        return ApprovedOperationRequester.ChecksRequesterRights(OperationId) && !string.IsNullOrWhiteSpace(context.ApprovedProposalId)
            ? [.. grants, FolderOperationCredential.ProposalGrant(context.ApprovedProposalId)]
            : grants;
    }

    private string? ResolveLoopbackCredentialName(
        ClaimsPrincipal user, OperationPolicyContext context, (string Method, string ReceivedPath) route)
    {
        if (!string.IsNullOrWhiteSpace(context.ApprovedProposalId))
        {
            if (_adminApiKeyStore is null)
                throw new InvalidOperationException("Approved operation replay requires the admin API-key store.");
            return $"approved-operation:{context.ApprovedProposalId}";
        }

        // Read-scoped callers can run semantic read operations behind POST admin routes (e.g. admin.oidc-provider.test).
        return _definition.SideEffect == OperationSideEffectClass.ReadOnly
            && _adminApiKeyStore is not null
            && !AdminApiKeyPermission.IsSafeMethod(route.Method)
            && !AdminApiKeyPermission.IsAuthorized(user, route.Method, route.ReceivedPath)
            ? $"read-operation:{OperationId}"
            : null;
    }

    // The rollback REST route returns HTTP 200 with the release's current state, so HTTP 200 alone
    // does not mean rollback finished; HTTP 503 means the outcome is unknown.
    private OperationHandle MapCoordinatedReleaseRollbackOutcome(OperationHandle completed, string payload)
    {
        var (rawStatus, errorMessage) = ReadCoordinatedReleaseState(payload);
        var (status, reason, summary) = rawStatus?.ToLowerInvariant() switch
        {
            "rolledback" => (
                OperationHandleStatus.Completed,
                (string?)null,
                completed.Result!.Summary),
            "rollbackrequested" or "reconciling" or "submitted" => (
                OperationHandleStatus.Running,
                (string?)null,
                $"{_definition.Title} is in progress ({rawStatus})."),
            "failed" => (
                OperationHandleStatus.Failed,
                errorMessage ?? $"Coordinated release rollback ended in status '{rawStatus}'.",
                $"{_definition.Title} failed ({rawStatus})."),
            "manualinterventionrequired" => (
                OperationHandleStatus.Indeterminate,
                errorMessage ?? $"Coordinated release requires manual intervention ({rawStatus}).",
                $"{_definition.Title} outcome is indeterminate ({rawStatus})."),
            _ => (
                OperationHandleStatus.Indeterminate,
                rawStatus is null
                    ? $"{_definition.Title} returned HTTP 200 without a release status."
                    : errorMessage ?? $"Coordinated release rollback returned unexpected status '{rawStatus}'.",
                $"{_definition.Title} outcome is indeterminate."),
        };
        return completed with
        {
            Status = status,
            Reason = reason,
            Result = completed.Result! with { Summary = summary },
        };
    }

    private static (string? Status, string? ErrorMessage) ReadCoordinatedReleaseState(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            return (
                ReadNonEmptyString(document.RootElement, "status"),
                ReadNonEmptyString(document.RootElement, "errorMessage"));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? ReadNonEmptyString(JsonElement obj, string propertyName)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                var value = property.Value.GetString();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }

        return null;
    }

    // HTTP 202 means a background job was started, not that the work finished.
    private OperationHandle AsQueued(OperationHandle accepted, string payload)
    {
        var jobId = ReadJobId(payload);
        return accepted with
        {
            Status = jobId is null ? OperationHandleStatus.Indeterminate : OperationHandleStatus.Queued,
            JobId = jobId,
            Reason = jobId is null ? $"{_definition.Title} was accepted but did not return a job id." : null,
            Result = accepted.Result! with
            {
                Summary = $"{_definition.Title} {(jobId is null ? "outcome is indeterminate" : "queued")}.",
            },
        };
    }

    private static string? ReadJobId(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("jobId", out var jobId)
                && jobId.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(jobId.GetString())
                    ? jobId.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private OperationResultSummary BuildResult(
        string payload,
        bool success,
        string operationInstanceId,
        OperationPolicyContext context)
    {
        var secretReferences = new List<OperationSecretReference>();
        var response = payload;
        if (RequiresSecretSanitization)
        {
            if (success && SecretOutputName is { } secretName &&
                TryGetResponseSecret(payload, secretName, out var secret))
            {
                var store = _operationSecretStore
                    ?? throw new InvalidOperationException("Secret-bearing operation result requires the operation secret channel.");
                try
                {
                    secretReferences.Add(store.Store(new OperationSecretBinding(operationInstanceId, OperationId, context.PrincipalId, context.TenantId), secretName, secret));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    throw new OperationSecretPersistenceException();
                }
            }

            response = SanitizeResponse(payload);
        }

        return new OperationResultSummary
        {
            Summary = $"{_definition.Title} {(success ? "completed" : "failed")}.",
            Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["response"] = response },
            SecretReferences = secretReferences,
        };
    }

    private static Dictionary<string, string> AddStatusCode(
        IReadOnlyDictionary<string, string> details,
        int statusCode)
    {
        var result = details.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        result["statusCode"] = statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return result;
    }

    private bool RequiresSecretSanitization =>
        SecretOutputName is not null ||
        string.Equals(OperationId, "admin.oidc-provider.create", StringComparison.Ordinal) ||
        string.Equals(OperationId, "admin.oidc-provider.update", StringComparison.Ordinal);

    private string? SecretOutputName => OperationId switch
    {
        "admin.api-key.create" or "admin.api-key.rotate" => "key",
        "admin.oauth-client.register" => "clientSecret",
        _ => null,
    };

    private static bool TryGetResponseSecret(string payload, string name, out string secret)
    {
        secret = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(payload);
            var current = document.RootElement.TryGetProperty("data", out var data)
                ? data
                : document.RootElement;
            if (!current.TryGetProperty(name, out var value) ||
                value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(value.GetString()))
            {
                return false;
            }

            secret = value.GetString()!;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string SanitizeResponse(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                WriteSanitized(writer, document.RootElement);
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    private static void WriteSanitized(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, "key", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(property.Name, "clientSecret", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    writer.WritePropertyName(property.Name);
                    WriteSanitized(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var value in element.EnumerateArray())
                {
                    WriteSanitized(writer, value);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private sealed class OperationSecretPersistenceException : Exception;

    private static Uri BuildLocalUri(HttpContext current, string path, string query)
    {
        var localPort = current.Connection.LocalPort;
        if (localPort <= 0)
            throw new InvalidOperationException("Admin operation loopback requires the local server port.");

        var scheme = current.Features.Get<Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature>() is null
            ? Uri.UriSchemeHttp
            : Uri.UriSchemeHttps;
        return new UriBuilder(scheme, System.Net.IPAddress.Loopback.ToString(), localPort, path)
        {
            Query = query
        }.Uri;
    }

    // The handle as its background job stands now; a handle that follows no job is returned unchanged.
    private async Task<OperationHandle> FollowJobAsync(
        OperationHandle handle, CancellationToken cancellationToken)
    {
        if (ExportJobs is null || string.IsNullOrWhiteSpace(handle.JobId)
            || handle.Status is not (OperationHandleStatus.Queued or OperationHandleStatus.Running))
        {
            return handle;
        }

        var job = await ExportJobs.GetAsync(handle.JobId, cancellationToken).ConfigureAwait(false);
        var status = job is null ? OperationHandleStatus.Indeterminate : LayerPublishJobStatusProjection.MapStatus(job.Status);
        return handle with
        {
            Status = status,
            Reason = job is null ? "The queued job is no longer present." : job.ErrorMessage ?? handle.Reason,
            Result = handle.Result is null ? null : handle.Result with { Summary = $"{_definition.Title}: {status}." },
        };
    }

    public async Task<OperationStatus> GetStatusAsync(OperationHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        handle = await FollowJobAsync(handle, cancellationToken).ConfigureAwait(false);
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
            Status = handle.Status,
            Result = handle.Result,
            JobId = handle.JobId,
            ApprovalLane = handle.ApprovalLane,
            MetadataRevision = handle.MetadataRevision,
            Reason = handle.Reason,
            ResourceIds = handle.ResourceIds,
            EvidenceRefs = handle.EvidenceRefs,
        };
    }

    private string BuildQuery(OperationRequest request)
    {
        if (_definition.Method != HttpMethod.Get) return string.Empty;
        var routeNames = RouteNames(_definition.Path);
        var query = request.Parameters.Where(pair => !routeNames.Contains(pair.Key) && pair.Value is not null)
            .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!)}").ToArray();
        return string.Join('&', query);
    }

    private static HashSet<string> RouteNames(string path) => path.Split('/')
        .Where(static segment => segment.StartsWith('{') && segment.EndsWith('}'))
        .Select(static segment => segment[1..^1]).ToHashSet(StringComparer.Ordinal);

    private static void CopyHeader(HttpContext current, HttpRequestMessage message, string name)
    {
        if (current.Request.Headers.TryGetValue(name, out var values) && values.Count > 0)
        {
            message.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
    }

    private string SerializeBody(IEnumerable<KeyValuePair<string, string?>> parameters)
    {
        var schema = _descriptor.InputSchema;
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var pair in parameters)
            {
                writer.WritePropertyName(pair.Key);
                var parameter = schema.FirstOrDefault(input => input.Name == pair.Key);
                if (parameter?.Schema.Type == WorkflowSchemaValueType.Text)
                {
                    writer.WriteStringValue(pair.Value);
                    continue;
                }
                try
                {
                    using var value = JsonDocument.Parse(pair.Value!);
                    value.RootElement.WriteTo(writer);
                }
                catch (JsonException)
                {
                    writer.WriteStringValue(pair.Value);
                }
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
