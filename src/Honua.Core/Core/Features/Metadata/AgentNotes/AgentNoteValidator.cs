// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Mcp.Provenance;

namespace Honua.Core.Features.Metadata.AgentNotes;

public static partial class AgentNoteValidator
{
    public static IReadOnlyList<string> Validate(AgentNoteDocument note)
    {
        ArgumentNullException.ThrowIfNull(note);

        var errors = new List<string>();
        ValidateHeader(note, errors);
        ValidateCommonCollections(note, errors);

        if (string.Equals(note.Kind, AgentNoteConstants.LayerKind, StringComparison.Ordinal))
        {
            ValidateLayerDetails(note.LayerDetails, errors);
        }
        else if (string.Equals(note.Kind, AgentNoteConstants.OperationKind, StringComparison.Ordinal))
        {
            ValidateOperationDetails(note.OperationDetails, errors);
        }

        return errors;
    }

    public static void EnsureValid(AgentNoteDocument note)
    {
        var errors = Validate(note);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid agent note: " + string.Join("; ", errors));
        }
    }

    public static IReadOnlyList<string> ValidateSerializedJson(JsonElement root)
    {
        var errors = new List<string>();
        CheckForbiddenKeys(root, "$", errors);
        return errors;
    }

    private static void ValidateHeader(AgentNoteDocument note, List<string> errors)
    {
        if (!string.Equals(note.Schema, AgentNoteConstants.Schema, StringComparison.Ordinal))
        {
            errors.Add($"schema must equal '{AgentNoteConstants.Schema}'.");
        }

        if (note.Kind is not (AgentNoteConstants.LayerKind or AgentNoteConstants.OperationKind))
        {
            errors.Add("kind must be 'layer' or 'operation'.");
        }

        if (!IdRegex().IsMatch(note.Id ?? string.Empty))
        {
            errors.Add("id does not match the v1 identifier pattern.");
        }

        CheckBounds(note.Title, new Bounds(1, 256, "title"), errors);
        ValidateSourceCatalog(note.SourceCatalog, errors);
        ValidateStableUrls(note.StableUrls, errors);
    }

    private static void ValidateSourceCatalog(AgentNoteSourceCatalog? catalog, List<string> errors)
    {
        if (catalog is null)
        {
            errors.Add("source_catalog is required.");
            return;
        }

        CheckBounds(catalog.Path, new Bounds(1, 256, "source_catalog.path"), errors);
        if (!Sha256Regex().IsMatch(catalog.Sha256 ?? string.Empty))
        {
            errors.Add("source_catalog.sha256 must be a lowercase sha256 digest.");
        }
    }

    private static void ValidateStableUrls(AgentNoteStableUrls? urls, List<string> errors)
    {
        if (urls is null)
        {
            errors.Add("stable_urls is required.");
            return;
        }

        if (!PathRegex().IsMatch(urls.Metadata ?? string.Empty))
        {
            errors.Add("stable_urls.metadata must be a sanitized absolute path.");
        }

        if (!McpUriRegex().IsMatch(urls.McpResource ?? string.Empty))
        {
            errors.Add("stable_urls.mcp_resource must match honua://...");
        }
    }

    private static void ValidateCommonCollections(AgentNoteDocument note, List<string> errors)
    {
        ValidateCapabilities(note.DeclaredCapabilities, errors);
        ValidateQueryPatterns(note.QueryPatterns, errors);
        ValidateCaveats(note.Caveats, errors);
    }

    private static void ValidateCapabilities(IReadOnlyList<string>? capabilities, List<string> errors)
    {
        if (capabilities is not { Count: > 0 })
        {
            errors.Add("declared_capabilities must be a non-empty array.");
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cap in capabilities)
        {
            CheckBounds(cap, new Bounds(1, 128, "declared_capabilities[]"), errors);
            if (cap is not null && !seen.Add(cap))
            {
                errors.Add($"duplicate declared capability '{cap}'.");
            }
        }
    }

    private static void ValidateQueryPatterns(IReadOnlyList<AgentNoteQueryPattern>? patterns, List<string> errors)
    {
        if (patterns is null)
        {
            errors.Add("query_patterns is required.");
            return;
        }

        for (var i = 0; i < patterns.Count; i++)
        {
            var pattern = patterns[i];
            CheckBounds(pattern.Protocol, new Bounds(1, 64, $"query_patterns[{i}].protocol"), errors);
            CheckBounds(pattern.Description, new Bounds(1, 256, $"query_patterns[{i}].description"), errors);
            CheckBounds(pattern.Command, new Bounds(1, 512, $"query_patterns[{i}].command"), errors);
        }
    }

    private static void ValidateCaveats(IReadOnlyList<string>? caveats, List<string> errors)
    {
        if (caveats is null)
        {
            errors.Add("caveats is required.");
            return;
        }

        foreach (var caveat in caveats)
        {
            CheckBounds(caveat, new Bounds(0, 512, "caveats[]"), errors);
        }
    }

    private static void ValidateLayerDetails(AgentNoteLayerDetails? details, List<string> errors)
    {
        if (details is null)
        {
            errors.Add("kind='layer' requires layer_details.");
            return;
        }

        if (details.StorageSrid < 1)
        {
            errors.Add("layer_details.storage_srid must be >= 1.");
        }

        CheckBounds(details.ReprojectionPolicy, new Bounds(1, 256, "layer_details.reprojection_policy"), errors);
        CheckBounds(details.IdAllocation, new Bounds(1, 128, "layer_details.id_allocation"), errors);

        if (details.License is not null)
        {
            CheckBounds(details.License, new Bounds(0, 256, "layer_details.license"), errors);
        }

        if (details.Attribution is not null)
        {
            CheckBounds(details.Attribution, new Bounds(0, 512, "layer_details.attribution"), errors);
        }

        if (details.Fields is null)
        {
            errors.Add("layer_details.fields is required.");
            return;
        }

        for (var i = 0; i < details.Fields.Count; i++)
        {
            CheckBounds(details.Fields[i].Name, new Bounds(1, 128, $"layer_details.fields[{i}].name"), errors);
            CheckBounds(details.Fields[i].Type, new Bounds(1, 64, $"layer_details.fields[{i}].type"), errors);
        }
    }

    private static void ValidateOperationDetails(AgentNoteOperationDetails? details, List<string> errors)
    {
        if (details is null)
        {
            errors.Add("kind='operation' requires operation_details.");
            return;
        }

        CheckBounds(details.CapabilityKey, new Bounds(1, 128, "operation_details.capability_key"), errors);
        CheckBounds(details.Category, new Bounds(1, 64, "operation_details.category"), errors);
        CheckBounds(details.Edition, new Bounds(1, 64, "operation_details.edition"), errors);

        if (details.Status is not null)
        {
            CheckBounds(details.Status, new Bounds(1, 64, "operation_details.status"), errors);
        }

        if (details.MaturityImplemented < 0 || details.MaturityExperimental < 0 || details.EntryCount < 0)
        {
            errors.Add("operation_details counts must be non-negative.");
        }
    }

    private static void CheckForbiddenKeys(JsonElement element, string path, List<string> errors)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (McpReplayableRequestSanitizer.IsForbiddenSecretKey(prop.Name))
                {
                    errors.Add($"forbidden secret key '{prop.Name}' at {path}.");
                }

                CheckForbiddenKeys(prop.Value, $"{path}.{prop.Name}", errors);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var item in element.EnumerateArray())
            {
                CheckForbiddenKeys(item, $"{path}[{idx}]", errors);
                idx++;
            }
        }
    }

    private readonly record struct Bounds(int Min, int Max, string Field);

    private static void CheckBounds(string? value, Bounds bounds, List<string> errors)
    {
        if (value is null || value.Length < bounds.Min || value.Length > bounds.Max)
        {
            errors.Add($"{bounds.Field} must have length in [{bounds.Min}, {bounds.Max}].");
        }
    }

    [GeneratedRegex("^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Regex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:/-]{0,199}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdRegex();

    [GeneratedRegex(@"^/[^\s?#]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PathRegex();

    [GeneratedRegex("^honua://[A-Za-z0-9._/-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex McpUriRegex();
}
