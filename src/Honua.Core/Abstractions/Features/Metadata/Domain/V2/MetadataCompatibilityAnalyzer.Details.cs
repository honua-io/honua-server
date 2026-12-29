// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.Metadata.Domain.V2;


public static partial class MetadataCompatibilityAnalyzer
{
    private static MetadataV2StorageBinding? ResolvePrimaryStorage(
        MetadataV2Object resource,
        MetadataV2GraphSnapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(resource.PrimaryStorageBindingId) &&
            snapshot.Index.StorageBindingsById.TryGetValue(resource.PrimaryStorageBindingId, out var primary))
        {
            return primary;
        }

        return snapshot.Index.StorageBindingsByResource[resource.Metadata.Id].FirstOrDefault();
    }

    private static ResolvedArtifact? ResolveArtifact(MetadataV2GraphSnapshot snapshot, MetadataReleaseEntry entry)
    {
        if (entry.ArtifactKind == MetadataSemanticArtifactKind.Field && entry.SourceField is not null)
        {
            if (!snapshot.Index.ResourcesById.TryGetValue(entry.SourceField.ParentResourceId, out var parent))
            {
                return null;
            }

            var field = parent.SchemaFields.FirstOrDefault(field =>
                string.Equals(GetFieldSemanticId(parent, field), entry.SemanticId, StringComparison.Ordinal) ||
                string.Equals(field.Name, entry.SourceField.FieldName, StringComparison.OrdinalIgnoreCase));
            return field is null ? null : ResolvedArtifact.ForField(entry.SemanticId, parent, field);
        }

        return ResolveArtifact(snapshot, entry.SemanticId);
    }

    private static ResolvedArtifact? ResolveArtifact(MetadataV2GraphSnapshot snapshot, string semanticId)
    {
        if (snapshot.Index.ResourcesById.TryGetValue(semanticId, out var resource))
        {
            return new ResolvedArtifact(semanticId, MetadataSemanticArtifactKind.Resource, resource.Metadata.Title ?? resource.Metadata.Name, Resource: resource);
        }

        if (snapshot.Index.ServicesById.TryGetValue(semanticId, out var service))
        {
            return new ResolvedArtifact(semanticId, MetadataSemanticArtifactKind.Service, service.Metadata.Title ?? service.Metadata.Name, Service: service);
        }

        if (snapshot.Index.PublicationsById.TryGetValue(semanticId, out var publication))
        {
            return new ResolvedArtifact(semanticId, MetadataSemanticArtifactKind.Publication, publication.TitleOverride ?? publication.Metadata.Title ?? publication.Metadata.Name, Publication: publication);
        }

        if (snapshot.Index.CatalogsById.TryGetValue(semanticId, out var catalog))
        {
            return new ResolvedArtifact(semanticId, MetadataSemanticArtifactKind.Catalog, catalog.Metadata.Title ?? catalog.Metadata.Name, Catalog: catalog);
        }

        if (snapshot.Index.PoliciesById.TryGetValue(semanticId, out var policy))
        {
            return new ResolvedArtifact(semanticId, MetadataSemanticArtifactKind.Policy, policy.Metadata.Title ?? policy.Metadata.Name, Policy: policy);
        }

        if (snapshot.Index.RolesById.TryGetValue(semanticId, out var role))
        {
            return new ResolvedArtifact(semanticId, MetadataSemanticArtifactKind.Role, role.Metadata.Title ?? role.Metadata.Name, Role: role);
        }

        foreach (var candidateResource in snapshot.Graph.Resources)
        {
            foreach (var field in candidateResource.SchemaFields)
            {
                var fieldSemanticId = GetFieldSemanticId(candidateResource, field);
                if (string.Equals(fieldSemanticId, semanticId, StringComparison.Ordinal))
                {
                    return ResolvedArtifact.ForField(semanticId, candidateResource, field);
                }
            }
        }

        return null;
    }

    private static MetadataV2Field? FindMatchingField(MetadataV2Object resource, MetadataV2Field sourceField)
    {
        var sourceSemanticId = GetFieldSemanticId(resource, sourceField);
        return resource.SchemaFields.FirstOrDefault(field =>
            string.Equals(GetFieldSemanticId(resource, field), sourceSemanticId, StringComparison.Ordinal) ||
            string.Equals(field.Name, sourceField.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static MetadataV2Field? FindPrimaryIdentifierField(MetadataV2Object resource)
        => resource.SchemaFields.FirstOrDefault(static field =>
                field.SemanticRoles.Contains("id.primary", StringComparer.OrdinalIgnoreCase) ||
                field.SemanticRoles.Contains("identifier.primary", StringComparer.OrdinalIgnoreCase))
            ?? resource.FindPrimaryIdField();

    private static string GetFieldSemanticId(MetadataV2Object resource, MetadataV2Field field)
        => string.IsNullOrWhiteSpace(field.SemanticId)
            ? $"field.{resource.Metadata.Id}.{field.Name}"
            : field.SemanticId.Trim();

    private static Dictionary<string, string> FieldDetails(MetadataV2Object resource, MetadataV2Field field)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["semanticId"] = GetFieldSemanticId(resource, field),
            ["fieldName"] = field.Name,
            ["type"] = field.Type.ToString(),
            ["nullable"] = field.Nullable.ToString(CultureInfo.InvariantCulture),
            ["resourceId"] = resource.Metadata.Id,
        };

        if (field.Domain is not null)
        {
            var formattedDomain = FormatFieldDomain(field.Domain);
            if (!string.IsNullOrWhiteSpace(formattedDomain))
            {
                details["domain"] = formattedDomain;
            }
        }

        return details;
    }

    private static Dictionary<string, string> TemporalDetails(MetadataV2TemporalFields fields)
        => new(StringComparer.Ordinal)
        {
            ["startTimeField"] = fields.StartTimeField ?? string.Empty,
            ["endTimeField"] = fields.EndTimeField ?? string.Empty,
            ["trackIdField"] = fields.TrackIdField ?? string.Empty,
        };

    private static Dictionary<string, string> StorageDetails(MetadataV2StorageBinding binding)
        => new(StringComparer.Ordinal)
        {
            ["storageBindingId"] = binding.Metadata.Id,
            ["storageType"] = binding.StorageType.ToString(),
            ["capabilities"] = JoinTokens(binding.Capabilities.Select(static capability => capability.ToString())),
        };

    private static Dictionary<string, string> ServiceDetails(MetadataV2Service service)
        => new(StringComparer.Ordinal)
        {
            ["route"] = service.Route ?? string.Empty,
            ["enabledProtocols"] = JoinTokens(service.EnabledProtocols ?? Array.Empty<string>()),
        };

    private static Dictionary<string, string> PublicationDetails(MetadataV2Layer publication)
        => new(StringComparer.Ordinal)
        {
            ["resourceId"] = publication.ResourceId,
            ["serviceId"] = publication.ServiceId,
            ["path"] = publication.Path ?? string.Empty,
            ["serviceLocalId"] = publication.ServiceLocalId ?? string.Empty,
            ["layerIndex"] = publication.LayerIndex?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["supportedFormats"] = JoinTokens(publication.SupportedFormats),
            ["capabilities"] = JoinTokens(publication.Capabilities),
        };

    private static string JoinTokens(IEnumerable<string> values)
        => string.Join(
            ",",
            values
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Order(StringComparer.OrdinalIgnoreCase));

    private static string[] ExtractDomainTokens(MetadataV2Field field)
    {
        var tokens = new HashSet<string>(
            ExtractTokens(field.Extensions, DomainIdKey, DomainKey, DomainsKey),
            StringComparer.OrdinalIgnoreCase);

        if (field.Domain is not null)
        {
            AddToken(tokens, FormatFieldDomain(field.Domain));
        }

        return tokens.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string FormatFieldDomain(MetadataV2FieldDomain domain)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(domain.Type))
        {
            parts.Add($"type={domain.Type.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(domain.Name))
        {
            parts.Add($"name={domain.Name.Trim()}");
        }

        if (domain.CodedValues.Count > 0)
        {
            var coded = domain.CodedValues
                .Select(static item => $"{item.Code.GetRawText()}:{item.Name.Trim()}")
                .Order(StringComparer.OrdinalIgnoreCase);
            parts.Add($"codedValues=[{string.Join("|", coded)}]");
        }

        if (domain.Range is { Count: > 0 })
        {
            parts.Add($"range=[{string.Join("|", domain.Range.Select(static item => item.GetRawText()))}]");
        }

        return string.Join(";", parts);
    }

    private static string[] ExtractTokens(
        IReadOnlyDictionary<string, JsonElement> values,
        params string[] keys)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys)
        {
            if (!values.TryGetValue(key, out var element))
            {
                continue;
            }

            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    AddToken(tokens, element.GetString());
                    break;
                case JsonValueKind.True:
                    tokens.Add(key == IndexedKey ? "indexed" : key);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String))
                    {
                        AddToken(tokens, item.GetString());
                    }
                    break;
            }
        }

        return tokens.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void AddToken(HashSet<string> tokens, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            tokens.Add(value.Trim());
        }
    }

    private static MetadataCompatibilityFinding Finding(
        string code,
        MetadataCompatibilityFindingSeverity severity,
        MetadataCompatibilityFindingKind kind,
        string semanticId,
        MetadataSemanticArtifactKind semanticKind,
        string? parentSemanticId,
        string? displayName,
        string message,
        MetadataCompatibilityValue expected,
        MetadataCompatibilityValue actual,
        MetadataCompatibilityRequiredAction requiredAction,
        MetadataCompatibilityCoverageState coverageState)
        => new()
        {
            Code = code,
            Severity = severity,
            Kind = kind,
            AffectedSemanticId = semanticId,
            AffectedSemanticKind = semanticKind,
            AffectedParentSemanticId = parentSemanticId,
            DisplayName = displayName,
            Message = message,
            Expected = expected,
            Actual = actual,
            RequiredAction = requiredAction,
            CoverageState = coverageState,
        };

    private static MetadataCompatibilityValue Value(
        string label,
        string? value,
        IReadOnlyDictionary<string, string>? details = null)
        => new()
        {
            Label = label,
            Value = value,
            Details = details ?? new Dictionary<string, string>(),
        };

    private static string FormatTemporal(MetadataV2TemporalFields fields)
        => string.Join(
            ",",
            new[]
            {
                fields.StartTimeField,
                fields.EndTimeField,
                fields.TrackIdField,
            }.Where(static value => !string.IsNullOrWhiteSpace(value)));

    private static string FormatPublicationRoute(MetadataV2Layer publication)
        => string.Concat(
            publication.ResourceId,
            "|",
            publication.ServiceId,
            "|",
            publication.Path ?? string.Empty,
            "|",
            publication.ServiceLocalId ?? string.Empty,
            "|",
            publication.LayerIndex?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

    private static string SafeLocator(string? locator)
    {
        if (string.IsNullOrWhiteSpace(locator))
        {
            return string.Empty;
        }

        var trimmed = locator.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal) ||
            trimmed.StartsWith('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("connectionstring", StringComparison.OrdinalIgnoreCase))
        {
            return "[redacted]";
        }

        return trimmed.Length <= 96 ? trimmed : string.Concat(trimmed.AsSpan(0, 93), "...");
    }

    private static string? BoolToString(bool? value)
        => value?.ToString(CultureInfo.InvariantCulture);

    private static int SeverityRank(MetadataCompatibilityFindingSeverity severity)
        => severity switch
        {
            MetadataCompatibilityFindingSeverity.Error => 3,
            MetadataCompatibilityFindingSeverity.Warning => 2,
            _ => 1,
        };

    private sealed record ResolvedArtifact(
        string SemanticId,
        MetadataSemanticArtifactKind Kind,
        string? DisplayName,
        MetadataV2Object? Resource = null,
        MetadataV2Object? ParentResource = null,
        MetadataV2Field? Field = null,
        MetadataV2Service? Service = null,
        MetadataV2Layer? Publication = null,
        MetadataV2Catalog? Catalog = null,
        MetadataV2Policy? Policy = null,
        MetadataV2Role? Role = null)
    {
        public static ResolvedArtifact ForField(string semanticId, MetadataV2Object parent, MetadataV2Field field)
            => new(
                semanticId,
                MetadataSemanticArtifactKind.Field,
                field.Title ?? field.Name,
                ParentResource: parent,
                Field: field);
    }

    private sealed record DependentState(
        string SemanticId,
        MetadataSemanticArtifactKind SemanticKind,
        string? DisplayName,
        MetadataCompatibilityFindingSeverity ImpactSeverity,
        string Reason,
        string ViaSemanticId,
        string RelationshipKind)
    {
        public MetadataAffectedDependent ToDependent()
            => new()
            {
                SemanticId = SemanticId,
                SemanticKind = SemanticKind,
                DisplayName = DisplayName,
                ImpactSeverity = ImpactSeverity,
                Reason = Reason,
                ViaSemanticId = ViaSemanticId,
                RelationshipKind = RelationshipKind,
            };
    }
}
