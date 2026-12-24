// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Server.Features.Admin;

namespace Honua.Server.Features.Operations;

internal static class AdminApiOperationCatalog
{
    internal sealed record Definition(
        string OperationId,
        string Title,
        HttpMethod Method,
        string Path,
        string OpenApiOperationId,
        bool Destructive,
        bool SupportsDryRun = false,
        string? DryRunPath = null,
        IReadOnlySet<string>? QueryParameters = null,
        bool RawBody = false) : IAdminHttpOperationDefinition
    {
        public OperationSideEffectClass SideEffect => Destructive
            ? OperationSideEffectClass.MutatesMetadata : OperationSideEffectClass.ReadOnly;
        public OperationBlastRadiusClass BlastRadius => Path.StartsWith("/services", StringComparison.Ordinal)
            ? OperationBlastRadiusClass.ServiceScope : OperationBlastRadiusClass.ResourceScope;
        public OperationApprovalModel? ApprovalModel => OperatorJourneyApproval.ForMutation(OperationId, Destructive);
        public HttpMethod? DryRunMethod => null;
        public string? ContentType => OpenApiOperationId == "importLayerSldStyle" ? "application/xml" : "application/json";
        public OperationClass OperationClass => OperationClass.AdminConfigChange;
    }

    public static IReadOnlyList<Definition> Definitions { get; } =
    [
        new("admin.layer.publish", "Publish layer", HttpMethod.Post, "/connections/{connectionId}/layers", "publishLayer", true, true, "/connections/{connectionId}/tables/validate"),
        new("admin.layer.set-enabled", "Set layer enabled", HttpMethod.Put, "/connections/{connectionId}/layers/{storageLayerId}/enabled", "setLayerEnabled", true, QueryParameters: new HashSet<string>(["serviceName"], StringComparer.Ordinal)),
        new("admin.layer.display.get", "Get layer display", HttpMethod.Get, "/metadata/layers/{storageLayerId}/display", "getAdminLayerDisplay", false),
        new("admin.layer.display.set", "Set layer display", HttpMethod.Put, "/metadata/layers/{storageLayerId}/display", "setAdminLayerDisplay", true),
        new("admin.layer.spatial.get", "Get layer spatial configuration", HttpMethod.Get, "/metadata/layers/{storageLayerId}/spatial", "getAdminLayerSpatial", false),
        new("admin.layer.spatial.set", "Set layer spatial configuration", HttpMethod.Put, "/metadata/layers/{storageLayerId}/spatial", "setAdminLayerSpatial", true),
        new("admin.layer.extrusion.get", "Get layer extrusion", HttpMethod.Get, "/metadata/layers/{storageLayerId}/extrusion", "getAdminLayerExtrusion", false),
        new("admin.layer.extrusion.set", "Set layer extrusion", HttpMethod.Put, "/metadata/layers/{storageLayerId}/extrusion", "setAdminLayerExtrusion", true),
        new("admin.layer.status.get", "Get layer status", HttpMethod.Get, "/metadata/layers/{storageLayerId}/status", "getAdminLayerStatus", false),
        new("admin.layer.status.set", "Set layer status", HttpMethod.Put, "/metadata/layers/{storageLayerId}/status", "setAdminLayerStatus", true),
        new("admin.layer.fields.get", "Get layer fields", HttpMethod.Get, "/metadata/layers/{storageLayerId}/fields", "getAdminLayerFields", false),
        new("admin.layer.fields.set", "Set layer fields", HttpMethod.Put, "/metadata/layers/{storageLayerId}/fields", "updateAdminLayerFields", true),
        new("admin.layer.filter.get", "Get layer filter", HttpMethod.Get, "/metadata/layers/{storageLayerId}/filter", "getAdminLayerFilter", false),
        new("admin.layer.filter.set", "Set layer filter", HttpMethod.Put, "/metadata/layers/{storageLayerId}/filter", "updateAdminLayerFilter", true),
        new("admin.layer.popup-info.get", "Get layer popup info", HttpMethod.Get, "/metadata/layers/{storageLayerId}/popup-info", "getAdminLayerPopupInfo", false),
        new("admin.layer.popup-info.set", "Set layer popup info", HttpMethod.Put, "/metadata/layers/{storageLayerId}/popup-info", "setAdminLayerPopupInfo", true, RawBody: true),
        new("admin.layer.drawing-info.get", "Get layer drawing info", HttpMethod.Get, "/metadata/layers/{storageLayerId}/drawing-info", "getAdminLayerDrawingInfo", false),
        new("admin.layer.drawing-info.set", "Set layer drawing info", HttpMethod.Put, "/metadata/layers/{storageLayerId}/drawing-info", "setAdminLayerDrawingInfo", true, RawBody: true),
        new("admin.layer.style.get", "Get layer style", HttpMethod.Get, "/metadata/layers/{storageLayerId}/style", "getAdminLayerStyle", false),
        new("admin.layer.style.set", "Set layer style", HttpMethod.Put, "/metadata/layers/{storageLayerId}/style", "updateAdminLayerStyle", true),
        new("admin.layer.style.import-sld", "Import layer SLD", HttpMethod.Post, "/metadata/layers/{storageLayerId}/style/import-sld", "importLayerSldStyle", true),
        new("admin.layer.style.export-sld", "Export layer SLD", HttpMethod.Get, "/metadata/layers/{storageLayerId}/style/export-sld", "exportLayerSldStyle", false),
        new("folder.list", "List folders", HttpMethod.Get, "/folders", "listFolders", false, QueryParameters: new HashSet<string>(["namespace"], StringComparer.Ordinal)),
        new("folder.create", "Create folder", HttpMethod.Post, "/folders", "createFolder", true, QueryParameters: new HashSet<string>(["namespace"], StringComparer.Ordinal)),
        new("folder.update", "Update folder", HttpMethod.Patch, "/folders/{id}", "updateFolder", true, QueryParameters: new HashSet<string>(["namespace"], StringComparer.Ordinal)),
        new("folder.delete", "Delete folder", HttpMethod.Delete, "/folders/{id}", "deleteFolder", true, QueryParameters: new HashSet<string>(["namespace"], StringComparer.Ordinal)),
        new("service.move", "Move service", HttpMethod.Put, "/services/{serviceName}/folder", "moveService", true, QueryParameters: new HashSet<string>(["namespace"], StringComparer.Ordinal)),
        new("admin.services.list", "List services", HttpMethod.Get, "/services", "listServices", false,
            QueryParameters: new HashSet<string>(["folderId", "page", "pageSize", "q", "connectionId", "storageLayerId"], StringComparer.Ordinal)),
        new("admin.services.settings.get", "Get service settings", HttpMethod.Get, "/services/{serviceName}/settings", "getServiceSettings", false),
        new("admin.services.protocols.set", "Set service protocols", HttpMethod.Put, "/services/{serviceName}/protocols", "updateServiceProtocols", true),
        new("admin.services.access-policy.set", "Set service access policy", HttpMethod.Put, "/services/{serviceName}/access-policy", "updateServiceAccessPolicy", true),
        new("admin.services.layer-metadata.set", "Set service layer metadata", HttpMethod.Put, "/services/{serviceName}/layers/{serviceLayerIndex}/metadata", "updateLayerMetadata", true),
        new("admin.metadata.layer-discovery.get", "Get layer discovery metadata", HttpMethod.Get, "/metadata/layers/{storageLayerId}/discovery", "getAdminLayerDiscovery", false),
        new("admin.metadata.layer-discovery.set", "Set layer discovery metadata", HttpMethod.Put, "/metadata/layers/{storageLayerId}/discovery", "updateAdminLayerDiscovery", true),
        new("admin.metadata.service-discovery.get", "Get service discovery metadata", HttpMethod.Get, "/services/{serviceName}/discovery", "getAdminServiceDiscovery", false),
        new("admin.metadata.service-discovery.set", "Set service discovery metadata", HttpMethod.Put, "/services/{serviceName}/discovery", "updateAdminServiceDiscovery", true)
    ];

    public static IReadOnlyList<OperationDescriptor> Descriptors { get; } = BuildDescriptors();

    private static OperationDescriptor[] BuildDescriptors()
    {
        using var stream = typeof(AdminApiOperationCatalog).Assembly.GetManifestResourceStream("Honua.Server.admin-api.json")
            ?? throw new InvalidOperationException("Embedded admin-api.json contract was not found.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        return Definitions.Select(definition => BuildDescriptor(root, definition)).ToArray();
    }

    private static OperationDescriptor BuildDescriptor(JsonElement root, Definition definition)
    {
        var operation = FindOperation(root, definition.OpenApiOperationId);
        var inputs = new List<OperationParameterDescriptor>();
        if (operation.TryGetProperty("parameters", out var parameters))
        {
            foreach (var resolvedParameter in parameters.EnumerateArray().Select(parameter => Resolve(root, parameter)))
            {
                var parameterName = resolvedParameter.GetProperty("name").GetString()!;
                if (parameterName == "id" && definition.Path.StartsWith("/connections/", StringComparison.Ordinal))
                {
                    parameterName = "connectionId";
                }

                inputs.Add(new OperationParameterDescriptor
                {
                    Name = parameterName,
                    Title = resolvedParameter.TryGetProperty("description", out var parameterDescription) ? parameterDescription.GetString()! : parameterName,
                    Required = resolvedParameter.TryGetProperty("required", out var required) && required.GetBoolean(),
                    Schema = ConvertSchema(root, resolvedParameter.GetProperty("schema"))
                });
            }
        }

        if (TryGetContentSchema(operation, "requestBody", out var requestSchema))
        {
            var resolved = Resolve(root, requestSchema);
            var requiredNames = resolved.TryGetProperty("required", out var required)
                ? required.EnumerateArray().Select(static value => value.GetString()!).ToHashSet(StringComparer.Ordinal)
                : [];
            if (resolved.TryGetProperty("properties", out var properties))
            {
                foreach (var property in properties.EnumerateObject())
                {
                    inputs.Add(new OperationParameterDescriptor
                    {
                        Name = property.Name,
                        Title = property.Value.TryGetProperty("description", out var propertyDescription) ? propertyDescription.GetString()! : property.Name,
                        Required = requiredNames.Contains(property.Name),
                        Schema = ConvertSchema(root, property.Value)
                    });
                }
            }
            else
            {
                inputs.Add(new OperationParameterDescriptor { Name = "body", Title = "Request body", Required = true, Schema = ConvertSchema(root, resolved) });
            }
        }

        return new OperationDescriptor
        {
            OperationId = definition.OperationId,
            ProviderId = ServicePublishOperation.ProviderId,
            Title = definition.Title,
            Description = operation.TryGetProperty("description", out var description) ? description.GetString()! : definition.Title,
            Category = "admin",
            ExecutionKind = OperationExecutionKind.Synchronous,
            ApprovalModel = definition.ApprovalModel!.Value,
            Policy = new OperationPolicyMetadata
            {
                BlastRadiusClass = definition.BlastRadius,
                SideEffectClass = definition.SideEffect,
                Determinism = OperationDeterminism.RuntimeDynamic,
                SupportsDryRun = definition.SupportsDryRun
            },
            InputSchema = inputs,
            OutputSchema = BuildOutputSchema(root, operation),
            DeclaredCompensation = definition.OperationId == "service.move"
                ? new OperationCompensationMetadata(OperationCompensationAvailability.Supported, ServiceMoveEvidence.SupportedReason)
                : null
        };
    }

    internal static JsonElement FindOperation(JsonElement root, string operationId)
    {
        foreach (var method in root.GetProperty("paths").EnumerateObject()
                     .SelectMany(static path => path.Value.EnumerateObject())
                     .Where(static method => method.Value.ValueKind == JsonValueKind.Object)
                     .Where(method => method.Value.TryGetProperty("operationId", out var id) && id.GetString() == operationId))
            return method.Value;
        throw new InvalidOperationException($"Admin OpenAPI operation '{operationId}' was not found.");
    }

    private static List<OperationParameterDescriptor> BuildOutputSchema(JsonElement root, JsonElement operation)
    {
        foreach (var response in operation.GetProperty("responses").EnumerateObject()
                     .OrderBy(static item => item.Name, StringComparer.Ordinal)
                     .Where(static response => response.Name[0] == '2'))
        {
            var outputs = new List<OperationParameterDescriptor>();
            if (TryGetContentSchema(response.Value, "content", out var schema))
                outputs.Add(new OperationParameterDescriptor { Name = "response", Title = "Admin API response", Required = true, Schema = ConvertSchema(root, schema) });
            if (response.Value.TryGetProperty("headers", out var headers) && headers.TryGetProperty("ETag", out _))
                outputs.Add(new OperationParameterDescriptor { Name = "etag", Title = "Current graph snapshot ETag", Schema = new WorkflowSchemaDefinition { Type = WorkflowSchemaValueType.Text } });
            if (outputs.Count > 0) return outputs;
        }
        return [];
    }

    private static bool TryGetContentSchema(JsonElement owner, string property, out JsonElement schema)
    {
        schema = default;
        if (!owner.TryGetProperty(property, out var container)) return false;
        var content = property == "content" ? container : container.TryGetProperty("content", out var nested) ? nested : default;
        if (content.ValueKind != JsonValueKind.Object) return false;
        foreach (var candidate in content.EnumerateObject()
                     .Where(static mediaType => mediaType.Value.ValueKind == JsonValueKind.Object)
                     .Select(static mediaType => mediaType.Value.TryGetProperty("schema", out var value) ? value : (JsonElement?)null)
                     .Where(static value => value.HasValue))
        {
            schema = candidate.GetValueOrDefault();
            return true;
        }
        return false;
    }

    private static JsonElement Resolve(JsonElement root, JsonElement schema) =>
        AdminOperationSchema.Resolve(root, schema).Schema;

    internal static WorkflowSchemaDefinition ConvertSchema(JsonElement root, JsonElement schema)
    {
        var (resolved, allowsNull) = AdminOperationSchema.Resolve(root, schema);
        var type = resolved.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : "object";
        return new WorkflowSchemaDefinition
        {
            Type = type switch
            {
                "integer" => WorkflowSchemaValueType.WholeNumber,
                "number" => WorkflowSchemaValueType.DecimalNumber,
                "boolean" => WorkflowSchemaValueType.Flag,
                "array" => WorkflowSchemaValueType.List,
                "object" => WorkflowSchemaValueType.Structured,
                _ => WorkflowSchemaValueType.Text
            },
            AllowsNull = allowsNull,
            Format = resolved.TryGetProperty("format", out var format) ? format.GetString() : null,
            Minimum = resolved.TryGetProperty("minimum", out var minimum) ? minimum.GetDecimal() : null,
            EnumValues = resolved.TryGetProperty("enum", out var values) ? values.EnumerateArray().Select(static value => value.ValueKind == JsonValueKind.Null ? null : value.ToString()).ToArray() : [],
            Items = resolved.TryGetProperty("items", out var items) ? ConvertSchema(root, items) : null,
            Properties = resolved.TryGetProperty("properties", out var properties)
                ? properties.EnumerateObject().ToDictionary(static property => property.Name, property => ConvertSchema(root, property.Value), StringComparer.Ordinal)
                : new Dictionary<string, WorkflowSchemaDefinition>()
        };
    }
}

internal sealed class AdminApiOperationDescriptorProvider : IOperationDescriptorProvider
{
    public string ProviderId => ServicePublishOperation.ProviderId;

    public Task<IReadOnlyList<IOperationDescriptor>> ListDescriptorsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<IOperationDescriptor>>(AdminApiOperationCatalog.Descriptors);
}

internal sealed class AdminApiOperationApprovalRequestMapper(
    AdminApiOperationCatalog.Definition definition,
    IOperationSecretStore? secretStore = null) : IOperationApprovalRequestMapper
{
    public string OperationId => definition.OperationId;

    public OperationGatewayRequest Map(OperationApprovalRequestContext input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (descriptor, request, context, decision) = (input.Descriptor, input.Request, input.Context, input.Decision);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(decision);
        if (descriptor.OperationId != OperationId || request.OperationId != OperationId)
            throw new ArgumentException($"The mapper only accepts {OperationId} requests.", nameof(input));
        var payload = AdminApiOperationApprovalPayload.From(request, context, secretStore);
        var serialized = JsonSerializer.Serialize(payload,
            AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload);
        return new OperationGatewayRequest
        {
            OperationInstanceId = context.OperationInstanceId,
            OperationId = OperationId,
            Kind = definition.OperationClass,
            RequestedBy = context.PrincipalId,
            Reason = decision.Reason,
            CorrelationId = context.CorrelationId,
            ExecutionPayload = serialized,
            Plan = AdminOperationReview.Create(descriptor, request, context, definition.Method.Method,
                definition.Path, ProposalRiskLevel.Medium, serialized)
        };
    }

    public OperationApprovalReplayMapping MapReplay(OperationGatewayRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var payload = JsonSerializer.Deserialize(
            request.Plan?.ExecutionPayload ?? request.ExecutionPayload
                ?? throw new InvalidOperationException("The persisted admin operation replay payload is unavailable."),
            AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload)
            ?? throw new InvalidOperationException("The persisted admin operation replay payload is invalid.");
        if (payload.OperationId != OperationId)
            throw new InvalidOperationException("The persisted admin operation replay identity does not match its mapper.");
        return new OperationApprovalReplayMapping
        {
            Request = payload.ToOperationRequest(),
            TenantId = payload.TenantId,
            SchemaName = payload.SchemaName
        };
    }
}

internal sealed record AdminApiOperationApprovalPayload
{
    public required string OperationId { get; init; }
    public required Dictionary<string, string?> Parameters { get; init; }
    public string? ConnectionId { get; init; }
    public string? ServiceName { get; init; }
    public string[] Fields { get; init; } = [];
    public bool DryRun { get; init; }
    public string? TenantId { get; init; }
    public string? SchemaName { get; init; }
    public Dictionary<string, OperationSecretReference> SecretParameters { get; init; } = new(StringComparer.Ordinal);

    public static AdminApiOperationApprovalPayload From(
        OperationRequest request,
        OperationPolicyContext context,
        IOperationSecretStore? secretStore = null)
    {
        var captured = OperationSecretParameters.Capture(request, context, secretStore);
        return new()
        {
            OperationId = request.OperationId,
            Parameters = captured.Parameters,
            SecretParameters = captured.SecretParameters,
            ConnectionId = request.ConnectionId,
            ServiceName = request.ServiceName,
            Fields = request.Fields.ToArray(),
            DryRun = request.DryRun,
            TenantId = context.TenantId,
            SchemaName = context.SchemaName
        };
    }

    public OperationRequest ToOperationRequest() => new()
    {
        OperationId = OperationId,
        Parameters = Parameters,
        SecretParameters = SecretParameters,
        ConnectionId = ConnectionId,
        ServiceName = ServiceName,
        Fields = Fields,
        DryRun = DryRun
    };
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AdminApiOperationApprovalPayload))]
[JsonSerializable(typeof(OperationSecretReference))]
internal sealed partial class AdminApiOperationApprovalJsonContext : JsonSerializerContext;
