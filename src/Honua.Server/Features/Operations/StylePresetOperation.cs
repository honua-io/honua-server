// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Server.Features.Styling;

namespace Honua.Server.Features.Operations;

internal static class StylePresetOperation
{
    public const string OperationId = "style.apply-preset";

    public static OperationDescriptor BuildDescriptor() => new()
    {
        OperationId = OperationId,
        ProviderId = ServicePublishOperation.ProviderId,
        Title = "Apply layer style preset",
        Description = "Associates a catalog style with a published layer and reconciles its metadata graph.",
        Category = "style",
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.OperatorGate,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.ServiceScope,
            SideEffectClass = OperationSideEffectClass.MutatesMetadata,
            Determinism = OperationDeterminism.RuntimeDynamic,
            SupportsDryRun = true,
        },
        InputSchema = [Parameter("serviceId"), Parameter("serviceLayerIndex"), Parameter("styleId")],
        OutputSchema = [],
    };

    private static OperationParameterDescriptor Parameter(string name) => new()
    {
        Name = name,
        Title = name,
        Required = true,
        Schema = new WorkflowSchemaDefinition { Type = name == "serviceLayerIndex" ? WorkflowSchemaValueType.WholeNumber : WorkflowSchemaValueType.Text },
    };
}

// Resolve storage services only when selected, preserving protocol-only compositions.
internal sealed class StylePresetExecutor(IServiceProvider services) : IOperationExecutor, IOperationRequestPreparer
{
    private static readonly ActivitySource ActivitySource = new("Honua", "1.0.0");

    public string OperationId => StylePresetOperation.OperationId;

    public async Task<OperationRequest> PrepareAsync(OperationRequest request, OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        using var activity = StartActivity(request, "prepare");
        try
        {
            var pin = await StylePresetPinResolver.ResolveAsync(services, request, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(context.ApprovedProposalId))
            {
                pin.VerifyRequired(request);
                return request;
            }

            if (StylePresetTargetPin.HasPin(request))
            {
                pin.VerifyRequired(request);
            }

            return pin.ApplyTo(request);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            RecordFailure(activity, exception);
            throw;
        }
    }

    public async Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
    {
        var pin = await StylePresetPinResolver.ResolveAsync(services, request, cancellationToken).ConfigureAwait(false);
        pin.VerifyIfPresent(request);
        var styleId = Required(request, "styleId");
        var catalog = services.GetRequiredService<IStyleCatalog>();
        var exists = await catalog.GetStyleAsync(styleId, cancellationToken).ConfigureAwait(false) is not null
            || (services.GetService<IOgcStyleProjection>() is { } projection
                && await projection.GetStyleMetadataAsync(styleId, cancellationToken).ConfigureAwait(false) is not null);
        _ = services.GetRequiredService<IMetadataV2StyleGraphSync>();
        return new OperationValidation
        {
            IsValid = exists,
            Status = exists ? "valid" : "invalid",
            Messages = exists ? [] : ["The requested style preset does not exist."],
        };
    }

    public async Task<OperationHandle> SubmitAsync(OperationRequest request, OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        using var activity = StartActivity(request, "execute");
        try
        {
            var pin = await StylePresetPinResolver.ResolveAsync(services, request, cancellationToken).ConfigureAwait(false);
            pin.VerifyRequired(request);
            var storageLayerId = pin.StorageLayerId;
            activity?.SetTag("storage.layer.id", storageLayerId);
            var catalog = services.GetRequiredService<IStyleCatalog>();
            var graphSync = services.GetRequiredService<IMetadataV2StyleGraphSync>();
            var styleId = Required(request, "styleId");
            var associated = await catalog.AssociatePrimaryLayerAsync(storageLayerId, styleId, cancellationToken).ConfigureAwait(false);
            var applied = associated is not null
                ? new AppliedStyle(associated, Previous: null)
                : await WriteLayerStyleAsync(pin, styleId, cancellationToken).ConfigureAwait(false);

            string? warning = null;
            try
            {
                // The catalog commit is authoritative. As in OGC style editing, a
                // disconnected caller must not turn post-commit reconciliation into
                // a false failure receipt for a mutation that already happened.
                await graphSync.SyncLayerStylesAsync(storageLayerId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                RecordFailure(activity, exception);
                warning = "The style binding was applied, but metadata reconciliation is pending. Re-apply the preset to retry reconciliation.";
                var logger = services.GetService<ILogger<StylePresetExecutor>>();
                if (logger is not null)
                {
                    LayerStyleLog.StandaloneStyleGraphSyncFailed(logger, styleId, exception);
                }
            }
            activity?.SetTag("operation.result", warning is null ? "applied" : "reconciliation-pending");
            if (warning is null)
            {
                activity?.SetStatus(ActivityStatusCode.Ok);
            }
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            return new OperationHandle
            {
                OperationInstanceId = context.OperationInstanceId ?? $"opinst-{Guid.NewGuid():N}",
                OperationId = OperationId,
                CorrelationId = context.CorrelationId ?? $"corr-{Guid.NewGuid():N}",
                Status = OperationHandleStatus.Completed,
                CreatedAt = now,
                UpdatedAt = now,
                Reason = warning,
                Result = new OperationResultSummary
                {
                    Summary = "Applied layer style preset.",
                    Details = RecordedDetails(request, applied, warning),
                },
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            RecordFailure(activity, exception);
            throw;
        }
    }

    private sealed record AppliedStyle(StyleCatalogRecord Preset, OgcLayerStyleRevision? Previous);

    // A style OGC API - Styles serves outside the catalog, such as another layer's own style, is
    // written as the target layer's own style, addressed by its storage layer id and only over the
    // revision it read, which the receipt records so the change can be reviewed and undone.
    private async Task<AppliedStyle> WriteLayerStyleAsync(StylePresetTargetPin pin, string styleId, CancellationToken cancellationToken)
    {
        var storageLayerId = pin.StorageLayerId;
        var projection = services.GetRequiredService<IOgcStyleProjection>();
        var source = await projection.GetPublishedStylesheetAsync(styleId, OgcStyleEncoding.GlStyle, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The style or layer no longer exists; no preset association was applied.");
        var previous = await projection.GetLayerStyleRevisionAsync(storageLayerId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The target layer no longer exists; no style was applied.");
        var expectedVersion = pin.BeforeLayerStyleVersion ?? previous.Version;
        if (previous.Version != expectedVersion)
        {
            throw new ArgumentException(StylePresetProposalTargetChanged.ProposalReason);
        }

        var document = source.CanonicalMapLibreJson ?? source.Content;
        var written = await projection.UpdateLayerStyleAsync(
                new OgcLayerStyleWrite(storageLayerId, document, new OgcStyleWriteOptions { ExpectedVersion = expectedVersion }),
                cancellationToken)
            .ConfigureAwait(false);
        if (written.Status == OgcStyleUpdateStatus.PreconditionFailed)
        {
            throw new ArgumentException(StylePresetProposalTargetChanged.ProposalReason);
        }
        if (written.Status != OgcStyleUpdateStatus.Updated)
        {
            throw new ArgumentException(written.ErrorMessage ?? $"Style '{styleId}' could not be applied to this layer.");
        }

        var applied = await projection.GetStyleMetadataAsync(styleId, cancellationToken).ConfigureAwait(false);
        return new AppliedStyle(new StyleCatalogRecord
        {
            StyleId = styleId,
            Title = applied?.Title,
            StyleVersion = applied?.VersionNumber() ?? 0,
            MapLibreStyleJson = document,
        }, previous);
    }

    private static Dictionary<string, string> RecordedDetails(OperationRequest request, AppliedStyle applied, string? warning)
    {
        var preset = applied.Preset;
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["serviceId"] = Required(request, "serviceId"),
            ["serviceLayerIndex"] = Required(request, "serviceLayerIndex"),
            ["styleId"] = preset.StyleId,
            ["styleVersion"] = preset.StyleVersion.ToString(CultureInfo.InvariantCulture),
        };
        foreach (var key in new[]
        {
            StylePresetTargetPin.PublicationIdKey,
            StylePresetTargetPin.ResourceIdKey,
            StylePresetTargetPin.StorageBindingIdKey,
            StylePresetTargetPin.StorageLayerIdKey,
            StylePresetTargetPin.BeforeStyleFingerprintKey,
            StylePresetTargetPin.AfterStyleFingerprintKey,
        })
        {
            details[key] = Required(request, key);
        }
        if (preset.Title is { } title)
        {
            details["styleTitle"] = title;
        }
        if (applied.Previous is { } previous)
        {
            details["previousStyleVersion"] = previous.Version.ToString(CultureInfo.InvariantCulture);
            if (previous.MapLibreStyleJson is { } previousDocument)
            {
                details["previousMapLibreStyleJson"] = previousDocument;
            }
        }
        if (warning is not null)
        {
            details["metadataReconciliationPending"] = bool.TrueString;
        }
        return details;
    }

    private static Activity? StartActivity(OperationRequest request, string phase)
    {
        var activity = ActivitySource.StartActivity($"style.apply-preset.{phase}");
        activity?.SetTag("operation.id", StylePresetOperation.OperationId);
        foreach (var (parameter, tag) in new[] { ("serviceId", "service.id"), ("serviceLayerIndex", "layer.service_index"), ("styleId", "style.id") })
        {
            if (request.Parameters.TryGetValue(parameter, out var value))
            {
                activity?.SetTag(tag, value);
            }
        }
        return activity;
    }

    private static void RecordFailure(Activity? activity, Exception exception)
    {
        activity?.SetTag("operation.result", "failed");
        activity?.SetTag("error.type", exception.GetType().FullName);
        activity?.SetStatus(ActivityStatusCode.Error, "Style preset operation failed.");
    }

    public Task<OperationStatus> GetStatusAsync(OperationHandle handle, CancellationToken cancellationToken = default)
        => Task.FromResult(new OperationStatus
        {
            OperationInstanceId = handle.OperationInstanceId,
            OperationId = handle.OperationId,
            CorrelationId = handle.CorrelationId,
            Status = handle.Status,
            CreatedAt = handle.CreatedAt,
            UpdatedAt = handle.UpdatedAt,
            Result = handle.Result,
            Reason = handle.Reason,
        });

    private static string Required(OperationRequest request, string name)
        => StylePresetPinResolver.RequiredParameter(request, name);
}
