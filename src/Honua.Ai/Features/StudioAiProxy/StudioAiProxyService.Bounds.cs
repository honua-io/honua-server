// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.StudioAiProxy.Abstractions;
using Honua.Ai.StudioAiProxy.Domain;

namespace Honua.Ai.StudioAiProxy;

internal sealed partial class StudioAiProxyService
{
    private static bool IsModelAllowed(StudioAiChatRequest request, StudioAiProxyProviderOptions providerOptions)
        => IsModelAllowed(string.IsNullOrWhiteSpace(request.Model) ? providerOptions.Model : request.Model, providerOptions);

    private static bool IsModelAllowed(string? effectiveModel, StudioAiProxyProviderOptions providerOptions)
    {
        if (providerOptions.AllowedModels is not { Count: > 0 } allowedModels)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(effectiveModel)
            && allowedModels.Contains(effectiveModel, StringComparer.Ordinal);
    }

    private static StudioAiChatRequest ClampMaxTokens(StudioAiChatRequest request, StudioAiProxyProviderOptions providerOptions)
    {
        if (request.MaxTokens is not { } requested
            || providerOptions.MaxTokens <= 0
            || requested <= providerOptions.MaxTokens)
        {
            return request;
        }

        return new StudioAiChatRequest
        {
            ExecutionContext = request.ExecutionContext,
            AcceptedRequestJson = request.AcceptedRequestJson,
            Certification = request.Certification,
            Provider = request.Provider,
            Model = request.Model,
            System = request.System,
            Messages = request.Messages,
            Tools = request.Tools,
            ToolChoice = request.ToolChoice,
            MaxTokens = providerOptions.MaxTokens,
            Temperature = request.Temperature
        };
    }

    private StudioAiChatEvent? TryBuildStreamPreflightError(
        StudioAiChatRequest request,
        StudioAiProxyProviderOptions providerOptions,
        StudioAiProxyCallSummary summary)
    {
        var providerName = summary.Provider ?? string.Empty;

        if (!IsModelAllowed(request, providerOptions))
        {
            return CreatePreflightError(
                summary,
                ModelNotAllowedCode,
                $"The requested model is not allowed for provider '{providerName}'.");
        }

        if (!DisclosureAllowed(request, providerName, providerOptions))
        {
            return CreatePreflightError(
                summary,
                DisclosureDeniedCode,
                "AI disclosure is not approved for this workload.");
        }

        return null;
    }

    private static StudioAiChatEvent CreatePreflightError(
        StudioAiProxyCallSummary summary,
        string errorCode,
        string errorMessage)
    {
        summary.Succeeded = false;
        summary.StopReason = StudioAiStopReason.Error;
        summary.ErrorMessage = errorMessage;
        return new StudioAiChatEvent
        {
            Type = StudioAiChatEventType.Error,
            Model = summary.Model ?? string.Empty,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage
        };
    }
}
