// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.ControlPlane.Domain;

public readonly record struct RollbackProbeContext(
    IRollbackDataPlaneProbe? Probe,
    IReadOnlyDictionary<string, string> Parameters,
    ILogger? Logger = null);

public static partial class RollbackDataPlaneCompletion
{
    public static async Task<RollbackFunctionalQueryVerdict> ProbeFunctionalQueryAsync(
        IRollbackDataPlaneProbe? probe,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        var result = await ProbeFunctionalQueryDetailAsync(
                new RollbackProbeContext(probe, parameters),
                cancellationToken)
            .ConfigureAwait(false);
        return result.Verdict;
    }

    public static async Task<RollbackFunctionalProbeResult> ProbeFunctionalQueryDetailAsync(
        RollbackProbeContext context,
        CancellationToken cancellationToken)
    {
        var expectation = ReadFunctionalExpectation(context.Parameters);
        if (string.IsNullOrWhiteSpace(expectation.Url))
        {
            return new RollbackFunctionalProbeResult { Verdict = RollbackFunctionalQueryVerdict.NotConfigured };
        }

        if (!expectation.IsConfigured || context.Probe is null)
        {
            return new RollbackFunctionalProbeResult { Verdict = RollbackFunctionalQueryVerdict.NotProven };
        }

        try
        {
            return await context.Probe.ProbeFunctionalQueryAsync(
                    CreateFunctionalProbeRequest(expectation),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (context.Logger is not null)
            {
                LogFunctionalProbeFailed(context.Logger, expectation.Url, ex.GetType().Name, ex);
            }

            return new RollbackFunctionalProbeResult
            {
                Verdict = RollbackFunctionalQueryVerdict.Unreachable,
                Detail = FormatProbeException(ex)
            };
        }
    }

    public static async Task<bool?> ProbeReadinessAsync(
        IRollbackDataPlaneProbe? probe,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        var result = await ProbeReadinessDetailAsync(
                new RollbackProbeContext(probe, parameters),
                cancellationToken)
            .ConfigureAwait(false);
        return result?.Proven;
    }

    public static async Task<RollbackReadinessProbeResult?> ProbeReadinessDetailAsync(
        RollbackProbeContext context,
        CancellationToken cancellationToken)
    {
        var url = ReadParameter(context.Parameters, ReadinessUrlParameterKey);
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (context.Probe is null)
        {
            return new RollbackReadinessProbeResult { Proven = false };
        }

        try
        {
            return await context.Probe.ProbeReadinessAsync(
                    CreateReadinessProbeRequest(url, context.Parameters),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (context.Logger is not null)
            {
                LogReadinessProbeFailed(context.Logger, url, ex.GetType().Name, ex);
            }

            return new RollbackReadinessProbeResult
            {
                Proven = false,
                Detail = FormatProbeException(ex)
            };
        }
    }

    private static RollbackFunctionalProbeRequest CreateFunctionalProbeRequest(RollbackFunctionalQueryExpectation expectation)
        => new()
        {
            Url = expectation.Url!,
            ExpectedContains = expectation.ExpectedContains,
            ForbiddenContains = expectation.ForbiddenContains,
            ExpectedSha256 = expectation.ExpectedSha256,
            ExpectedStatusCode = expectation.ExpectedStatusCode,
            TimeoutSeconds = expectation.TimeoutSeconds
        };

    private static RollbackReadinessProbeRequest CreateReadinessProbeRequest(
        string url,
        IReadOnlyDictionary<string, string> parameters)
        => new()
        {
            Url = url,
            ExpectedStatusCode = ReadInt(parameters, ReadinessExpectedStatusParameterKey, 100, 599) ?? 200,
            TimeoutSeconds = ReadInt(parameters, ReadinessTimeoutSecondsParameterKey, 1, 60) ?? 5
        };

    private static string FormatProbeException(Exception ex)
    {
        var message = string.IsNullOrWhiteSpace(ex.Message)
            ? string.Empty
            : ": " + ex.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var summary = $"Probe failed ({ex.GetType().Name}{message})";
        return summary.Length > 256 ? summary[..256] : summary;
    }

    [LoggerMessage(
        EventId = 8870,
        Level = LogLevel.Warning,
        Message = "Rollback functional query probe failed for {ProbeUrl} with {ExceptionType}.")]
    private static partial void LogFunctionalProbeFailed(ILogger logger, string probeUrl, string exceptionType, Exception exception);

    [LoggerMessage(
        EventId = 8871,
        Level = LogLevel.Warning,
        Message = "Rollback readiness probe failed for {ProbeUrl} with {ExceptionType}.")]
    private static partial void LogReadinessProbeFailed(ILogger logger, string probeUrl, string exceptionType, Exception exception);
}
