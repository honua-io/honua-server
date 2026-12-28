// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using FluentAssertions;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpToolResultContractTests
{
    private static readonly OperationsSchemaCase[] OperationsCases =
    [
        new(
            "ops-health",
            "resources/ops-health.schema.json",
            OpsObservabilityJsonContext.Default.OpsHealthSnapshotResponse),
        new(
            "ops-findings",
            "resources/ops-findings.schema.json",
            OpsObservabilityJsonContext.Default.OpsFindingsListResponse),
        new(
            "alert_events",
            "tools/alert_events.result.schema.json",
            ObservabilityJsonContext.Default.ObservabilityAlertEventPageResponse),
        new(
            "operate_events",
            "tools/operate_events.result.schema.json",
            ObservabilityJsonContext.Default.OperateEventPageResponse),
        new(
            "deploy_operations",
            "tools/deploy_operations.result.schema.json",
            DeployControlJsonContext.Default.DeployOperationListResponse),
        new(
            "platform_release_status",
            "tools/platform_release_status.result.schema.json",
            DeployControlJsonContext.Default.DeployPreflightPlatformRelease),
    ];

    // Documented fields already serialized by the server while upstream schema updates
    // are pending in geospatial-mcp. Any new undeclared field fails
    // immediately with its JSON path, and any field added upstream fails as stale here.
    private static readonly Dictionary<string, string[]> KnownUpstreamSchemaGaps =
        new(StringComparer.Ordinal)
        {
            ["ops-health"] =
            [
                "$.alertDispatch.backlogObservedAt is not declared",
                "$.alertDispatch.channels is not declared",
                "$.alertDispatch.oldestItemAgeSeconds is not declared",
                "$.alertDispatch.retryingCount is not declared",
                "$.database.cacheLookups is not declared",
                "$.database.clusterReplicaCount is not declared",
                "$.database.replicaId is not declared",
                "$.evidencePosture is not declared",
                "$.geoprocessing.failedByKindLast24h is not declared",
                "$.geoprocessing.failedLast24h is not declared",
                "$.health.entries[0].outputStoreAttestation is not declared",
                "$.managedTargets is not declared",
                "$.servingLatency.clusterReplicaCount is not declared",
                "$.taskId is not declared",
            ],
            ["ops-findings"] =
            [
                "$.evidencePosture is not declared",
                "$.findings[0].acknowledgedAt is not declared",
                "$.findings[0].acknowledgedBy is not declared",
                "$.findings[0].observationWindow is not declared",
                "$.findings[0].recommendedAction.autoSafe is not declared",
                "$.findings[0].recommendedAction.blastRadius is not declared",
                "$.findings[0].requiredSourceIds is not declared",
                "$.findings[0].subject.protocol is not declared",
            ],
            ["alert_events"] =
            [
                "$.evidencePosture is not declared",
            ],
            ["operate_events"] =
            [
                "$.evidencePosture is not declared",
                "$.nextCursor is not declared",
            ],
            ["deploy_operations"] =
            [
                "$.items[0].metadataRelease.rootProvisioningOperationId is not declared",
                "$.items[0].protection is not declared",
                "$.items[0].rootProvisioningOperationId is not declared",
            ],
            ["platform_release_status"] =
            [
                "$.evidencePosture is not declared",
                "$.execution[0].observationStatus is not declared",
                "$.execution[0].observedArtifactReference is not declared",
                "$.execution[0].observedAt is not declared",
                "$.execution[0].observedImageId is not declared",
                "$.execution[0].serverVersion is not declared",
                "$.serving[0].observationStatus is not declared",
                "$.serving[0].observedArtifactReference is not declared",
                "$.serving[0].observedAt is not declared",
                "$.serving[0].observedImageId is not declared",
                "$.serving[0].serverVersion is not declared",
            ],
        };

    public static TheoryData<string> OperationsSchemaNames =>
        [.. OperationsCases.Select(entry => entry.Name)];

    [Theory]
    [MemberData(nameof(OperationsSchemaNames))]
    public void OperationsResponse_HasNoNewUndeclaredFields_AgainstVendoredSchema(string caseName)
    {
        var entry = OperationsCases.Single(candidate => candidate.Name == caseName);
        var payload = SerializeOperationsSample(entry.TypeInfo, SampleContent.Everything);
        var violations = ValidateClosedOperationsSchema(entry.RelativeSchemaPath, payload);

        var expectedGaps = KnownUpstreamSchemaGaps[caseName];
        var unexpected = violations.Except(expectedGaps, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var stale = expectedGaps.Except(violations, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        unexpected.Should().BeEmpty(
            $"{caseName} serialized fields not described by '{entry.RelativeSchemaPath}':\n"
            + string.Join('\n', unexpected));
        stale.Should().BeEmpty(
            $"{caseName} known-gap entries now pass '{entry.RelativeSchemaPath}' and must be removed:\n"
            + string.Join('\n', stale));
    }

    [Fact]
    public void AddedField_OnOpsHealthPayload_IsRejectedWithJsonPath()
    {
        var payload = SerializeOperationsSample(
            OpsObservabilityJsonContext.Default.OpsHealthSnapshotResponse,
            SampleContent.Everything);
        var mutated = JsonNode.Parse(payload.GetRawText())!.AsObject();
        mutated["database"]!.AsObject()["unexpectedProbeField"] = true;
        using var mutatedDoc = JsonDocument.Parse(mutated.ToJsonString());

        var violations = ValidateClosedOperationsSchema("resources/ops-health.schema.json", mutatedDoc.RootElement);

        violations.Should().Contain("$.database.unexpectedProbeField is not declared");
    }

    private static JsonElement SerializeOperationsSample(JsonTypeInfo typeInfo, SampleContent content)
        => JsonSerializer.SerializeToElement(JsonContractSample.Create(typeInfo.Type, content), typeInfo);

    private static string OperationsSchemaRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Join(directory.FullName, "Honua.sln")))
        {
            directory = directory.Parent;
        }

        directory.Should().NotBeNull("Honua.sln must be reachable from the test output directory");
        return Path.Join(
            directory!.FullName,
            "tests",
            "dotnet",
            "Honua.Ai.Tests",
            "ConformanceSchemas",
            "geospatial-mcp");
    }

    private static IReadOnlyList<string> ValidateClosedOperationsSchema(string relativeSchemaPath, JsonElement payload)
    {
        var root = OperationsSchemaRoot();
        var schemaPath = Path.Join(root, relativeSchemaPath.Replace('/', Path.DirectorySeparatorChar));
        using var doc = JsonDocument.Parse(File.ReadAllText(schemaPath));
        var context = new SchemaValidationContext("$", doc.RootElement, Path.GetDirectoryName(schemaPath)!);
        return ClosedViolations(doc.RootElement, payload, context);
    }

    private static IReadOnlyList<string> ClosedViolations(
        JsonElement schema,
        JsonElement payload,
        SchemaValidationContext context)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        if (schema.TryGetProperty("$ref", out var refElement) && refElement.GetString() is { } reference)
        {
            return ResolveAndValidate(reference, payload, context);
        }

        if (schema.TryGetProperty("type", out var typeElement) && !MatchesDeclaredType(typeElement, payload))
        {
            return [$"{context.Path} is {payload.ValueKind}, declared {typeElement}"];
        }

        return
        [
            .. MissingRequired(schema, payload, context.Path),
            .. ClosedMemberViolations(schema, payload, context),
            .. ArrayItemViolations(schema, payload, context),
            .. AlternativeViolations(schema, payload, context),
        ];
    }

    private static IReadOnlyList<string> ResolveAndValidate(
        string reference,
        JsonElement payload,
        SchemaValidationContext context)
    {
        if (reference.StartsWith("#/$defs/", StringComparison.Ordinal))
        {
            var defName = reference["#/$defs/".Length..];
            var target = context.RootSchema.GetProperty("$defs").GetProperty(defName);
            return ClosedViolations(target, payload, context);
        }

        var parts = reference.Split('#', 2);
        var targetPath = Path.GetFullPath(Path.Join(context.SchemaDir, parts[0]));
        using var targetDoc = JsonDocument.Parse(File.ReadAllText(targetPath));
        var targetNode = parts.Length == 2 && parts[1].StartsWith("/$defs/", StringComparison.Ordinal)
            ? targetDoc.RootElement.GetProperty("$defs").GetProperty(parts[1]["/$defs/".Length..])
            : targetDoc.RootElement;
        var next = new SchemaValidationContext(context.Path, targetDoc.RootElement, Path.GetDirectoryName(targetPath)!);
        return ClosedViolations(targetNode, payload, next);
    }

    private static IEnumerable<string> MissingRequired(JsonElement schema, JsonElement payload, string path)
        => payload.ValueKind == JsonValueKind.Object && schema.TryGetProperty("required", out var required)
            ? required.EnumerateArray()
                .Select(name => name.GetString()!)
                .Where(name => !payload.TryGetProperty(name, out _))
                .Select(name => $"{path}.{name} is required but absent")
            : [];

    private static IEnumerable<string> ClosedMemberViolations(
        JsonElement schema,
        JsonElement payload,
        SchemaValidationContext context)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var hasProperties = schema.TryGetProperty("properties", out var properties);
        var hasAdditionalSchema = schema.TryGetProperty("additionalProperties", out var additional)
            && additional.ValueKind == JsonValueKind.Object;

        return payload.EnumerateObject().SelectMany(member =>
        {
            var memberPath = $"{context.Path}.{member.Name}";
            var memberContext = context with { Path = memberPath };
            if (hasProperties && properties.TryGetProperty(member.Name, out var declared))
            {
                return ClosedViolations(declared, member.Value, memberContext);
            }

            if (hasAdditionalSchema)
            {
                return ClosedViolations(additional, member.Value, memberContext);
            }

            return hasProperties || (schema.TryGetProperty("additionalProperties", out var flag) && flag.ValueKind == JsonValueKind.False)
                ? [$"{memberPath} is not declared"]
                : [];
        });
    }

    private static IEnumerable<string> ArrayItemViolations(
        JsonElement schema,
        JsonElement payload,
        SchemaValidationContext context)
        => payload.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items)
            ? payload.EnumerateArray()
                .SelectMany((item, index) => ClosedViolations(items, item, context with { Path = $"{context.Path}[{index}]" }))
            : [];

    private static IEnumerable<string> AlternativeViolations(
        JsonElement schema,
        JsonElement payload,
        SchemaValidationContext context)
        => new[] { "oneOf", "anyOf" }.SelectMany(keyword =>
        {
            if (!schema.TryGetProperty(keyword, out var alternatives))
            {
                return [];
            }

            var outcomes = alternatives.EnumerateArray()
                .Select(alternative => ClosedViolations(alternative, payload, context))
                .ToArray();
            return outcomes.Count(outcome => outcome.Count == 0) switch
            {
                0 => outcomes[0],
                > 1 when keyword == "oneOf" => [$"{context.Path} matches more than one alternative"],
                _ => [],
            };
        });

    private static bool MatchesDeclaredType(JsonElement typeElement, JsonElement payload)
    {
        var allowed = typeElement.ValueKind == JsonValueKind.Array
            ? typeElement.EnumerateArray().Select(item => item.GetString()!)
            : [typeElement.GetString()!];
        return allowed.Any(type => type switch
        {
            "null" => payload.ValueKind == JsonValueKind.Null,
            "boolean" => payload.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "string" => payload.ValueKind == JsonValueKind.String,
            "array" => payload.ValueKind == JsonValueKind.Array,
            "object" => payload.ValueKind == JsonValueKind.Object,
            "number" => payload.ValueKind == JsonValueKind.Number,
            "integer" => payload.ValueKind == JsonValueKind.Number && payload.GetDecimal() % 1 == 0,
            _ => throw new ArgumentOutOfRangeException(nameof(typeElement), type, "Unknown JSON Schema type."),
        });
    }

    private sealed record SchemaValidationContext(string Path, JsonElement RootSchema, string SchemaDir);

    private sealed record OperationsSchemaCase(string Name, string RelativeSchemaPath, JsonTypeInfo TypeInfo);
}
