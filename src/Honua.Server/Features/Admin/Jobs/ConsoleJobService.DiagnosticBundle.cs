// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.Diagnostics;
using Honua.Server.Features.Console;

namespace Honua.Server.Features.Admin.Jobs;

internal sealed partial class ConsoleJobService
{
    private const string GeoJsonMediaType = "application/geo+json";
    private const string JsonMediaType = "application/json";
    private const string PlainTextMediaType = "text/plain";

    public async Task<ConsoleJobDiagnosticBundleExportResult?> ExportDiagnosticBundleAsync(
        HttpContext context,
        string jobId,
        ConsoleJobDiagnosticBundleRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);

        var includeInputData = ValidateBundleRequest(request);
        var job = await GetAuthorizedJobAsync(context.User, jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return null;
        }

        var actor = ConsolePrincipal.ResolveActorId(context.User);
        var exportRequest = includeInputData
            ? await AuthorizeInputExportAsync(context, job, (request.InputIds!, actor), cancellationToken)
                .ConfigureAwait(false)
            : null;

        var projection = await GetDiagnosticsAsync(
            context.User,
            context.Request.PathBase.Value ?? string.Empty,
            jobId,
            MaxDiagnosticEventLimit,
            eventCursor: null,
            cancellationToken).ConfigureAwait(false);
        if (projection is null)
        {
            return null;
        }

        var options = new GpDiagnosticBundleExportOptions
        {
            BundleJson = request.BundleJson,
            ContentClassification = request.ContentClassification,
            RedactionAcknowledged = request.RedactionAcknowledged,
            ShareWithSupport = request.ShareWithSupport,
            GrantedBy = actor,
            InputExport = exportRequest,
            Inputs = ExtractJobInputs(job, projection, includeInputData),
        };

        var bundleJson = GpDiagnosticBundleExporter.Export(projection, options).ToJson();
        var parsed = GpDiagnosticBundleDocument.Parse(bundleJson);
        var includedCount = parsed.Evidence?.InputExport?.Included.Count(static item => item.ContentIncluded) ?? 0;
        DiagnosticBundleExported(logger, job.OperationId, includeInputData, includedCount, exportRequest?.AuthorizedBy ?? "metadata-only");

        return new ConsoleJobDiagnosticBundleExportResult
        {
            BundleJson = bundleJson,
            CorrelationId = projection.CorrelationId,
            InputDataIncluded = parsed.Evidence?.InputDataIncluded ?? false,
            IncludedInputCount = includedCount,
        };
    }

    private static bool ValidateBundleRequest(ConsoleJobDiagnosticBundleRequest request)
    {
        if (request.IncludeInputData is not bool includeInputData)
        {
            throw new ArgumentException("includeInputData must be explicitly set to true or false.");
        }

        if (!includeInputData && request.InputIds is { Length: > 0 })
        {
            throw new ArgumentException("inputIds cannot be provided when includeInputData is false.");
        }

        if (includeInputData && (request.InputIds is null
            || request.InputIds.Length == 0
            || request.InputIds.Any(static id => string.IsNullOrWhiteSpace(id))))
        {
            throw new ArgumentException("inputIds must contain at least one non-empty input id when includeInputData is true.");
        }

        return includeInputData;
    }

    private async Task<GpDiagnosticInputExportRequest> AuthorizeInputExportAsync(
        HttpContext context,
        ExecutionJobRecord job,
        (string[] InputIds, string? Actor) target,
        CancellationToken cancellationToken)
    {
        var executeDecision = await approvalGate.CheckAuthorizationAsync(
            context.User,
            new OperatorAuthorizationRequest
            {
                ResourceType = OperatorResourceType.Job,
                Operation = OperatorOperation.Execute,
                ResourceId = job.OperationId,
            },
            cancellationToken).ConfigureAwait(false);
        if (!executeDecision.IsAllowed)
        {
            DiagnosticBundleExportDenied(logger, job.OperationId, "execute_permission_required");
            throw new GpDiagnosticExportUnauthorizedException(
                "Input data export requires execute permission for this job.");
        }

        var approval = approvalGate.EvaluateApproval(
            context,
            OperatorResourceType.Job,
            OperatorOperation.Execute,
            job.OperationId);
        if (approval is not null)
        {
            throw new ConsoleJobApprovalRequiredException(approval);
        }

        var redactedActor = GpDiagnosticRedactor.RedactIdentity(target.Actor);
        if (string.IsNullOrWhiteSpace(target.Actor)
            || redactedActor is null
            || !string.Equals(redactedActor, target.Actor.Trim(), StringComparison.Ordinal))
        {
            DiagnosticBundleExportDenied(logger, job.OperationId, "missing_operator_identity");
            throw new GpDiagnosticExportUnauthorizedException(
                "Input data export requires an attributable operator identity.");
        }

        return new GpDiagnosticInputExportRequest
        {
            IncludeInputData = true,
            AuthorizedBy = redactedActor,
            AuthorizedAt = timeProvider.GetUtcNow(),
            InputIds = target.InputIds.Select(static id => id.Trim()).ToArray(),
        };
    }

    private static List<GpDiagnosticInputDraft> ExtractJobInputs(
        ExecutionJobRecord job,
        ConsoleJobDiagnostics projection,
        bool includeInputData)
    {
        var inputs = new List<GpDiagnosticInputDraft>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        AppendStepInputs(job.Spec.Parameters, includeInputData, (inputs, seenIds));
        AppendExtraParameterInputs(job.Spec.Parameters, includeInputData, (inputs, seenIds));
        AppendResourceInputs(projection.Identity.ResourceRefs, (inputs, seenIds));
        return inputs;
    }

    private static void AppendStepInputs(
        IReadOnlyDictionary<string, string>? parameters,
        bool includeInputData,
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
                new ParameterInputCandidate(id, "input", name, value, null),
                includeInputData));
        }
    }

    private static void AppendExtraParameterInputs(
        IReadOnlyDictionary<string, string>? parameters,
        bool includeInputData,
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
            if (candidate is not null && target.Seen.Add(candidate.Value.Id))
            {
                target.Inputs.Add(BuildParameterInput(candidate.Value, includeInputData));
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
            return new ParameterInputCandidate("raster:" + suffix, "raster-source", suffix, value, JsonMediaType);
        }

        return string.Equals(key, CustomCodeJobContract.ParamsJsonParam, StringComparison.Ordinal)
            ? new ParameterInputCandidate("params", "customcode-params", "params", value, JsonMediaType)
            : null;
    }

    private static void AppendResourceInputs(
        string[] resourceRefs,
        (List<GpDiagnosticInputDraft> Inputs, HashSet<string> Seen) target)
    {
        var index = 0;
        foreach (var reference in resourceRefs)
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                continue;
            }

            var id = NextUniqueResourceId(ref index, target.Seen);
            target.Inputs.Add(new GpDiagnosticInputDraft
            {
                Id = id,
                Role = "resource-ref",
                Reference = reference,
            });
        }
    }

    private static string NextUniqueResourceId(ref int index, HashSet<string> seen)
    {
        var id = string.Create(CultureInfo.InvariantCulture, $"resource-{index}");
        while (!seen.Add(id))
        {
            index++;
            id = string.Create(CultureInfo.InvariantCulture, $"resource-{index}");
        }

        index++;
        return id;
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
            if (TryParseStepInputKey(key, prefix, out var stepIndex, out var name))
            {
                result.Add((stepIndex, name, value ?? string.Empty));
            }
        }

        return result;
    }

    private static bool TryParseStepInputKey(string key, string prefix, out int stepIndex, out string name)
    {
        stepIndex = 0;
        name = string.Empty;
        if (!key.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var remainder = key[prefix.Length..];
        var dot = remainder.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot == remainder.Length - 1)
        {
            return false;
        }

        if (!int.TryParse(remainder[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out stepIndex))
        {
            return false;
        }

        name = remainder[(dot + 1)..];
        return true;
    }

    private static GpDiagnosticInputDraft BuildParameterInput(
        ParameterInputCandidate candidate,
        bool includeInputData)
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

        var trimmed = candidate.Value.Trim();
        var hasCredential = trimmed.Length > 0
            && !string.Equals(GpDiagnosticRedactor.RedactIdentity(trimmed, trimmed.Length), trimmed, StringComparison.Ordinal);
        if (!includeInputData && hasCredential)
        {
            return new GpDiagnosticInputDraft
            {
                Id = candidate.Id,
                Role = candidate.Role,
                MediaType = mediaType,
                Reference = GpDiagnosticRedactor.RedactProse(candidate.Value, 2048),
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

    private readonly record struct ParameterInputCandidate(
        string Id,
        string Role,
        string ParameterName,
        string Value,
        string? ExplicitMediaType);

    [LoggerMessage(117008, LogLevel.Information, "Exported GP diagnostic bundle for job {JobId}; includeInputData={IncludeInputData}, includedInputCount={IncludedInputCount}, authorizedBy={AuthorizedBy}")]
    private static partial void DiagnosticBundleExported(
        ILogger logger,
        string jobId,
        bool includeInputData,
        int includedInputCount,
        string authorizedBy);

    [LoggerMessage(117009, LogLevel.Warning, "Denied GP diagnostic bundle input export for job {JobId}; reason={Reason}")]
    private static partial void DiagnosticBundleExportDenied(
        ILogger logger,
        string jobId,
        string reason);

    [GeneratedRegex(
        "password|passwd|secret|token|authorization|credential|connection|api[-_]?key",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100)]
    private static partial Regex SensitiveParameterName();
}
