// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.Diagnostics;

namespace Honua.Server.Features.Admin.Jobs;

internal enum DiagnosticInputExportMode
{
    MetadataOnly,
    IncludeBytes,
}

internal static partial class ConsoleJobDiagnosticInputExtractor
{
    private const string GeoJsonMediaType = "application/geo+json";
    private const string JsonMediaType = "application/json";
    private const string PlainTextMediaType = "text/plain";

    public static List<GpDiagnosticInputDraft> Extract(
        ExecutionJobRecord job,
        ConsoleJobDiagnostics projection,
        DiagnosticInputExportMode mode)
    {
        var inputs = new List<GpDiagnosticInputDraft>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        AppendStepInputs(job.Spec.Parameters, mode, (inputs, seenIds));
        AppendExtraParameterInputs(job.Spec.Parameters, mode, (inputs, seenIds));
        AppendResourceInputs(projection.Identity.ResourceRefs, (inputs, seenIds));
        return inputs;
    }

    private static void AppendStepInputs(
        IReadOnlyDictionary<string, string>? parameters,
        DiagnosticInputExportMode mode,
        (List<GpDiagnosticInputDraft> Inputs, HashSet<string> Seen) target)
    {
        var stepInputs = CollectStepInputs(parameters);
        var multiStep = stepInputs.Select(static item => item.StepIndex).Distinct().Count() > 1;
        foreach (var (stepIndex, name, value) in stepInputs)
        {
            var id = multiStep
                ? string.Create(CultureInfo.InvariantCulture, $"{stepIndex}.{name}")
                : name;
            if (!target.Seen.Add(id))
            {
                continue;
            }

            target.Inputs.Add(BuildParameterInput(
                new ParameterInputCandidate { Id = id, Role = "input", ParameterName = name, Value = value },
                mode));
        }
    }

    private static void AppendExtraParameterInputs(
        IReadOnlyDictionary<string, string>? parameters,
        DiagnosticInputExportMode mode,
        (List<GpDiagnosticInputDraft> Inputs, HashSet<string> Seen) target)
    {
        if (parameters is null)
        {
            return;
        }

        foreach (var (key, value) in parameters.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (IsEnvironmentOrTokenKey(key))
            {
                continue;
            }

            var candidate = ToExtraCandidate(key, value);
            if (candidate is not null && target.Seen.Add(candidate.Id))
            {
                target.Inputs.Add(BuildParameterInput(candidate, mode));
            }
        }
    }

    private static bool IsEnvironmentOrTokenKey(string key)
        => key.StartsWith(CustomCodeJobContract.EnvParamPrefix, StringComparison.Ordinal)
            || string.Equals(key, CustomCodeJobContract.JobTokenEnvParam, StringComparison.Ordinal);

    private static ParameterInputCandidate? ToExtraCandidate(string key, string value)
    {
        if (key.StartsWith(ExecutionJobParameterKeys.GeoprocessingStepRasterSourcePrefix, StringComparison.Ordinal))
        {
            var suffix = key[ExecutionJobParameterKeys.GeoprocessingStepRasterSourcePrefix.Length..];
            return new ParameterInputCandidate
            {
                Id = "raster:" + suffix,
                Role = "raster-source",
                ParameterName = suffix,
                Value = value,
                ExplicitMediaType = JsonMediaType,
            };
        }

        return string.Equals(key, CustomCodeJobContract.ParamsJsonParam, StringComparison.Ordinal)
            ? new ParameterInputCandidate
            {
                Id = "params",
                Role = "customcode-params",
                ParameterName = "params",
                Value = value,
                ExplicitMediaType = JsonMediaType,
            }
            : null;
    }

    private static void AppendResourceInputs(
        string[] resourceRefs,
        (List<GpDiagnosticInputDraft> Inputs, HashSet<string> Seen) target)
    {
        var nextIndex = 0;
        foreach (var reference in resourceRefs)
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                continue;
            }

            var (id, updatedIndex) = NextUniqueResourceId(nextIndex, target.Seen);
            nextIndex = updatedIndex;
            target.Inputs.Add(new GpDiagnosticInputDraft
            {
                Id = id,
                Role = "resource-ref",
                Reference = reference,
            });
        }
    }

    private static (string Id, int NextIndex) NextUniqueResourceId(int startIndex, HashSet<string> seen)
    {
        var index = startIndex;
        var id = string.Create(CultureInfo.InvariantCulture, $"resource-{index}");
        while (!seen.Add(id))
        {
            index++;
            id = string.Create(CultureInfo.InvariantCulture, $"resource-{index}");
        }

        return (id, index + 1);
    }

    private static List<(int StepIndex, string Name, string Value)> CollectStepInputs(
        IReadOnlyDictionary<string, string>? parameters)
    {
        var result = new List<(int StepIndex, string Name, string Value)>();
        if (parameters is null)
        {
            return result;
        }

        var prefix = ExecutionJobParameterKeys.GeoprocessingStepInputPrefix;
        foreach (var (key, value) in parameters.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (ParseStepInputKey(key, prefix) is { } parsed)
            {
                result.Add((parsed.StepIndex, parsed.Name, value ?? string.Empty));
            }
        }

        return result;
    }

    private static (int StepIndex, string Name)? ParseStepInputKey(string key, string prefix)
    {
        if (!key.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var remainder = key[prefix.Length..];
        var dot = remainder.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot == remainder.Length - 1)
        {
            return null;
        }

        return int.TryParse(remainder[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var stepIndex)
            ? (stepIndex, remainder[(dot + 1)..])
            : null;
    }

    private static GpDiagnosticInputDraft BuildParameterInput(
        ParameterInputCandidate candidate,
        DiagnosticInputExportMode mode)
    {
        var mediaType = candidate.ExplicitMediaType ?? InferMediaType(candidate.Value);
        if (SensitiveParameterName().IsMatch(candidate.ParameterName))
        {
            return new GpDiagnosticInputDraft
            {
                Id = candidate.Id,
                Role = candidate.Role,
                MediaType = mediaType,
                Reference = GpDiagnosticRedactor.Redacted,
            };
        }

        if (mode == DiagnosticInputExportMode.MetadataOnly && GpDiagnosticRedactor.ContainsSecret(candidate.Value))
        {
            // Emit an opaque marker only; never copy parameter payloads into metadata-only references.
            return new GpDiagnosticInputDraft
            {
                Id = candidate.Id,
                Role = candidate.Role,
                MediaType = mediaType,
                Reference = GpDiagnosticRedactor.Redacted,
            };
        }

        return new GpDiagnosticInputDraft
        {
            Id = candidate.Id,
            Role = candidate.Role,
            MediaType = mediaType,
            Content = Encoding.UTF8.GetBytes(candidate.Value),
        };
    }

    private static string InferMediaType(string value)
    {
        var trimmed = value.AsSpan().TrimStart();
        if (trimmed.StartsWith("{") || trimmed.StartsWith("["))
        {
            return value.Contains("\"FeatureCollection\"", StringComparison.Ordinal)
                || value.Contains("\"Feature\"", StringComparison.Ordinal)
                ? GeoJsonMediaType
                : JsonMediaType;
        }

        return PlainTextMediaType;
    }

    private sealed record ParameterInputCandidate
    {
        public required string Id { get; init; }
        public required string Role { get; init; }
        public required string ParameterName { get; init; }
        public required string Value { get; init; }
        public string? ExplicitMediaType { get; init; }
    }

    [GeneratedRegex(
        "password|passwd|secret|token|authorization|credential|connection|api[-_]?key",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100)]
    private static partial Regex SensitiveParameterName();
}
