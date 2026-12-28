// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;

namespace Honua.Server.Features.Operations;

internal sealed record AdminOperationReviewRequest
{
    public required IOperationDescriptor Descriptor { get; init; }

    public required OperationRequest Request { get; init; }

    public required OperationPolicyContext Context { get; init; }

    public required string Method { get; init; }

    public required string Path { get; init; }

    public required ProposalRiskLevel Risk { get; init; }

    public required string Payload { get; init; }

    public AdminOperationChangeContext? ChangeContext { get; init; }
}

internal static class AdminOperationReview
{
    public static OperationProposalPlan Create(IOperationDescriptor descriptor, OperationRequest request,
        OperationPolicyContext context, string method, string path, ProposalRiskLevel risk, string payload)
    {
        var lines = new List<string>
        {
            $"Mode: {(request.DryRun ? "dry-run (validation only; no mutation)" : "execute")}",
            $"Target operation: {method} /api/v1/admin{path}",
            $"Tenant: {DisplayText(context.TenantId)}",
        };
        if (request.ConnectionId is not null) lines.Add($"connectionId: {DisplayText(request.ConnectionId)}");
        if (request.ServiceName is not null) lines.Add($"serviceName: {DisplayText(request.ServiceName)}");
        foreach (var field in request.Fields) lines.Add($"field: {DisplayText(field)}");
        if (IsCreateOperation(descriptor.OperationId, method))
        {
            lines.AddRange(AdminOperationChangeComparison.BuildLines(new AdminOperationChangeComparisonRequest
            {
                Descriptor = descriptor,
                Request = request,
                Context = new AdminOperationChangeContext { IsCreate = true },
                FormatValue = DisplayValue,
            }));
        }
        else
        {
            foreach (var parameter in request.Parameters.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                var schema = descriptor.InputSchema.FirstOrDefault(input => input.Name == parameter.Key)?.Schema;
                lines.Add($"{DisplayText(parameter.Key)}: {DisplayValue(parameter.Key, parameter.Value, schema)}");
            }
        }

        return new OperationProposalPlan
        {
            Summary = Summarize(descriptor, request),
            Diff = lines,
            RiskLevel = risk,
            Warnings = ["Credentials, opaque bodies, and undeclared values are redacted from this review. The sealed plan includes the complete accepted request."],
            ExecutionPayload = payload,
        };
    }

    public static OperationProposalPlan CreateWithChanges(AdminOperationReviewRequest input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var plan = Create(input.Descriptor, input.Request, input.Context, input.Method, input.Path, input.Risk, input.Payload);
        if (input.ChangeContext is not { } changeContext)
        {
            return plan;
        }

        var headers = plan.Diff.TakeWhile(static line =>
            line.StartsWith("Mode: ", StringComparison.Ordinal)
            || line.StartsWith("Target operation: ", StringComparison.Ordinal)
            || line.StartsWith("Tenant: ", StringComparison.Ordinal)
            || line.StartsWith("connectionId: ", StringComparison.Ordinal)
            || line.StartsWith("serviceName: ", StringComparison.Ordinal)
            || line.StartsWith("field: ", StringComparison.Ordinal));
        var comparison = AdminOperationChangeComparison.BuildLines(new AdminOperationChangeComparisonRequest
        {
            Descriptor = input.Descriptor,
            Request = input.Request,
            Context = changeContext,
            FormatValue = DisplayValue,
        });
        return plan with { Diff = [.. headers, .. comparison] };
    }

    internal static bool IsCreateOperation(string operationId, string method)
        => string.Equals(method, HttpMethod.Post.Method, StringComparison.OrdinalIgnoreCase)
            && (operationId.EndsWith(".create", StringComparison.Ordinal)
                || operationId.EndsWith(".publish", StringComparison.Ordinal));

    private const int MaxSummaryTargets = 3;

    // 'Delete Layer: storageLayerId "15".' The plain scalar parameters name what the call changes.
    private static string Summarize(IOperationDescriptor descriptor, OperationRequest request)
    {
        var targets = request.Parameters
            .Where(parameter => IsSummaryValue(descriptor, parameter.Key, parameter.Value))
            .OrderBy(static parameter => parameter.Key, StringComparer.Ordinal)
            .Select(static parameter => $"{parameter.Key} {ApprovalSummaryText.Quote(parameter.Value)}")
            .Prepend(request.ServiceName is { Length: > 0 } service ? $"service {ApprovalSummaryText.Quote(service)}" : null)
            .OfType<string>()
            .Take(MaxSummaryTargets)
            .ToArray();
        var preview = request.DryRun ? "Preview: " : string.Empty;
        return targets.Length == 0
            ? $"{preview}{descriptor.Title}."
            : $"{preview}{descriptor.Title}: {string.Join(", ", targets)}.";
    }

    private static bool IsSummaryValue(IOperationDescriptor descriptor, string name, string? value)
        => value is { Length: > 0 and <= ApprovalSummaryText.MaxValueLength }
            && !value.Contains("://", StringComparison.Ordinal)
            && descriptor.InputSchema.FirstOrDefault(input => input.Name == name)?.Schema is { } schema
            && schema.Type is WorkflowSchemaValueType.Text or WorkflowSchemaValueType.WholeNumber
                or WorkflowSchemaValueType.DecimalNumber or WorkflowSchemaValueType.Flag
            && schema.Format != "uri"
            && !name.Contains("url", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith("uri", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith("uris", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith("Reference", StringComparison.OrdinalIgnoreCase)
            && !IsSensitive(name, schema);

    internal static string DisplayValue(string name, string? value, WorkflowSchemaDefinition? schema)
    {
        if (schema is null || IsSensitive(name, schema)) return "[redacted]";
        if (value is null) return "null";
        if (schema.Type == WorkflowSchemaValueType.Text)
        {
            if (name.Contains("url", StringComparison.OrdinalIgnoreCase) || schema.Format == "uri")
            {
                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return "[redacted]";
                value = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty, Query = string.Empty, Fragment = string.Empty }.Uri.AbsoluteUri;
            }
            return DisplayText(value);
        }
        try
        {
            using var document = JsonDocument.Parse(value);
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                WriteValue(writer, document.RootElement, schema);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (JsonException)
        {
            return "[redacted: invalid JSON]";
        }
    }

    private static void WriteValue(Utf8JsonWriter writer, JsonElement value, WorkflowSchemaDefinition schema)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (!schema.Properties.TryGetValue(property.Name, out var child) || IsSensitive(property.Name, child))
                    writer.WriteStringValue("[redacted]");
                else
                    WriteValue(writer, property.Value, child);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray())
            {
                if (schema.Items is { } child) WriteValue(writer, item, child);
                else writer.WriteStringValue("[redacted]");
            }
            writer.WriteEndArray();
        }
        else if (value.ValueKind == JsonValueKind.String && schema.Format == "uri")
        {
            writer.WriteStringValue("[redacted: URL]");
        }
        else
        {
            value.WriteTo(writer);
        }
    }

    private static bool IsSensitive(string name, WorkflowSchemaDefinition schema) =>
        !name.Equals("secretReference", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("secretType", StringComparison.OrdinalIgnoreCase) &&
        (schema.Format is "password" or "binary" ||
        name.Equals("body", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("file", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("token", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("connectionString", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("apiKey", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("privateKey", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("authorization", StringComparison.OrdinalIgnoreCase));

    internal static string DisplayText(string? value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        // This is text inside a JSON response field, never an HTML fragment. Keep
        // SQL operators/quotes readable; the outer response performs JSON escaping.
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            writer.WriteStringValue(value);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
