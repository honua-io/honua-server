// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using System.Text.Json.Serialization;

namespace Honua.Server.Features.Operations;

internal static class AdminConnectImportOperationCatalog
{
    internal sealed record Definition(string OperationId, string Title, HttpMethod Method, string Path,
        string OpenApiOperationId, OperationSideEffectClass SideEffect, string? ContentType = null,
        bool SupportsDryRun = false, string? DryRunPath = null) : IAdminHttpOperationDefinition
    {
        public OperationBlastRadiusClass BlastRadius => OperationBlastRadiusClass.ResourceScope;
        public OperationApprovalModel? ApprovalModel => OperatorJourneyApproval.ForMutation(
            OperationId, SideEffect != OperationSideEffectClass.ReadOnly);
        public HttpMethod? DryRunMethod => null;
        public OperationClass OperationClass => OperationClass.AdminConfigChange;
    }

    public static IReadOnlyList<Definition> Definitions { get; } =
    [
        Read("admin.connections.list", "List connections", "/connections", "getConnections"),
        Write("admin.connections.create", "Create connection", HttpMethod.Post, "/connections", "createConnection", OperationSideEffectClass.CreatesMetadata),
        Read("admin.connections.get", "Get connection", "/connections/{id}", "getConnection"),
        Write("admin.connections.update", "Update connection", HttpMethod.Put, "/connections/{id}", "updateConnection", OperationSideEffectClass.MutatesMetadata),
        Write("admin.connections.delete", "Delete connection", HttpMethod.Delete, "/connections/{id}", "deleteConnection", OperationSideEffectClass.DestroysState),
        Read("admin.connections.layers.list", "List connection layers", "/connections/{id}/layers", "getPublishedLayers"),
        Read("admin.connections.tables.discover", "Discover connection tables", "/connections/{id}/tables", "getConnectionTables"),
        Read("admin.connections.objects.list", "Browse connection objects", "/connections/{id}/objects", "listConnectionObjects"),
        new("admin.connections.test-draft", "Test draft connection", HttpMethod.Post, "/connections/test", "testDraftConnection", OperationSideEffectClass.ReadOnly, SupportsDryRun: true, DryRunPath: "/connections/test"),
        new("admin.connections.test", "Test connection", HttpMethod.Post, "/connections/{id}/test", "testConnection", OperationSideEffectClass.ReadOnly, SupportsDryRun: true, DryRunPath: "/connections/{id}/test"),
        Write("admin.connections.tables.delete", "Delete unpublished imported table", HttpMethod.Delete, "/connections/{id}/tables/{schema}/{table}", "deleteConnectionTable", OperationSideEffectClass.DestroysState),
        new("admin.connections.tables.validate", "Validate connection table", HttpMethod.Post, "/connections/{id}/tables/validate", "validateConnectionTableForPublish", OperationSideEffectClass.ReadOnly, SupportsDryRun: true, DryRunPath: "/connections/{id}/tables/validate"),
        Write("admin.connections.extents.refresh", "Refresh layer extents", HttpMethod.Post, "/connections/{id}/layers/extents/refresh", "refreshConnectionLayerExtents", OperationSideEffectClass.MutatesMetadata),
        Write("admin.connections.features.refresh", "Refresh layer features", HttpMethod.Post, "/connections/{id}/layers/{storageLayerId}/features/refresh", "refreshConnectionLayerFeatures", OperationSideEffectClass.MutatesMetadata),
        Read("admin.import.formats", "Get import formats", "/import/formats", "getImportFormats"),
        new("admin.import.preview", "Preview import file", HttpMethod.Post, "/import/preview", "previewImportFile", OperationSideEffectClass.ReadOnly, "multipart/form-data", true, "/import/preview"),
        new("admin.import.preview-url", "Preview import URL", HttpMethod.Post, "/import/preview-url", "previewImportFileFromUrl", OperationSideEffectClass.ReadOnly, SupportsDryRun: true, DryRunPath: "/import/preview-url"),
        Write("admin.import.upload", "Import uploaded file", HttpMethod.Post, "/import/upload", "uploadImportFile", OperationSideEffectClass.CreatesMetadata, "multipart/form-data"),
        Write("admin.import.upload-url", "Import file from URL", HttpMethod.Post, "/import/upload-url", "uploadImportFileFromUrl", OperationSideEffectClass.CreatesMetadata),
        Write("admin.import.upload-object", "Import file from object store", HttpMethod.Post, "/import/upload-object", "uploadImportFileFromObjectStore", OperationSideEffectClass.CreatesMetadata),
        Read("admin.import.limits", "Get import limits", "/import/limits", "getImportLimits"),
        Read("admin.import.jobs.list", "List import jobs", "/import/jobs", "getActiveImportJobs"),
        Read("admin.import.jobs.get", "Get import job", "/import/jobs/{jobId}", "getImportJobStatus"),
        Write("admin.import.jobs.cancel", "Cancel import job", HttpMethod.Post, "/import/jobs/{jobId}/cancel", "cancelImportJob", OperationSideEffectClass.DestroysState),
        Read("admin.import.uploads.progress", "Get import upload progress", "/import/uploads/{uploadId}/progress", "getImportUploadProgress"),
        Write("admin.import.raster.staged", "Submit staged raster import", HttpMethod.Post, "/import/raster/staged", "submitStagedRasterImport", OperationSideEffectClass.CreatesMetadata),
        Read("admin.import.raster.jobs.get", "Get staged raster import job", "/import/raster/jobs/{jobId}", "getStagedRasterImportJob"),
        Write("admin.import.raster.jobs.cancel", "Cancel staged raster import job", HttpMethod.Post, "/import/raster/jobs/{jobId}/cancel", "cancelStagedRasterImportJob", OperationSideEffectClass.DestroysState)
    ];

    private static readonly HashSet<string> ObjectStorageOnlyParameters =
        new(["bucket", "prefix", "region", "roleArn", "externalId"], StringComparer.Ordinal);

    public static IReadOnlyList<OperationDescriptor> Descriptors { get; } = BuildDescriptors();

    private static readonly HashSet<string> EmptyQueryParameters = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, HashSet<string>> QueryParametersByOperationId = BuildQueryParameters();

    internal static IReadOnlySet<string> QueryParametersFor(string operationId) =>
        QueryParametersByOperationId.TryGetValue(operationId, out var names) ? names : EmptyQueryParameters;

    private static Definition Read(string id, string title, string path, string openApiId) =>
        new(id, title, HttpMethod.Get, path, openApiId, OperationSideEffectClass.ReadOnly);

    private static Definition Write(string id, string title, HttpMethod method, string path, string openApiId,
        OperationSideEffectClass sideEffect, string? contentType = null) => new(id, title, method, path, openApiId, sideEffect, contentType);

    private static OperationDescriptor[] BuildDescriptors()
    {
        using var stream = typeof(AdminConnectImportOperationCatalog).Assembly.GetManifestResourceStream("Honua.Server.admin-api.json")
            ?? throw new InvalidOperationException("Embedded admin-api.json contract was not found.");
        using var document = JsonDocument.Parse(stream);
        return Definitions.Select(definition => BuildDescriptor(document.RootElement, definition)).ToArray();
    }

    private static Dictionary<string, HashSet<string>> BuildQueryParameters()
    {
        using var stream = typeof(AdminConnectImportOperationCatalog).Assembly.GetManifestResourceStream("Honua.Server.admin-api.json")
            ?? throw new InvalidOperationException("Embedded admin-api.json contract was not found.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var definition in Definitions)
        {
            var operation = FindOperation(root, definition.OpenApiOperationId);
            if (!operation.TryGetProperty("parameters", out var parameters))
            {
                continue;
            }

            var queryNames = parameters.EnumerateArray()
                .Select(value => Resolve(root, value))
                .Where(parameter => parameter.GetProperty("in").GetString() == "query")
                .Select(parameter => parameter.GetProperty("name").GetString()!)
                .ToHashSet(StringComparer.Ordinal);
            if (queryNames.Count > 0)
            {
                result[definition.OperationId] = queryNames;
            }
        }

        return result;
    }

    private static OperationDescriptor BuildDescriptor(JsonElement root, Definition definition)
    {
        var operation = FindOperation(root, definition.OpenApiOperationId);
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
            InputSchema = BuildInputs(definition, root, operation),
            OutputSchema = BuildOutputs(root, operation)
        };
    }

    private static List<OperationParameterDescriptor> BuildInputs(Definition definition, JsonElement root, JsonElement operation)
    {
        var result = new List<OperationParameterDescriptor>();
        if (operation.TryGetProperty("parameters", out var parameters))
        {
            foreach (var parameter in parameters.EnumerateArray().Select(value => Resolve(root, value)))
                result.Add(Parameter(parameter.GetProperty("name").GetString()!, parameter, parameter.TryGetProperty("required", out var required) && required.GetBoolean(), root));
        }
        if (TryContentSchema(operation, "requestBody", out var body))
        {
            var schema = Resolve(root, body);
            var required = schema.TryGetProperty("required", out var names)
                ? names.EnumerateArray().Select(static value => value.GetString()!).ToHashSet(StringComparer.Ordinal) : [];
            if (schema.TryGetProperty("properties", out var properties))
            {
                foreach (var property in properties.EnumerateObject().Where(property => result.All(item => item.Name != property.Name)))
                    result.Add(Parameter(property.Name, property.Value, required.Contains(property.Name), root));
            }
            else result.Add(new OperationParameterDescriptor { Name = "body", Title = "Request body", Required = true, Schema = ConvertSchema(root, schema) });
        }
        if (result.Any(static parameter => parameter.Name == "file") &&
            result.All(static parameter => parameter.Name != "fileName"))
        {
            result.Add(new OperationParameterDescriptor
            {
                Name = "fileName",
                Title = "Original filename, including its supported extension.",
                Required = true,
                Schema = new WorkflowSchemaDefinition { Type = WorkflowSchemaValueType.Text }
            });
        }
        if (definition.OperationId == "admin.connections.create")
        {
            FilterConnectionCreateInputs(result);
        }
        return result;
    }

    private static void FilterConnectionCreateInputs(List<OperationParameterDescriptor> result)
    {
        // Object storage connection setup is not exposed as an MCP operation, so omit its fields and value from the agent descriptor.
        result.RemoveAll(static parameter => ObjectStorageOnlyParameters.Contains(parameter.Name));
        var kindIndex = result.FindIndex(static parameter => parameter.Name == "kind");
        if (kindIndex >= 0)
        {
            var kind = result[kindIndex];
            result[kindIndex] = new OperationParameterDescriptor
            {
                Name = kind.Name,
                Title = "Connection kind. Only \"database\" is supported by this tool; configure object storage connections via the REST API.",
                Required = kind.Required,
                Schema = new WorkflowSchemaDefinition
                {
                    Type = kind.Schema.Type,
                    AllowsNull = kind.Schema.AllowsNull,
                    Format = kind.Schema.Format,
                    Minimum = kind.Schema.Minimum,
                    EnumValues = ["database"],
                    Items = kind.Schema.Items,
                    Properties = kind.Schema.Properties
                }
            };
        }
    }

    private static OperationParameterDescriptor Parameter(string name, JsonElement value, bool required, JsonElement root) => new()
    {
        Name = name,
        Title = value.TryGetProperty("description", out var description) ? description.GetString()! : name,
        Required = required,
        Schema = ConvertSchema(root, value.TryGetProperty("schema", out var schema) ? schema : value)
    };

    private static IReadOnlyList<OperationParameterDescriptor> BuildOutputs(JsonElement root, JsonElement operation)
    {
        foreach (var response in operation.GetProperty("responses").EnumerateObject().Where(static item => item.Name[0] == '2').OrderBy(static item => item.Name, StringComparer.Ordinal))
            if (TryContentSchema(response.Value, "content", out var schema))
                return [new OperationParameterDescriptor { Name = "response", Title = "Admin API response", Required = true, Schema = ConvertSchema(root, schema) }];
        return [];
    }

    internal static JsonElement FindOperation(JsonElement root, string operationId)
    {
        foreach (var operation in root.GetProperty("paths").EnumerateObject().SelectMany(static path => path.Value.EnumerateObject()))
            if (operation.Value.ValueKind == JsonValueKind.Object && operation.Value.TryGetProperty("operationId", out var id) && id.GetString() == operationId) return operation.Value;
        throw new InvalidOperationException($"Admin OpenAPI operation '{operationId}' was not found.");
    }

    private static bool TryContentSchema(JsonElement owner, string property, out JsonElement schema)
    {
        schema = default;
        if (!owner.TryGetProperty(property, out var container)) return false;
        var content = property == "content" ? container : container.TryGetProperty("content", out var nested) ? nested : default;
        if (content.ValueKind != JsonValueKind.Object) return false;
        foreach (var media in content.EnumerateObject()) if (media.Value.TryGetProperty("schema", out schema)) return true;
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
            Type = type switch { "integer" => WorkflowSchemaValueType.WholeNumber, "number" => WorkflowSchemaValueType.DecimalNumber, "boolean" => WorkflowSchemaValueType.Flag, "array" => WorkflowSchemaValueType.List, "object" => WorkflowSchemaValueType.Structured, _ => WorkflowSchemaValueType.Text },
            AllowsNull = allowsNull,
            Format = resolved.TryGetProperty("format", out var format) ? format.GetString() : null,
            Minimum = resolved.TryGetProperty("minimum", out var minimum) ? minimum.GetDecimal() : null,
            EnumValues = resolved.TryGetProperty("enum", out var values) ? values.EnumerateArray().Select(static value => value.ValueKind == JsonValueKind.Null ? null : value.ToString()).ToArray() : [],
            Items = resolved.TryGetProperty("items", out var items) ? ConvertSchema(root, items) : null,
            Properties = resolved.TryGetProperty("properties", out var properties) ? properties.EnumerateObject().ToDictionary(static item => item.Name, item => ConvertSchema(root, item.Value), StringComparer.Ordinal) : new Dictionary<string, WorkflowSchemaDefinition>()
        };
    }
}

internal sealed class AdminConnectImportOperationDescriptorProvider : IOperationDescriptorProvider
{
    public string ProviderId => ServicePublishOperation.ProviderId;
    public Task<IReadOnlyList<IOperationDescriptor>> ListDescriptorsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<IOperationDescriptor>>(AdminConnectImportOperationCatalog.Descriptors);
}

internal sealed class AdminConnectImportApprovalRequestMapper(
    AdminConnectImportOperationCatalog.Definition definition) : IOperationApprovalRequestMapper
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
        var payload = AdminConnectImportApprovalPayload.From(request, context);
        var serialized = JsonSerializer.Serialize(payload,
            AdminConnectImportApprovalJsonContext.Default.AdminConnectImportApprovalPayload);
        return AdminOperationApprovalRequest.Create(definition,
            new(descriptor, request, context) { Decision = decision }, serialized);
    }

    public OperationApprovalReplayMapping MapReplay(OperationGatewayRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var payload = JsonSerializer.Deserialize(
            request.Plan?.ExecutionPayload ?? request.ExecutionPayload
                ?? throw new InvalidOperationException("The persisted admin operation replay payload is unavailable."),
            AdminConnectImportApprovalJsonContext.Default.AdminConnectImportApprovalPayload)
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

internal sealed record AdminConnectImportApprovalPayload
{
    public required string OperationId { get; init; }
    public Dictionary<string, string?> Parameters { get; init; } = new(StringComparer.Ordinal);
    public string? ConnectionId { get; init; }
    public string? ServiceName { get; init; }
    public string[] Fields { get; init; } = [];
    public bool DryRun { get; init; }
    public string? TenantId { get; init; }
    public string? SchemaName { get; init; }

    public static AdminConnectImportApprovalPayload From(OperationRequest request, OperationPolicyContext context)
    {
        if (HasInlinePassword(request.Parameters))
            throw new InvalidOperationException("Inline passwords cannot be persisted for approval; use secretReference.");
        return new AdminConnectImportApprovalPayload
        {
            OperationId = request.OperationId,
            Parameters = request.Parameters
                .Where(pair => !string.Equals(pair.Key, "password", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            ConnectionId = request.ConnectionId,
            ServiceName = request.ServiceName,
            Fields = request.Fields.ToArray(),
            DryRun = request.DryRun,
            TenantId = context.TenantId,
            SchemaName = context.SchemaName
        };
    }

    internal static bool HasInlinePassword(IEnumerable<KeyValuePair<string, string?>> parameters) =>
        parameters.Any(pair =>
            string.Equals(pair.Key, "password", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(pair.Value));

    public OperationRequest ToOperationRequest() => new()
    {
        OperationId = OperationId,
        Parameters = Parameters,
        ConnectionId = ConnectionId,
        ServiceName = ServiceName,
        Fields = Fields,
        DryRun = DryRun
    };
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AdminConnectImportApprovalPayload))]
internal sealed partial class AdminConnectImportApprovalJsonContext : JsonSerializerContext;
