// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Alerts;

public sealed class AlertOptionsValidatorTests
{
    private readonly AlertOptionsValidator _validator = new();

    [UnitTest]
    public void Validate_WithPublicHttpsDefaultWebhookUrl_ReturnsSuccess()
    {
        // Literal public IP avoids depending on DNS in the unit-test process.
        // OutboundHttpUrlValidatorTests cover the DNS resolution path independently.
        var options = new AlertOptions
        {
            Dispatch = new AlertDispatchOptions
            {
                DefaultWebhookUrl = "https://8.8.8.8/alerts",
                DefaultWebhookSecret = "signing-secret"
            }
        };

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded);
    }

    [UnitTest]
    public void Validate_WithDefaultWebhookUrlAndMissingSecret_ReturnsFailure()
    {
        var options = new AlertOptions
        {
            Dispatch = new AlertDispatchOptions
            {
                DefaultWebhookUrl = "https://hooks.example.com/alerts"
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("DefaultWebhookSecret", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_WithPrivateDefaultWebhookUrl_ReturnsFailure()
    {
        var options = new AlertOptions
        {
            Dispatch = new AlertDispatchOptions
            {
                DefaultWebhookUrl = "https://localhost/webhook",
                DefaultWebhookSecret = "signing-secret"
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("DefaultWebhookUrl") &&
            failure.Contains("private", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public void Validate_WithInsecureDefaultWebhookUrl_ReturnsFailure()
    {
        var options = new AlertOptions
        {
            Dispatch = new AlertDispatchOptions
            {
                DefaultWebhookUrl = "http://hooks.example.com/alerts",
                DefaultWebhookSecret = "signing-secret"
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains("DefaultWebhookUrl") &&
            failure.Contains("HTTPS", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public void Validate_WithOversizedWorkerNameAndLeaderElectionMode_ReturnsFailure()
    {
        var options = new AlertOptions
        {
            Evaluation = new AlertEvaluationOptions
            {
                WorkerName = new string('w', 65),
                LeaderElectionMode = new string('l', 33)
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains(nameof(AlertEvaluationOptions.WorkerName), StringComparison.Ordinal));
        Assert.Contains(result.Failures ?? Array.Empty<string>(), failure => failure.Contains(nameof(AlertEvaluationOptions.LeaderElectionMode), StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_NonPositiveThresholdTimeSpans_ReturnsFailure()
    {
        var cases = new (string ExpectedPath, Action<AlertOptions, TimeSpan> SetValue)[]
        {
            ("Dispatch.CircuitBreakerCooldown", (o, v) => o.Dispatch.CircuitBreakerCooldown = v),
            ("Dispatch.RetentionSweepInterval", (o, v) => o.Dispatch.RetentionSweepInterval = v),
            ("Dispatch.HeartbeatStalenessThreshold", (o, v) => o.Dispatch.HeartbeatStalenessThreshold = v),
            ("Evaluation.HeartbeatStalenessThreshold", (o, v) => o.Evaluation.HeartbeatStalenessThreshold = v),
            ("Evaluation.NoLeaderThreshold", (o, v) => o.Evaluation.NoLeaderThreshold = v),
        };

        foreach (var invalidValue in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1) })
        {
            foreach (var (expectedPath, setValue) in cases)
            {
                var options = new AlertOptions();
                setValue(options, invalidValue);

                var result = _validator.Validate(null, options);

                Assert.False(result.Succeeded, $"Expected failure for {expectedPath}={invalidValue}.");
                Assert.Contains(
                    result.Failures ?? Array.Empty<string>(),
                    failure => failure.Contains(expectedPath, StringComparison.Ordinal));
            }
        }

        Assert.True(_validator.Validate(null, new AlertOptions()).Succeeded);
    }
}
