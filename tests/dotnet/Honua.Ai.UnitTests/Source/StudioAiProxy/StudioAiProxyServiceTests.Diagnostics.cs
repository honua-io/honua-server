// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.StudioAiProxy;
using Honua.Ai.StudioAiProxy.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Security;

namespace Honua.Server.Tests.Features.StudioAiProxy;

public sealed partial class StudioAiProxyServiceTests
{
    [UnitTheory]
    [InlineData(StudioAiProxyConfiguration.AnthropicKind)]
    [InlineData(StudioAiProxyConfiguration.BedrockKind)]
    public async Task GetCapabilitiesAsync_ProviderWithoutDisclosureApproval_ReportsUnconfigured(string kind)
    {
        var config = ConfigWithProvider(kind);
        config.Disclosure.Approvals.Clear();
        var service = CreateService(config, new FakeAdapter(kind, isConfigured: true));

        var capabilities = await service.GetCapabilitiesAsync();

        capabilities.Enabled.Should().BeTrue();
        capabilities.Providers.Should().ContainSingle();
        capabilities.Providers[0].Configured.Should().BeFalse(
            "a provider without an approved AI disclosure rule cannot serve studio-chat requests");
    }

    [UnitTest]
    public void ValidateChatRequest_UnapprovedDisclosure_ReturnsDisclosureDeniedCode()
    {
        var config = ConfigWithProvider(StudioAiProxyConfiguration.BedrockKind);
        config.Disclosure.Approvals.Clear();
        var service = CreateService(config, new FakeAdapter(StudioAiProxyConfiguration.BedrockKind, isConfigured: true));

        var failure = service.ValidateChatRequest(new StudioAiChatRequest
        {
            ExecutionContext = RecordingAiAdmission.Context(),
            Messages = [new StudioAiMessage { Role = StudioAiRole.User, Content = "aloha" }],
        });

        failure.Should().NotBeNull();
        failure!.Value.Code.Should().Be(StudioAiProxyService.DisclosureDeniedCode);
        failure.Value.Message.Should().Contain("disclosure");
    }

    [UnitTest]
    public void ValidateChatRequest_UnknownProvider_ReturnsProviderNotConfiguredCode()
    {
        var config = ConfigWithOneAnthropicProvider("claude", isDefault: true);
        var service = CreateService(config, new FakeAdapter(StudioAiProxyConfiguration.AnthropicKind, isConfigured: true));

        var failure = service.ValidateChatRequest(new StudioAiChatRequest
        {
            ExecutionContext = RecordingAiAdmission.Context(),
            Provider = "missing",
            Messages = [new StudioAiMessage { Role = StudioAiRole.User, Content = "aloha" }],
        });

        failure.Should().NotBeNull();
        failure!.Value.Code.Should().Be(StudioAiProxyService.ProviderNotConfiguredCode);
    }

    [UnitTest]
    public void ValidateChatRequest_ToolsSentToUnsupportedProvider_ReturnsToolsUnsupportedCode()
    {
        var config = ConfigWithOneAnthropicProvider("claude", isDefault: true);
        config.Providers["claude"].SupportsTools = false;
        var service = CreateService(config, new FakeAdapter(StudioAiProxyConfiguration.AnthropicKind, isConfigured: true));

        var failure = service.ValidateChatRequest(new StudioAiChatRequest
        {
            ExecutionContext = RecordingAiAdmission.Context(),
            Messages = [new StudioAiMessage { Role = StudioAiRole.User, Content = "add layer" }],
            Tools =
            [
                new StudioAiToolDefinition
                {
                    Name = "add_layer",
                    InputSchema = JsonElement.Parse("{}"),
                },
            ],
        });

        failure.Should().NotBeNull();
        failure!.Value.Code.Should().Be(StudioAiProxyService.ToolsUnsupportedCode);
    }

    [UnitTest]
    public void ValidateChatRequest_InvalidContent_ReturnsInvalidRequestCode()
    {
        var config = ConfigWithOneAnthropicProvider("claude", isDefault: true);
        var service = CreateService(config, new FakeAdapter(StudioAiProxyConfiguration.AnthropicKind, isConfigured: true));

        var failure = service.ValidateChatRequest(new StudioAiChatRequest
        {
            ExecutionContext = RecordingAiAdmission.Context(),
            Messages = [],
        });

        failure.Should().NotBeNull();
        failure!.Value.Code.Should().Be(StudioAiProxyService.InvalidRequestCode);
    }

    [UnitTest]
    public async Task GetCapabilitiesAsync_DefaultModelNotInAllowedModels_ReportsUnconfigured()
    {
        var config = ConfigWithOneAnthropicProvider("claude", isDefault: true);
        config.Providers["claude"].AllowedModels = ["claude-haiku-4-5"];
        var service = CreateService(config, new FakeAdapter(StudioAiProxyConfiguration.AnthropicKind, isConfigured: true));

        var capabilities = await service.GetCapabilitiesAsync();

        capabilities.Enabled.Should().BeTrue();
        capabilities.Providers.Should().ContainSingle();
        capabilities.Providers[0].Configured.Should().BeFalse(
            "a provider whose default model is excluded from AllowedModels cannot serve a default chat turn");
    }

    [UnitTest]
    public void ValidateChatRequest_DisallowedModel_ReturnsModelNotAllowedCode()
    {
        var config = ConfigWithOneAnthropicProvider("claude", isDefault: true);
        config.Providers["claude"].AllowedModels = ["claude-sonnet-4-5"];
        var service = CreateService(config, new FakeAdapter(StudioAiProxyConfiguration.AnthropicKind, isConfigured: true));

        var failure = service.ValidateChatRequest(new StudioAiChatRequest
        {
            ExecutionContext = RecordingAiAdmission.Context(),
            Model = "claude-opus-4-1",
            Messages = [new StudioAiMessage { Role = StudioAiRole.User, Content = "aloha" }],
        });

        failure.Should().NotBeNull();
        failure!.Value.Code.Should().Be(StudioAiProxyService.ModelNotAllowedCode);
        failure.Value.Message.Should().Contain("not allowed");
    }
}
