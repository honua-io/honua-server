// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Proto = Geospatial.V1;
using DomainPlan = Honua.Core.Features.Geoprocessing.Domain.AnalysisPlan;
using DomainPlanStep = Honua.Core.Features.Geoprocessing.Domain.AnalysisPlanStep;

namespace Honua.Geoprocessing;

internal static class GeoprocessingConversionHelpers
{
    internal const string ErrorCodeDetailKey = "error_code";

    private const double MaxEstimatedSeconds = 1e15;

    // -----------------------------------------------------------------------
    // Proto → Domain
    // -----------------------------------------------------------------------

    public static DomainPlan ToDomainPlan(Proto.ExecutionPlan proto)
    {
        var steps = proto.Steps.Count == 0
            ? (IReadOnlyList<DomainPlanStep>)[]
            : proto.Steps.Select(ToDomainPlanStep).ToArray();

        var outputs = proto.ExpectedOutputs.Count == 0
            ? (IReadOnlyList<ArtifactKind>)[]
            : proto.ExpectedOutputs.Select(ToDomainArtifactKind).ToArray();

        return new DomainPlan
        {
            PlanId = proto.PlanId,
            IntentId = string.IsNullOrWhiteSpace(proto.SpecVersion) ? proto.PlanId : proto.SpecVersion,
            Steps = steps,
            Outputs = outputs,
            Warnings = []
        };
    }

    private static DomainPlanStep ToDomainPlanStep(Proto.PlanStep proto)
    {
        var inputs = proto.Inputs.Count == 0
            ? new Dictionary<string, string>()
            : proto.Inputs
                .Where(kv => !IsProcessIdInput(kv.Key))
                .ToDictionary(kv => kv.Key, kv => ToDomainInputValue(kv.Value), StringComparer.Ordinal);

        return new DomainPlanStep
        {
            StepId = proto.StepId,
            Kind = ToDomainPlanStepKind(proto.Kind),
            ProcessId = ResolveProcessId(proto),
            Inputs = inputs,
            DependsOn = proto.Dependencies.Count == 0 ? [] : proto.Dependencies.ToArray()
        };
    }

    // -----------------------------------------------------------------------
    // Domain → Proto
    // -----------------------------------------------------------------------

    public static Proto.ValidateResponse ToProtoValidateResponse(PlanValidationResult result)
    {
        var response = new Proto.ValidateResponse
        {
            Valid = result.IsExecutable
        };

        foreach (var violation in result.Violations)
        {
            response.Issues.Add(ToProtoPlanValidationIssue(violation, Proto.Severity.Error));
        }

        foreach (var warning in result.Warnings)
        {
            response.Issues.Add(new Proto.PlanValidationIssue
            {
                Message = warning,
                Severity = Proto.Severity.Warning
            });
        }

        return response;
    }

    public static Proto.DryRunResponse ToProtoDryRunResponse(DryRunResult result)
    {
        var response = new Proto.DryRunResponse
        {
            Valid = true,
            Result = new Proto.DryRunResult
            {
                EstimatedDurationSeconds = ToWholeSeconds(result.EstimatedDurationSeconds)
            }
        };

        foreach (var artifact in result.EstimatedArtifacts)
        {
            response.Result.EstimatedArtifacts.Add(new Proto.EstimatedArtifact
            {
                ArtifactClass = ToProtoArtifactClass(artifact)
            });
        }

        foreach (var sideEffect in result.SideEffects)
        {
            response.Result.SideEffects.Add(new Proto.SideEffect { Description = sideEffect });
        }

        return response;
    }

    public static Proto.DryRunResponse ToProtoDryRunResponse(PlanValidationResult result)
    {
        var response = new Proto.DryRunResponse
        {
            Valid = result.IsExecutable
        };

        foreach (var violation in result.Violations)
        {
            response.Issues.Add(ToProtoPlanValidationIssue(violation, Proto.Severity.Error));
        }

        foreach (var warning in result.Warnings)
        {
            response.Issues.Add(new Proto.PlanValidationIssue
            {
                Message = warning,
                Severity = Proto.Severity.Warning
            });
        }

        return response;
    }

    public static Proto.SubmitJobResponse ToProtoSubmitJobResponse(ExecutionJobRecord job)
        => new()
        {
            JobId = job.OperationId,
            State = ToProtoJobState(job.Status)
        };

    public static Proto.GetJobResponse ToProtoGetJobResponse(ExecutionJobRecord job)
        => new()
        {
            JobId = job.OperationId,
            State = ToProtoJobState(job.Status),
            Progress = ToProtoJobProgress(job)
        };

    public static Proto.GetJobResultResponse ToProtoGetJobResultResponse(string jobId, AnalysisResultPackage package)
    {
        var response = new Proto.GetJobResultResponse { JobId = jobId };

        if (package.Status is GeoprocessingWorkflowStatus.Failed or GeoprocessingWorkflowStatus.Cancelled)
        {
            if (package.Errors.Count == 0)
            {
                var kind = package.Status == GeoprocessingWorkflowStatus.Cancelled
                    ? GeoprocessingErrorKind.Cancelled
                    : GeoprocessingErrorKind.ExecutionFailed;

                var synthetic = new Proto.ErrorDetail
                {
                    Code = ToProtoErrorCode(kind),
                    Category = Proto.ErrorCategory.Execution,
                    Message = package.Summary.Description ?? package.Summary.Title,
                    Retryability = package.Status == GeoprocessingWorkflowStatus.Cancelled
                        ? Proto.Retryability.FixPlanAndRetry
                        : Proto.Retryability.TransientBackendError
                };
                synthetic.Details[ErrorCodeDetailKey] = ToProtoErrorCodeSymbol(kind);
                response.Error = synthetic;
            }
            else
            {
                response.Error = ToProtoErrorDetail(package.Errors[0]);
            }

            return response;
        }

        response.Result = ToProtoExecutionResult(package);
        return response;
    }

    // -----------------------------------------------------------------------
    // Individual type conversions
    // -----------------------------------------------------------------------

    // An estimate that is not a finite count of seconds a long can hold reads as unknown (zero).
    private static long ToWholeSeconds(double seconds)
        => double.IsFinite(seconds) && seconds is > 0 and < MaxEstimatedSeconds ? (long)Math.Ceiling(seconds) : 0;

    private static Proto.JobProgress ToProtoJobProgress(ExecutionJobRecord job)
    {
        var progress = new Proto.JobProgress
        {
            JobId = job.OperationId,
            State = ToProtoJobState(job.Status),
            ProgressPercent = job.PercentComplete is { } percent && double.IsFinite(percent)
                ? (int)Math.Clamp(Math.Round(percent), 0, 100)
                : 0,
            StartedAt = job.CreatedAt.ToUnixTimeMilliseconds(),
            UpdatedAt = job.UpdatedAt.ToUnixTimeMilliseconds()
        };

        if (!string.IsNullOrWhiteSpace(job.CurrentPhase))
        {
            progress.Message = job.CurrentPhase;
        }

        return progress;
    }

    private static Proto.ExecutionResult ToProtoExecutionResult(AnalysisResultPackage package)
    {
        var proto = new Proto.ExecutionResult
        {
            ResultId = package.ResultPackageId,
            Status = ToProtoJobState(package.Status),
            Summary = package.Summary.Description ?? package.Summary.Title,
            Provenance = ToProtoProvenance(package.Provenance)
        };

        for (var i = 0; i < package.Assumptions.Count; i++)
        {
            proto.Assumptions.Add(new Proto.Assumption
            {
                AssumptionId = $"assumption-{i + 1}",
                Description = package.Assumptions[i]
            });
        }

        foreach (var artifact in package.Artifacts)
        {
            proto.Artifacts.Add(ToProtoArtifactRef(artifact));
        }

        foreach (var error in package.Errors)
        {
            proto.StageResults.Add(new Proto.StageResult
            {
                NodeId = error.StepId ?? "",
                State = Proto.StageState.Failed,
                Error = ToProtoErrorDetail(error)
            });
        }

        return proto;
    }

    private static Proto.ArtifactRef ToProtoArtifactRef(ArtifactRef artifact)
        => new()
        {
            ArtifactId = artifact.ArtifactId,
            ArtifactClass = ToProtoArtifactClass(artifact.Kind),
            ArtifactVersion = 1,
            ProducerRef = artifact.Uri ?? artifact.Label
        };

    private static Proto.ProvenanceRecord ToProtoProvenance(ProvenanceRecord provenance)
    {
        var proto = new Proto.ProvenanceRecord();

        proto.SourceDatasetRefs.AddRange(provenance.Sources.Select(source => source.SourceId));
        proto.ProcessDefinitionRefs.AddRange(provenance.ProcessDefinitions);
        proto.Assumptions.AddRange(provenance.Assumptions.Select((assumption, index) => new Proto.Assumption
        {
            AssumptionId = $"assumption-{index + 1}",
            Description = assumption
        }));

        if (provenance.ExecutedAt.HasValue)
        {
            proto.ExecutedAt = provenance.ExecutedAt.Value.ToUnixTimeMilliseconds();
        }

        return proto;
    }

    private static Proto.ErrorDetail ToProtoErrorDetail(GeoprocessingError error)
    {
        var detail = new Proto.ErrorDetail
        {
            Code = ToProtoErrorCode(error.Kind),
            Category = ToProtoErrorCategory(error.Kind),
            Message = error.Message,
            NodeId = error.StepId ?? "",
            Retryability = ToProtoRetryability(error.Kind)
        };

        detail.Details[ErrorCodeDetailKey] = ToProtoErrorCodeSymbol(error.Kind);
        return detail;
    }

    private static Proto.PlanValidationIssue ToProtoPlanValidationIssue(
        GeoprocessingValidationFailure failure,
        Proto.Severity severity)
        => new()
        {
            Field = failure.FieldPath ?? "",
            Message = failure.Message,
            Severity = severity
        };

    // -----------------------------------------------------------------------
    // Enum conversions
    // -----------------------------------------------------------------------

    private static AnalysisPlanStepKind ToDomainPlanStepKind(string kind) => NormalizeToken(kind) switch
    {
        "queryfeatures" => AnalysisPlanStepKind.QueryFeatures,
        "geoprocess" => AnalysisPlanStepKind.Geoprocess,
        "aggregate" => AnalysisPlanStepKind.Aggregate,
        "rendermap" => AnalysisPlanStepKind.RenderMap,
        "export" => AnalysisPlanStepKind.Export,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, $"Unsupported plan step kind: {kind}")
    };

    private static ArtifactKind ToDomainArtifactKind(string kind) => NormalizeToken(kind) switch
    {
        "scalar" => ArtifactKind.Scalar,
        "featurelayer" => ArtifactKind.FeatureLayer,
        "table" => ArtifactKind.Table,
        "raster" => ArtifactKind.Raster,
        "file" => ArtifactKind.File,
        "report" => ArtifactKind.Report,
        "map" => ArtifactKind.Map,
        "appbundle" => ArtifactKind.AppBundle,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, $"Unsupported artifact kind: {kind}")
    };

    private static Proto.ArtifactClass ToProtoArtifactClass(ArtifactKind kind) => kind switch
    {
        ArtifactKind.Scalar => Proto.ArtifactClass.Scalar,
        ArtifactKind.FeatureLayer => Proto.ArtifactClass.FeatureLayer,
        ArtifactKind.Table => Proto.ArtifactClass.Table,
        ArtifactKind.Raster => Proto.ArtifactClass.Raster,
        ArtifactKind.File => Proto.ArtifactClass.File,
        ArtifactKind.Report => Proto.ArtifactClass.Report,
        ArtifactKind.Map => Proto.ArtifactClass.Map,
        ArtifactKind.AppBundle => Proto.ArtifactClass.AppBundle,
        _ => Proto.ArtifactClass.Unspecified
    };

    internal static Proto.JobState ToProtoJobState(ExecutionJobStatus status) => status switch
    {
        ExecutionJobStatus.Queued => Proto.JobState.Validated,
        ExecutionJobStatus.Provisioning => Proto.JobState.Running,
        ExecutionJobStatus.Running => Proto.JobState.Running,
        ExecutionJobStatus.Succeeded => Proto.JobState.Completed,
        ExecutionJobStatus.Failed => Proto.JobState.Failed,
        ExecutionJobStatus.Cancelled => Proto.JobState.Cancelled,
        _ => Proto.JobState.Unspecified
    };

    private static Proto.JobState ToProtoJobState(GeoprocessingWorkflowStatus status) => status switch
    {
        GeoprocessingWorkflowStatus.Draft => Proto.JobState.Draft,
        GeoprocessingWorkflowStatus.AwaitingClarification => Proto.JobState.AwaitingClarification,
        GeoprocessingWorkflowStatus.Validated => Proto.JobState.Validated,
        GeoprocessingWorkflowStatus.AwaitingApproval => Proto.JobState.AwaitingApproval,
        GeoprocessingWorkflowStatus.AwaitingExecution => Proto.JobState.Validated,
        GeoprocessingWorkflowStatus.Running => Proto.JobState.Running,
        GeoprocessingWorkflowStatus.Completed => Proto.JobState.Completed,
        GeoprocessingWorkflowStatus.Failed => Proto.JobState.Failed,
        GeoprocessingWorkflowStatus.Cancelled => Proto.JobState.Cancelled,
        _ => Proto.JobState.Unspecified
    };

    private static Proto.ErrorCategory ToProtoErrorCategory(GeoprocessingErrorKind kind) => kind switch
    {
        GeoprocessingErrorKind.ValidationFailed => Proto.ErrorCategory.Validation,
        GeoprocessingErrorKind.AuthorizationDenied => Proto.ErrorCategory.Authorization,
        GeoprocessingErrorKind.UnknownDataset => Proto.ErrorCategory.Validation,
        GeoprocessingErrorKind.UnknownProcess => Proto.ErrorCategory.Validation,
        GeoprocessingErrorKind.ExecutionFailed => Proto.ErrorCategory.Execution,
        GeoprocessingErrorKind.Timeout => Proto.ErrorCategory.Execution,
        GeoprocessingErrorKind.Cancelled => Proto.ErrorCategory.Execution,
        GeoprocessingErrorKind.OutputBindingFailed => Proto.ErrorCategory.Artifact,
        _ => Proto.ErrorCategory.Unspecified
    };

    private static Proto.Retryability ToProtoRetryability(GeoprocessingErrorKind kind) => kind switch
    {
        GeoprocessingErrorKind.ValidationFailed => Proto.Retryability.FixPlanAndRetry,
        GeoprocessingErrorKind.UnknownDataset => Proto.Retryability.FixDataAndRetry,
        GeoprocessingErrorKind.UnknownProcess => Proto.Retryability.FixPlanAndRetry,
        GeoprocessingErrorKind.Timeout => Proto.Retryability.TransientBackendError,
        GeoprocessingErrorKind.OutputBindingFailed => Proto.Retryability.TransientBackendError,
        GeoprocessingErrorKind.ExecutionFailed => Proto.Retryability.TransientBackendError,
        _ => Proto.Retryability.PermanentFailure
    };

    // These numeric codes are a stable wire contract and must not be renumbered.
    private static int ToProtoErrorCode(GeoprocessingErrorKind kind) => kind switch
    {
        GeoprocessingErrorKind.ValidationFailed => 1000,
        GeoprocessingErrorKind.AuthorizationDenied => 1001,
        GeoprocessingErrorKind.UnknownDataset => 1002,
        GeoprocessingErrorKind.UnknownProcess => 1003,
        GeoprocessingErrorKind.ExecutionFailed => 1004,
        GeoprocessingErrorKind.Timeout => 1005,
        GeoprocessingErrorKind.Cancelled => 1006,
        GeoprocessingErrorKind.OutputBindingFailed => 1007,
        _ => 0
    };

    private static string ToProtoErrorCodeSymbol(GeoprocessingErrorKind kind) => kind switch
    {
        GeoprocessingErrorKind.ValidationFailed => "VALIDATION_FAILED",
        GeoprocessingErrorKind.AuthorizationDenied => "AUTHORIZATION_DENIED",
        GeoprocessingErrorKind.UnknownDataset => "UNKNOWN_DATASET",
        GeoprocessingErrorKind.UnknownProcess => "UNKNOWN_PROCESS",
        GeoprocessingErrorKind.ExecutionFailed => "EXECUTION_FAILED",
        GeoprocessingErrorKind.Timeout => "TIMEOUT",
        GeoprocessingErrorKind.Cancelled => "CANCELLED",
        GeoprocessingErrorKind.OutputBindingFailed => "OUTPUT_BINDING_FAILED",
        _ => "UNSPECIFIED"
    };

    private static string? ResolveProcessId(Proto.PlanStep step)
    {
        foreach (var key in step.Inputs.Keys)
        {
            if (IsProcessIdInput(key))
            {
                return ToDomainInputValue(step.Inputs[key]);
            }
        }

        return null;
    }

    private static bool IsProcessIdInput(string key)
        => string.Equals(key, "processId", StringComparison.Ordinal)
           || string.Equals(key, "process_id", StringComparison.Ordinal);

    private static string ToDomainInputValue(Proto.ParameterValue value)
        => value.KindCase switch
        {
            Proto.ParameterValue.KindOneofCase.StringValue => value.StringValue,
            Proto.ParameterValue.KindOneofCase.Int64Value => value.Int64Value.ToString(CultureInfo.InvariantCulture),
            Proto.ParameterValue.KindOneofCase.DoubleValue => value.DoubleValue.ToString("R", CultureInfo.InvariantCulture),
            Proto.ParameterValue.KindOneofCase.BoolValue => value.BoolValue ? "true" : "false",
            Proto.ParameterValue.KindOneofCase.BytesValue => Convert.ToBase64String(value.BytesValue.ToByteArray()),
            _ => value.ToString()
        };

    public static Proto.ParameterValue ToProtoParameterValue(string value)
        => new() { StringValue = value };

    private static string NormalizeToken(string value)
        => value.Replace("_", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .Replace(".", "", StringComparison.Ordinal)
            .ToLowerInvariant();
}
