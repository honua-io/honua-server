// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.StudioAiProxy;
using Honua.Ai.StudioAiProxy.Abstractions;
using Honua.Ai.StudioAiProxy.Domain;
using Honua.Core.Features.Security.Admission;
using Honua.TestKit.Attributes;
using Honua.TestKit.Security;

namespace Honua.Server.Tests.Features.StudioAiProxy;

public sealed partial class StudioAiProxyServiceTests
{
    [UnitTest]
    public void ValidateRequest_ModelNotInProviderAllowedModels_IsRejected()
    {
        var config = ConfigWithOneAnthropicProvider("claude", isDefault: true);
        config.Providers["claude"].AllowedModels = ["claude-sonnet-4-5", "claude-haiku-4-5"];
        config.Disclosure.Approvals.Add(new()
        {
            Provider = "claude",
            Kind = "anthropic",
            Destination = "https://api.anthropic.com",
            Model = "claude-opus-4-1",
            UseCase = "studio-chat",
            DataClassification = "unclassified"
        });
        var service = CreateService(config, new FakeAdapter(StudioAiProxyConfiguration.AnthropicKind, true));

        var error = service.ValidateRequest(new StudioAiChatRequest
        {
            ExecutionContext = RecordingAiAdmission.Context(),
            Model = "claude-opus-4-1",
            Messages = [new StudioAiMessage { Role = StudioAiRole.User, Content = "hi" }]
        });

        error.Should().Contain("not allowed");
    }

    [UnitTest]
    public void ValidateRequest_ModelInProviderAllowedModels_IsAccepted()
    {
        var config = ConfigWithOneAnthropicProvider("claude", isDefault: true);
        config.Providers["claude"].AllowedModels = ["claude-sonnet-4-5", "claude-haiku-4-5"];
        config.Disclosure.Approvals.Add(new()
        {
            Provider = "claude",
            Kind = "anthropic",
            Destination = "https://api.anthropic.com",
            Model = "claude-haiku-4-5",
            UseCase = "studio-chat",
            DataClassification = "unclassified"
        });
        var service = CreateService(config, new FakeAdapter(StudioAiProxyConfiguration.AnthropicKind, true));

        var error = service.ValidateRequest(new StudioAiChatRequest
        {
            ExecutionContext = RecordingAiAdmission.Context(),
            Model = "claude-haiku-4-5",
            Messages = [new StudioAiMessage { Role = StudioAiRole.User, Content = "hi" }]
        });

        error.Should().BeNull();
    }

    [UnitTest]
    public async Task PrepareChatAsync_ModelNotInProviderAllowedModels_ThrowsInvalidContext()
    {
        var config = ConfigWithOneAnthropicProvider("claude", isDefault: true);
        config.Providers["claude"].AllowedModels = ["claude-sonnet-4-5"];
        config.Disclosure.Approvals.Add(new()
        {
            Provider = "claude",
            Kind = "anthropic",
            Destination = "https://api.anthropic.com",
            Model = "claude-opus-4-1",
            UseCase = "studio-chat",
            DataClassification = "unclassified"
        });
        var adapter = new FakeAdapter(StudioAiProxyConfiguration.AnthropicKind, true);
        var service = CreateService(config, adapter);

        var act = () => service.PrepareChatAsync(
            new StudioAiChatRequest
            {
                Model = "claude-opus-4-1",
                Messages = [new StudioAiMessage { Role = StudioAiRole.User, Content = "hi" }]
            },
            RecordingAiAdmission.Context(),
            CancellationToken.None);

        var error = await act.Should().ThrowAsync<AiAdmissionException>();
        error.Which.Code.Should().Be("invalid_context");
        adapter.CallCount.Should().Be(0);
    }

    [UnitTheory]
    [InlineData(8192, 2048, 2048)]
    [InlineData(1024, 2048, 1024)]
    public async Task StreamChatAsync_AdminMaxTokensOverride_ClampsToProviderCeiling(
        int requestedMaxTokens, int providerCeiling, int expectedMaxTokens)
    {
        var config = ConfigWithOneAnthropicProvider("claude", isDefault: true);
        config.Providers["claude"].MaxTokens = providerCeiling;
        int? observedMaxTokens = null;
        var adapter = new FakeAdapter(StudioAiProxyConfiguration.AnthropicKind, true, req =>
        {
            observedMaxTokens = req.MaxTokens;
            return Events(
                new StudioAiChatEvent { Type = StudioAiChatEventType.MessageStart, Model = "claude-sonnet-4-5" },
                new StudioAiChatEvent { Type = StudioAiChatEventType.MessageStop, StopReason = StudioAiStopReason.EndTurn });
        });
        var service = CreateService(config, adapter);

        var events = await CollectAsync(
            service,
            new StudioAiChatRequest
            {
                ExecutionContext = RecordingAiAdmission.Context(),
                MaxTokens = requestedMaxTokens,
                Messages = [new StudioAiMessage { Role = StudioAiRole.User, Content = "hi" }]
            },
            new StudioAiProxyCallSummary());

        events.Should().Contain(evt => evt.Type == StudioAiChatEventType.MessageStop);
        observedMaxTokens.Should().Be(expectedMaxTokens);
    }
}
