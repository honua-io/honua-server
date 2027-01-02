// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Mcp.Provenance;

namespace Honua.Core.Features.Metadata.AgentNotes;

public static class OperationAgentNoteGenerator
{
    private static readonly FrozenDictionary<string, HonuaEdition> EditionsByEntitlementKey =
        FeatureCatalog.All.ToFrozenDictionary(
            static feature => feature.Key,
            static feature => feature.MinimumEdition,
            StringComparer.OrdinalIgnoreCase);

    public static AgentNoteDocument Generate(ProcessDefinition process, string? catalogVersion = null)
    {
        ArgumentNullException.ThrowIfNull(process);

        var processId = AgentNoteUntrustedTextSanitizer.SanitizeIdentifier(process.ProcessId, 180);
        var safePath = AgentNoteUntrustedTextSanitizer.SanitizeUriPathSegment(processId.Replace('.', '/'), 160);
        var safeProcessSegment = AgentNoteUntrustedTextSanitizer.SanitizeUriPathSegment(processId, 160);
        var title = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(process.Title, 256);
        if (title.Length == 0)
        {
            title = processId;
        }

        var capabilityKey = $"process.{processId}";
        var note = new AgentNoteDocument
        {
            Schema = AgentNoteConstants.Schema,
            Kind = AgentNoteConstants.OperationKind,
            Id = processId,
            Title = title,
            SourceCatalog = BuildSourceCatalog(process, catalogVersion),
            DeclaredCapabilities = BuildDeclaredCapabilities(process, capabilityKey),
            StableUrls = new AgentNoteStableUrls
            {
                Metadata = $"/ogc/processes/processes/{safeProcessSegment}/agents",
                McpResource = $"honua://operations/{safePath}/agents",
            },
            QueryPatterns = BuildQueryPatterns(process, processId),
            Caveats = BuildCaveats(process),
            OperationDetails = BuildOperationDetails(process, capabilityKey),
        };

        AgentNoteValidator.EnsureValid(note);
        return note;
    }

    private static AgentNoteSourceCatalog BuildSourceCatalog(ProcessDefinition process, string? catalogVersion)
    {
        var fingerprint = string.Create(
            CultureInfo.InvariantCulture,
            $"ver={catalogVersion ?? "v1"}|id={process.ProcessId}|cat={process.Category}|kind={process.ExecutionKind}|modes={process.SupportedExecutionModes}|params={process.Parameters.Count}|entitlement={process.RequiredEntitlementKey ?? string.Empty}");
        return new AgentNoteSourceCatalog
        {
            Path = AgentNoteConstants.LiveProcessCatalogPath,
            Sha256 = McpCanonicalDigest.ComputeText(fingerprint),
        };
    }

    private static List<string> BuildDeclaredCapabilities(ProcessDefinition process, string capabilityKey)
    {
        var capabilities = new HashSet<string>(StringComparer.Ordinal) { capabilityKey };
        AddEntryPointCapabilities(capabilities, process.SupportedEntryPoints);
        if ((process.SupportedExecutionModes & ProcessExecutionModes.Async) != 0)
        {
            capabilities.Add("mode:async");
        }

        if ((process.SupportedExecutionModes & ProcessExecutionModes.Sync) != 0)
        {
            capabilities.Add("mode:sync");
        }

        foreach (var kind in process.OutputArtifactKinds)
        {
            capabilities.Add($"output:{kind.ToString().ToLowerInvariant()}");
        }

        var ordered = capabilities.ToList();
        ordered.Sort(StringComparer.Ordinal);
        return ordered;
    }

    private static void AddEntryPointCapabilities(HashSet<string> capabilities, ProcessEntryPoints entryPoints)
    {
        if ((entryPoints & ProcessEntryPoints.Job) != 0)
        {
            capabilities.Add("entrypoint:job");
        }

        if ((entryPoints & ProcessEntryPoints.Protocol) != 0)
        {
            capabilities.Add("entrypoint:protocol");
        }

        if ((entryPoints & ProcessEntryPoints.Workflow) != 0)
        {
            capabilities.Add("entrypoint:workflow");
        }
    }

    private static List<AgentNoteQueryPattern> BuildQueryPatterns(ProcessDefinition process, string processId)
    {
        var patterns = new List<AgentNoteQueryPattern>
        {
            new()
            {
                Protocol = "mcp",
                Description = "Inspect full parameter schema in the live process catalog before planning.",
                Command = "resources/read(uri=\"honua://catalog/processes\")",
            },
            new()
            {
                Protocol = "mcp",
                Description = "Validate a plan targeting this process before execution.",
                Command = $"honua_validate_plan(processId=\"{processId}\")",
            },
        };

        if ((process.SupportedEntryPoints & ProcessEntryPoints.Job) != 0)
        {
            patterns.Add(new AgentNoteQueryPattern
            {
                Protocol = "mcp",
                Description = "Start a tracked job for this process and retrieve provenance with honua_get_job_results.",
                Command = $"honua_start_process(processId=\"{processId}\")",
            });
        }

        return patterns;
    }

    private static List<string> BuildCaveats(ProcessDefinition process)
    {
        var caveats = new List<string>();
        if (process.ExecutionTier == ProcessExecutionTier.Mutating)
        {
            caveats.Add("Mutating process: requires governed proposal or explicit operator authorization.");
        }

        if (process.ExecutionKind == ProcessExecutionKind.Unavailable)
        {
            var reason = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(process.ExecutionCapabilityReason, 300);
            caveats.Add(reason.Length > 0
                ? $"Process is currently unavailable: {reason}"
                : "Process is currently unavailable on this server.");
        }

        if (!string.IsNullOrWhiteSpace(process.ConfigurationDependency))
        {
            var dep = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(process.ConfigurationDependency, 128);
            caveats.Add($"Requires server configuration dependency: {dep}.");
        }

        var requiredParams = process.Parameters
            .Where(static p => p.Required)
            .Select(static p => AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(p.Name, 64))
            .Where(static n => n.Length > 0)
            .ToArray();
        if (requiredParams.Length > 0)
        {
            caveats.Add(AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(
                "Required parameters: " + string.Join(", ", requiredParams) + ".",
                512));
        }

        return caveats;
    }

    private static AgentNoteOperationDetails BuildOperationDetails(ProcessDefinition process, string capabilityKey)
    {
        var category = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(process.Category, 64);
        if (category.Length == 0)
        {
            category = "Geoprocessing";
        }

        var isAvailable = process.ExecutionKind != ProcessExecutionKind.Unavailable;
        return new AgentNoteOperationDetails
        {
            CapabilityKey = capabilityKey.Length <= 128 ? capabilityKey : capabilityKey[..128],
            Category = category,
            Edition = ResolveEdition(process),
            Status = isAvailable ? "available" : "unavailable",
            MaturityImplemented = isAvailable ? 1 : 0,
            MaturityExperimental = 0,
            EntryCount = process.Parameters.Count,
        };
    }

    private static string ResolveEdition(ProcessDefinition process)
    {
        if (!string.IsNullOrWhiteSpace(process.RequiredEntitlementKey)
            && EditionsByEntitlementKey.TryGetValue(process.RequiredEntitlementKey, out var edition))
        {
            return edition.ToString();
        }

        return HonuaEdition.Community.ToString();
    }
}
