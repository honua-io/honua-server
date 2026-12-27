// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Metadata.Domain.V2;

public static partial class MetadataV2GraphValidator
{
    private readonly record struct PolicyIdCheck(IReadOnlyList<string>? Ids, HashSet<string> DeclaredPolicyIds);

    private readonly record struct FieldSlot(string? FieldName, string Slot);

    private readonly record struct StyleEncodingTarget(
        MetadataV2StyleEncoding? Encoding,
        int Index,
        Dictionary<string, MetadataV2StorageBinding> BindingsById);

    private readonly record struct StyleBindingTarget(
        string StorageBindingId,
        int Index,
        Dictionary<string, MetadataV2StorageBinding> BindingsById);

    private static void ValidatePrimaryStorageBinding(
        List<string> errors,
        MetadataV2Object resource,
        Dictionary<string, MetadataV2StorageBinding> storageBindingsById)
    {
        var storageBindingIds = resource.StorageBindingIds ?? Array.Empty<string>();
        var primaryId = resource.PrimaryStorageBindingId;
        if (string.IsNullOrEmpty(primaryId) || storageBindingIds.Contains(primaryId, StringComparer.Ordinal))
        {
            return;
        }

        errors.Add(
            $"resource '{resource.Metadata.Id}' primary storage binding '{primaryId}' must be listed in storageBindingIds.");

        if (!storageBindingsById.TryGetValue(primaryId, out var primaryBinding))
        {
            errors.Add(
                $"resource '{resource.Metadata.Id}' references missing primary storage binding '{primaryId}'.");
            return;
        }

        if (!string.Equals(primaryBinding.ResourceId, resource.Metadata.Id, StringComparison.Ordinal))
        {
            errors.Add(
                $"resource '{resource.Metadata.Id}' primary storage binding '{primaryId}' is owned by resource '{primaryBinding.ResourceId}'.");
        }
    }

    private static void ValidatePolicyReferences(
        List<string> errors,
        MetadataV2Graph graph,
        HashSet<string> policyIds)
    {
        foreach (var resource in graph.Resources)
        {
            ValidateEntityPolicyIds(errors, $"resource '{resource.Metadata.Id}'", new(resource.PolicyIds, policyIds));
        }

        foreach (var role in graph.Roles)
        {
            ValidateEntityPolicyIds(errors, $"role '{role.Metadata.Id}'", new(role.PolicyIds, policyIds));
        }
    }

    private static void ValidateEntityPolicyIds(
        List<string> errors,
        string ownerLabel,
        PolicyIdCheck check)
    {
        if (check.Ids is null)
        {
            return;
        }

        foreach (var policyId in check.Ids)
        {
            if (string.IsNullOrWhiteSpace(policyId))
            {
                errors.Add($"{ownerLabel} policyIds must not contain empty values.");
            }
            else if (!check.DeclaredPolicyIds.Contains(policyId))
            {
                errors.Add($"{ownerLabel} references missing policy '{policyId}'.");
            }
        }
    }

    private static void ValidatePermanentFilter(
        List<string> errors,
        string ownerLabel,
        MetadataV2PermanentFilter? filter)
    {
        if (filter is not null && MetadataV2PermanentFilterLanguages.Resolve(filter.Language) is null)
        {
            errors.Add($"{ownerLabel} permanentFilter.language '{filter.Language}' is not supported.");
        }
    }

    private static void ValidateResourceContingentValueGroups(List<string> errors, MetadataV2Object resource)
    {
        foreach (var group in resource.ContingentValueGroups)
        {
            if (group is null)
            {
                errors.Add($"resource '{resource.Metadata.Id}' contingentValueGroups must not contain null entries.");
                continue;
            }

            ValidateContingentGroupFields(errors, resource, group);
        }
    }

    private static void ValidateContingentGroupFields(
        List<string> errors,
        MetadataV2Object resource,
        MetadataV2ContingentValueGroup group)
    {
        foreach (var fieldName in group.Fields ?? [])
        {
            EnsureFieldDeclared(errors, resource, fieldName, "contingentValueGroups.fields");
        }

        foreach (var value in group.ContingentValues ?? [])
        {
            if (value?.Values is null)
            {
                continue;
            }

            foreach (var fieldName in value.Values.Keys)
            {
                EnsureFieldDeclared(errors, resource, fieldName, "contingentValueGroups.contingentValues.values");
            }
        }
    }

    private static void ValidateEditingField(
        List<string> errors,
        MetadataV2Object resource,
        FieldSlot target)
    {
        if (string.IsNullOrWhiteSpace(target.FieldName))
        {
            return;
        }

        var field = MetadataV2FieldSemantics.FindField(resource.SchemaFields, target.FieldName);
        if (field is null)
        {
            errors.Add($"resource '{resource.Metadata.Id}' {target.Slot} '{target.FieldName}' is not declared in schemaFields.");
            return;
        }

        if (field.Type == MetadataV2FieldType.Unknown)
        {
            return;
        }

        var validType = target.Slot switch
        {
            "editing.globalIdField" => field.Type == MetadataV2FieldType.Uuid,
            "editing.creatorField" or "editing.editorField" => field.Type == MetadataV2FieldType.String,
            "editing.createdAtField" or "editing.updatedAtField" => MetadataV2FieldSemantics.SupportsTime(field.Type),
            _ => true
        };
        if (!validType)
        {
            errors.Add($"resource '{resource.Metadata.Id}' {target.Slot} '{target.FieldName}' has incompatible type '{field.Type}'.");
        }
    }

    private static bool DeclaresEditCapability(IReadOnlyList<string>? capabilities)
        => capabilities is not null && capabilities.Any(static capability =>
            string.Equals(capability, MetadataV2EditCapabilities.Create, StringComparison.OrdinalIgnoreCase)
            || string.Equals(capability, MetadataV2EditCapabilities.Update, StringComparison.OrdinalIgnoreCase)
            || string.Equals(capability, MetadataV2EditCapabilities.Delete, StringComparison.OrdinalIgnoreCase)
            || string.Equals(capability, MetadataV2EditCapabilities.Editing, StringComparison.OrdinalIgnoreCase));

    private static void ValidateStyleResources(
        List<string> errors,
        MetadataV2Graph graph,
        Dictionary<string, MetadataV2StorageBinding> storageBindingsById)
    {
        var styleResources = ToUniqueDictionary(
            graph.Resources.Where(r => r.Type == MetadataV2ObjectType.Style),
            r => r.Metadata.Id);

        foreach (var resource in graph.Resources)
        {
            ValidateStyleReferences(errors, resource, styleResources);
            if (resource.Type == MetadataV2ObjectType.Style)
            {
                ValidateStyleDefinition(errors, resource, storageBindingsById);
            }
        }
    }

    private static void ValidateStyleReferences(
        List<string> errors,
        MetadataV2Object resource,
        Dictionary<string, MetadataV2Object> styleResources)
    {
        for (var i = 0; i < resource.StyleResourceIds.Count; i++)
        {
            var styleId = resource.StyleResourceIds[i];
            if (string.IsNullOrWhiteSpace(styleId))
            {
                errors.Add($"resource '{resource.Metadata.Id}' styleResourceIds[{i}] is empty.");
                continue;
            }

            if (!styleResources.ContainsKey(styleId))
            {
                errors.Add(
                    $"resource '{resource.Metadata.Id}' styleResourceIds[{i}] '{styleId}' is not a declared resource of type Style.");
            }
        }
    }

    private static void ValidateStyleDefinition(
        List<string> errors,
        MetadataV2Object resource,
        Dictionary<string, MetadataV2StorageBinding> storageBindingsById)
    {
        var style = resource.Style;
        if (style is null || style.Encodings.Count == 0)
        {
            errors.Add($"resource '{resource.Metadata.Id}' is type Style but has no style.encodings.");
            return;
        }

        if (!string.IsNullOrWhiteSpace(style.LegendUrl))
        {
            ValidateContactUrl(errors, $"resource '{resource.Metadata.Id}' style.legendUrl", style.LegendUrl);
        }

        for (var i = 0; i < style.Encodings.Count; i++)
        {
            ValidateStyleEncoding(errors, resource, new(style.Encodings[i], i, storageBindingsById));
        }
    }

    private static void ValidateStyleEncoding(
        List<string> errors,
        MetadataV2Object resource,
        StyleEncodingTarget target)
    {
        var encoding = target.Encoding;
        if (encoding is null)
        {
            errors.Add($"resource '{resource.Metadata.Id}' style.encodings[{target.Index}] is required.");
            return;
        }

        var hasBody = !string.IsNullOrEmpty(encoding.Body);
        var hasBinding = !string.IsNullOrEmpty(encoding.StorageBindingId);
        if (hasBody == hasBinding)
        {
            errors.Add(
                $"resource '{resource.Metadata.Id}' style.encodings[{target.Index}] must set exactly one of body or storageBindingId.");
        }

        if (hasBinding)
        {
            ValidateStyleEncodingBinding(errors, resource, new(encoding.StorageBindingId!, target.Index, target.BindingsById));
        }

        if (string.IsNullOrWhiteSpace(encoding.Encoding))
        {
            errors.Add($"resource '{resource.Metadata.Id}' style.encodings[{target.Index}].encoding is required.");
        }
        else if (!CanonicalStyleEncodings.Contains(encoding.Encoding) && !encoding.Encoding.StartsWith("x-", StringComparison.Ordinal))
        {
            errors.Add(NonCanonicalStyleEncodingMessage(resource.Metadata.Id, target.Index, encoding.Encoding));
        }
    }

    private static void ValidateStyleEncodingBinding(
        List<string> errors,
        MetadataV2Object resource,
        StyleBindingTarget target)
    {
        var resourceBindingIds = resource.StorageBindingIds ?? Array.Empty<string>();
        if (!resourceBindingIds.Contains(target.StorageBindingId, StringComparer.Ordinal))
        {
            errors.Add(
                $"resource '{resource.Metadata.Id}' style.encodings[{target.Index}].storageBindingId '{target.StorageBindingId}' must be listed in storageBindingIds.");
        }

        if (!target.BindingsById.TryGetValue(target.StorageBindingId, out var binding))
        {
            errors.Add(
                $"resource '{resource.Metadata.Id}' style.encodings[{target.Index}] references missing storage binding '{target.StorageBindingId}'.");
            return;
        }

        if (!string.Equals(binding.ResourceId, resource.Metadata.Id, StringComparison.Ordinal))
        {
            errors.Add(
                $"resource '{resource.Metadata.Id}' style.encodings[{target.Index}] uses storage binding '{target.StorageBindingId}' owned by resource '{binding.ResourceId}'.");
        }
    }

    private static void ValidateGovernanceMetadataUniversals(
        List<string> errors,
        MetadataV2Graph graph,
        IReadOnlyList<MetadataV2CustomFieldSchema> schemas)
    {
        foreach (var profile in graph.ProjectionProfiles)
        {
            ValidateOneMetadata(errors, new($"projection profile '{profile.Metadata.Id}'", "projectionProfile", schemas), profile.Metadata);
        }
        foreach (var policy in graph.Policies)
        {
            ValidateOneMetadata(errors, new($"policy '{policy.Metadata.Id}'", "policy", schemas), policy.Metadata);
        }
        foreach (var role in graph.Roles)
        {
            ValidateOneMetadata(errors, new($"role '{role.Metadata.Id}'", "role", schemas), role.Metadata);
        }
    }
}
