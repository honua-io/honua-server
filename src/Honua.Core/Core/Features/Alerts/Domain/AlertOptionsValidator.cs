// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.ServiceRegistration;

namespace Honua.Core.Features.Alerts.Domain;

public sealed class AlertOptionsValidator : ConfigurationValidator<AlertOptions>
{
    protected override void PerformFeatureSpecificValidation(AlertOptions options, List<string> errors)
    {
        if (options.Edition is { } editionCap && !Enum.IsDefined(editionCap))
        {
            errors.Add($"{nameof(AlertOptions.Edition)} has an unsupported value '{editionCap}'.");
        }

        ValidateDataAnnotations(options.Evaluation, errors, nameof(AlertOptions.Evaluation));
        ValidateDataAnnotations(options.Dispatch, errors, nameof(AlertOptions.Dispatch));

        ValidateStringLength(
            options.Evaluation.WorkerName,
            minLength: 1,
            maxLength: 64,
            $"{nameof(AlertOptions.Evaluation)}.{nameof(AlertEvaluationOptions.WorkerName)}",
            errors);

        ValidateStringLength(
            options.Evaluation.LeaderElectionMode,
            minLength: 1,
            maxLength: 32,
            $"{nameof(AlertOptions.Evaluation)}.{nameof(AlertEvaluationOptions.LeaderElectionMode)}",
            errors);

        ValidateTimeSpan(
            options.Evaluation.DwellSweepInterval,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromHours(1),
            $"{nameof(AlertOptions.Evaluation)}.{nameof(AlertEvaluationOptions.DwellSweepInterval)}",
            errors);

        ValidateTimeSpan(
            options.Evaluation.IdleDelay,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMinutes(1),
            $"{nameof(AlertOptions.Evaluation)}.{nameof(AlertEvaluationOptions.IdleDelay)}",
            errors);

        ValidateTimeSpan(
            options.Evaluation.LeaderLeaseDuration,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMinutes(5),
            $"{nameof(AlertOptions.Evaluation)}.{nameof(AlertEvaluationOptions.LeaderLeaseDuration)}",
            errors);

        ValidateEvaluationHealthThresholds(options.Evaluation, errors);

        ValidateTimeSpan(
            options.Dispatch.InitialBackoff,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMinutes(1),
            $"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.InitialBackoff)}",
            errors);

        ValidateTimeSpan(
            options.Dispatch.MaxBackoff,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromHours(1),
            $"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.MaxBackoff)}",
            errors);

        ValidateTimeSpan(
            options.Dispatch.IdleDelay,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMinutes(1),
            $"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.IdleDelay)}",
            errors);

        ValidateDispatchThresholds(options.Dispatch, errors);

        if (options.Dispatch.InitialBackoff > options.Dispatch.MaxBackoff)
        {
            errors.Add("Dispatch.InitialBackoff must be less than or equal to Dispatch.MaxBackoff.");
        }

        if (!string.IsNullOrWhiteSpace(options.Dispatch.DefaultWebhookUrl))
        {
            ValidateOutboundHttpUrl(
                options.Dispatch.DefaultWebhookUrl,
                $"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.DefaultWebhookUrl)}",
                errors);

            if (string.IsNullOrWhiteSpace(options.Dispatch.DefaultWebhookSecret))
            {
                errors.Add($"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.DefaultWebhookSecret)} must be configured when {nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.DefaultWebhookUrl)} is set.");
            }
        }

        ValidateDataAnnotations(options.Dispatch.Digest, errors, $"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.Digest)}");

        if (!string.IsNullOrWhiteSpace(options.Dispatch.Digest.WebhookUrl))
        {
            ValidateOutboundHttpUrl(
                options.Dispatch.Digest.WebhookUrl,
                $"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.Digest)}.{nameof(DigestAlertOptions.WebhookUrl)}",
                errors);

            if (string.IsNullOrWhiteSpace(options.Dispatch.Digest.WebhookSecret))
            {
                errors.Add($"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.Digest)}.{nameof(DigestAlertOptions.WebhookSecret)} must be configured when {nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.Digest)}.{nameof(DigestAlertOptions.WebhookUrl)} is set.");
            }
        }

        ValidateTimeSpan(
            options.Dispatch.Digest.FlushInterval,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromHours(24),
            $"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.Digest)}.{nameof(DigestAlertOptions.FlushInterval)}",
            errors);

        ValidateOps(options.Ops, errors);
    }

    private static void ValidateEvaluationHealthThresholds(AlertEvaluationOptions evaluation, List<string> errors)
    {
        ValidateTimeSpan(
            evaluation.HeartbeatStalenessThreshold,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromHours(24),
            $"{nameof(AlertOptions.Evaluation)}.{nameof(AlertEvaluationOptions.HeartbeatStalenessThreshold)}",
            errors);

        ValidateTimeSpan(
            evaluation.NoLeaderThreshold,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromHours(24),
            $"{nameof(AlertOptions.Evaluation)}.{nameof(AlertEvaluationOptions.NoLeaderThreshold)}",
            errors);
    }

    private static void ValidateDispatchThresholds(AlertDispatchOptions dispatch, List<string> errors)
    {
        ValidateTimeSpan(
            dispatch.CircuitBreakerCooldown,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromHours(24),
            $"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.CircuitBreakerCooldown)}",
            errors);

        ValidateTimeSpan(
            dispatch.RetentionSweepInterval,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromHours(24),
            $"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.RetentionSweepInterval)}",
            errors);

        ValidateTimeSpan(
            dispatch.HeartbeatStalenessThreshold,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromHours(24),
            $"{nameof(AlertOptions.Dispatch)}.{nameof(AlertDispatchOptions.HeartbeatStalenessThreshold)}",
            errors);
    }

    private static void ValidateOps(AlertOpsOptions ops, List<string> errors)
    {
        if (!Enum.IsDefined(ops.MinSeverity))
        {
            errors.Add($"{nameof(AlertOptions.Ops)}.{nameof(AlertOpsOptions.MinSeverity)} has an unsupported value '{ops.MinSeverity}'.");
        }

        if (ops.Enabled && ops.Channels.Count == 0)
        {
            errors.Add($"{nameof(AlertOptions.Ops)}.{nameof(AlertOpsOptions.Channels)} must list at least one channel when ops notifications are enabled.");
        }

        foreach (var channel in ops.Channels.Where(channel => !AlertChannelNames.TryParse(channel, out _)))
        {
            errors.Add($"{nameof(AlertOptions.Ops)}.{nameof(AlertOpsOptions.Channels)} contains an unsupported channel '{channel}'.");
        }
    }

    private static void ValidateStringLength(
        string? value,
        int minLength,
        int maxLength,
        string propertyName,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{propertyName} is required and cannot be empty.");
            return;
        }

        if (value.Length < minLength || value.Length > maxLength)
        {
            errors.Add($"{propertyName} must be between {minLength} and {maxLength} characters.");
        }
    }
}
