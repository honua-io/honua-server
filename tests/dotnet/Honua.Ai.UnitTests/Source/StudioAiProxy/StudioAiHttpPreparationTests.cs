// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.StudioAiProxy;
using Honua.Ai.StudioAiProxy.Abstractions;
using Honua.Ai.StudioAiProxy.Adapters;
using Honua.Ai.StudioAiProxy.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Admission;
using Honua.TestKit.Attributes;
using Honua.TestKit.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.StudioAiProxy;

[Protocol(TestProtocols.TestQuality)]
public sealed class StudioAiHttpPreparationTests
{
    [UnitTheory]
    [InlineData("openai", false)]
    [InlineData("openai", true)]
    [InlineData("anthropic", false)]
    [InlineData("anthropic", true)]
    public async Task PrepareChatAsync_AdmissionAwaitDrift_SendsOriginalRouteAndBody(string kind, bool switchDefault)
    {
        var options = new StudioAiProxyProviderOptions
        {
            Kind = kind,
            Endpoint = "https://original.invalid",
            Model = "original-model",
            ApiKey = "fixture-key",
            ApiKeyFromEnvironment = true,
            MaxTokens = 4096,
            TimeoutSeconds = 10
        };
        var config = new StudioAiProxyConfiguration { Enabled = true, DefaultProvider = "original" };
        config.Providers["original"] = options;
        config.Providers["later"] = new StudioAiProxyProviderOptions
        {
            Kind = kind,
            Endpoint = "https://later.invalid",
            Model = "later-model",
            ApiKey = "later-fixture-key",
            ApiKeyFromEnvironment = true,
            MaxTokens = 256,
            TimeoutSeconds = 10
        };
        foreach (var (name, provider) in config.Providers)
        {
            config.Disclosure.Approvals.Add(new()
            {
                Provider = name,
                Kind = kind,
                Destination = provider.Endpoint,
                Model = provider.Model,
                UseCase = "studio-chat",
                DataClassification = "unclassified"
            });
        }
        config.Disclosure.Approvals.Add(new()
        {
            Provider = "original",
            Kind = kind,
            Destination = "https://mutated.invalid",
            Model = "mutated-model",
            UseCase = "studio-chat",
            DataClassification = "unclassified"
        });
        var messages = new List<StudioAiMessage> { new() { Role = StudioAiRole.User, Content = "original input" } };
        using var schema = JsonDocument.Parse("{\"type\":\"object\",\"description\":\"original schema\"}");
        var tools = new List<StudioAiToolDefinition> { new() { Name = "original_tool", InputSchema = schema.RootElement } };
        var request = new StudioAiChatRequest { Messages = messages, Tools = tools, MaxTokens = 2048 };
        using var handler = new CapturingHandler(kind);
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var admission = new MutatingAdmission(() =>
        {
            handler.Sends.Should().Be(0);
            config.DefaultProvider = switchDefault ? "later" : "original";
            options.Model = "mutated-model";
            options.Endpoint = "https://mutated.invalid";
            options.MaxTokens = 512;
            messages[0] = new() { Role = StudioAiRole.User, Content = "later input" };
            tools.Clear();
        });
        var service = Service(config, Adapter(kind, factory), admission);
        await using var prepared = await service.PrepareChatAsync(request, RecordingAiAdmission.Context(), default);
        var events = new List<StudioAiChatEvent>();
        await foreach (var evt in service.StreamPreparedChatAsync(prepared, new(), default)) events.Add(evt);

        events.Should().Contain(evt => evt.Type == StudioAiChatEventType.MessageStop);
        handler.Sends.Should().Be(1);
        handler.Destination.Should().Be("https://original.invalid" + (kind == "openai" ? "/chat/completions" : "/v1/messages"));
        using var body = JsonDocument.Parse(handler.Body!);
        body.RootElement.GetProperty("model").GetString().Should().Be("original-model");
        body.RootElement.GetProperty("max_tokens").GetInt32().Should().Be(2048, "a permitted override within the provider ceiling is preserved without drifting to later options");
        handler.Body.Should().Contain("original input").And.Contain("original_tool").And.Contain("original schema").And.NotContain("later input");
    }

    [UnitTheory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task PrepareChatAsync_CallerMaxTokensExceedsProviderCeiling_ClampsSerializedPayload(string kind)
    {
        var config = HttpConfig(kind);
        config.Providers["original"].ApiKey = "fixture-key";
        config.Providers["original"].ApiKeyFromEnvironment = true;
        config.Providers["original"].MaxTokens = 2048;
        var request = new StudioAiChatRequest
        {
            Messages = [new() { Role = StudioAiRole.User, Content = "hello" }],
            MaxTokens = 16384
        };
        using var handler = new CapturingHandler(kind);
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var service = Service(config, Adapter(kind, factory), new RecordingAiAdmission());

        await using var prepared = await service.PrepareChatAsync(request, RecordingAiAdmission.Context(), default);
        var events = new List<StudioAiChatEvent>();
        await foreach (var evt in service.StreamPreparedChatAsync(prepared, new(), default)) events.Add(evt);

        events.Should().Contain(evt => evt.Type == StudioAiChatEventType.MessageStop);
        handler.Sends.Should().Be(1);
        using var body = JsonDocument.Parse(handler.Body!);
        body.RootElement.GetProperty("max_tokens").GetInt32().Should().Be(2048);
    }

    [UnitTest]
    public async Task PrepareChatAsync_OriginalAcceptedBytesChanged_SignsOriginalAcceptedWire()
    {
        var config = new StudioAiProxyConfiguration { Enabled = true, DefaultProvider = "local" };
        config.Providers["local"] = new()
        {
            Kind = "openai",
            Endpoint = "https://original.invalid",
            Model = "original-model",
            MaxTokens = 4096
        };
        config.Disclosure.Approvals.Add(new()
        {
            Provider = "local",
            Kind = "openai",
            Destination = "https://original.invalid",
            Model = "original-model",
            UseCase = "studio-chat",
            DataClassification = "unclassified"
        });
        var accepted = Encoding.UTF8.GetBytes("""
            {
              "messages": [{"role": "user", "content": "original input"}],
              "tools": [{"name": "original_tool", "inputSchema": {"type": "object"}}],
              "certification": {
                "candidateId": "original-candidate", "tenantId": "original-tenant", "releaseId": "original-release",
                "endpointIdentity": "original-endpoint", "actionId": "original-action", "runNonce": "original-nonce"
              }
            }
            """);
        var original = (byte[])accepted.Clone();
        var wire = JsonSerializer.Deserialize(accepted, StudioAiProxyJsonContext.Default.StudioAiChatHttpRequest)!;
        var (request, mappingError) = StudioAiChatRequestMapper.ToDomain(wire, acceptedRequestJson: accepted,
            certificationTenantId: "original-tenant", certificationActorId: "apikey:api-key:00000000-0000-0000-0000-000000000007");
        mappingError.Should().BeNull();
        request.Should().NotBeNull();
        using var handler = new CapturingHandler("openai");
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        config.TranscriptSigning.KeyId = "fixture-signing-key";
        config.TranscriptSigning.PrivateKeyReference = "secret://fixture-signing-key";
        var secrets = Substitute.For<ISecretProvider>();
        secrets.IsSecretReference("secret://fixture-signing-key").Returns(true);
        secrets.GetSecretOrDefaultAsync("secret://fixture-signing-key", null, Arg.Any<CancellationToken>())
            .Returns(Convert.ToBase64String(new byte[32]));
        var service = Service(config, Adapter("openai", factory), new MutatingAdmission(() =>
        {
            var offset = Encoding.UTF8.GetString(accepted).IndexOf("original input", StringComparison.Ordinal);
            Encoding.UTF8.GetBytes("modified input").CopyTo(accepted, offset);
        }), secrets);
        await using var prepared = await service.PrepareChatAsync(request!, RecordingAiAdmission.Context(), default);
        var events = new List<StudioAiChatEvent>();
        await foreach (var evt in service.StreamPreparedChatAsync(prepared, new(), default)) events.Add(evt);
        events.Should().Contain(evt => evt.Type == StudioAiChatEventType.MessageStop);
        handler.Sends.Should().Be(1);
        handler.Body.Should().Contain("original_tool");
        using var sentBody = JsonDocument.Parse(handler.Body!);
        sentBody.RootElement.GetProperty("max_tokens").GetInt32().Should().Be(4096);
        var provenance = events.Where(evt => evt.Type == StudioAiChatEventType.TranscriptProvenance)
            .Should().ContainSingle().Which.Provenance;
        provenance.Should().NotBeNull();
        using var transcript = JsonDocument.Parse(Convert.FromBase64String(provenance!.CanonicalTranscript));
        var signedRequest = Convert.FromBase64String(transcript.RootElement.GetProperty("request").GetString()!);
        signedRequest.Should().Equal(StudioAiTranscriptSigner.Canonicalize(original),
            "accepted-wire identity must stay original, without inserting resolved defaults");
        transcript.RootElement.GetProperty("candidateId").GetString().Should().Be("original-candidate");
        transcript.RootElement.GetProperty("requestedBy").GetString()
            .Should().Be("apikey:api-key:00000000-0000-0000-0000-000000000007");
        prepared.Request.AcceptedRequestJson.Should().Equal(original);
        prepared.Request.AcceptedRequestJson.Should().NotBeSameAs(accepted);
    }

    [UnitTheory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task PrepareChatAsync_CallerSchemaDisposed_StillSendsOwnedToolSchema(string kind)
    {
        var config = new StudioAiProxyConfiguration { Enabled = true, DefaultProvider = "local" };
        config.Providers["local"] = new()
        {
            Kind = kind,
            Endpoint = "https://original.invalid",
            Model = "original-model",
            ApiKey = "fixture-key",
            ApiKeyFromEnvironment = true,
            MaxTokens = 4096,
            TimeoutSeconds = 10
        };
        config.Disclosure.Approvals.Add(new()
        {
            Provider = "local",
            Kind = kind,
            Destination = config.Providers["local"].Endpoint,
            Model = "original-model",
            UseCase = "studio-chat",
            DataClassification = "unclassified"
        });
        var schema = JsonDocument.Parse("{\"type\":\"object\",\"description\":\"owned schema\"}");
        var request = new StudioAiChatRequest
        {
            Messages = [new() { Role = StudioAiRole.User, Content = "original input" }],
            Tools = [new() { Name = "owned_tool", InputSchema = schema.RootElement }]
        };
        using var handler = new CapturingHandler(kind);
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var service = Service(config, Adapter(kind, factory), new MutatingAdmission(schema.Dispose));
        await using var prepared = await service.PrepareChatAsync(request, RecordingAiAdmission.Context(), default);
        var events = new List<StudioAiChatEvent>();
        await foreach (var evt in service.StreamPreparedChatAsync(prepared, new(), default)) events.Add(evt);
        events.Should().Contain(evt => evt.Type == StudioAiChatEventType.MessageStop);
        handler.Sends.Should().Be(1);
        handler.Body.Should().Contain("owned_tool").And.Contain("owned schema");
    }

    [UnitTheory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task StreamAsync_CredentialAwaitDrift_UsesPreparedBytesAndExistingDefault(string kind)
    {
        var options = new StudioAiProxyProviderOptions
        {
            Kind = kind,
            Endpoint = "https://original.invalid/gateway/",
            Model = "original-model",
            ApiKey = "secret://fixture-provider",
            MaxTokens = 4096,
            TimeoutSeconds = 10
        };
        var messages = new List<StudioAiMessage> { new() { Role = StudioAiRole.User, Content = "original input" } };
        var secrets = Substitute.For<ISecretProvider>();
        secrets.IsSecretReference("secret://fixture-provider").Returns(true);
        secrets.GetSecretOrDefaultAsync("secret://fixture-provider", null, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Yield();
                options.Endpoint = "https://later.invalid";
                options.Model = "later-model";
                options.MaxTokens = 256;
                messages[0] = new() { Role = StudioAiRole.User, Content = "later input" };
                return (string?)"fixture-key";
            });
        using var handler = new CapturingHandler(kind);
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var adapter = Adapter(kind, factory, secrets);
        var stream = adapter.StreamAsync(options, new() { Messages = messages }, RecordingAiAdmission.TransportPermit(), default);
        secrets.ReceivedCalls().Should().BeEmpty("constructing the lazy stream must not resolve credentials");
        await foreach (var _ in stream) { }
        handler.Sends.Should().Be(1);
        handler.Destination.Should().Be("https://original.invalid/gateway" + (kind == "openai" ? "/chat/completions" : "/v1/messages"));
        handler.ContentType.Should().Be("application/json; charset=utf-8");
        using var body = JsonDocument.Parse(handler.Body!);
        body.RootElement.GetProperty("max_tokens").GetInt32().Should().Be(4096);
        handler.Body.Should().Contain("original input").And.NotContain("later input");
    }

    [UnitTheory]
    [InlineData("openai", false)]
    [InlineData("openai", true)]
    [InlineData("anthropic", false)]
    [InlineData("anthropic", true)]
    public async Task PrepareChatAsync_CancellationAtAcquisition_ResolvesNoCredentialAndReleasesAcquiredPermit(string kind, bool afterAcquire)
    {
        using var cancellation = new CancellationTokenSource();
        var config = HttpConfig(kind);
        var secrets = Substitute.For<ISecretProvider>();
        var factory = Substitute.For<IHttpClientFactory>();
        var admission = new AfterAcquireAdmission(() => cancellation.Cancel());
        var service = Service(config, Adapter(kind, factory, secrets), admission);
        if (!afterAcquire) cancellation.Cancel();
        await FluentActions.Awaiting(() => service.PrepareChatAsync(new()
        {
            Messages = [new() { Role = StudioAiRole.User, Content = "original input" }]
        }, RecordingAiAdmission.Context(), cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();
        admission.Inner.Acquired.Should().Be(afterAcquire ? 1 : 0);
        admission.Inner.Released.Should().Be(afterAcquire ? 1 : 0);
        secrets.ReceivedCalls().Should().BeEmpty();
        factory.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task StreamPreparedChatAsync_CurrentDisclosureRevoked_NoCredentialOrSend(string kind)
    {
        var config = HttpConfig(kind);
        var secrets = Substitute.For<ISecretProvider>();
        var factory = Substitute.For<IHttpClientFactory>();
        var admission = new RecordingAiAdmission();
        var service = Service(config, Adapter(kind, factory, secrets), admission);
        await using var prepared = await service.PrepareChatAsync(new()
        {
            Messages = [new() { Role = StudioAiRole.User, Content = "original input" }]
        }, RecordingAiAdmission.Context(), default);
        config.Disclosure.Approvals.Clear();
        var events = new List<StudioAiChatEvent>();
        await foreach (var evt in service.StreamPreparedChatAsync(prepared, new(), default)) events.Add(evt);
        events.Should().ContainSingle().Which.ErrorCode.Should().Be("studio_ai/disclosure_denied");
        admission.Released.Should().Be(1);
        secrets.ReceivedCalls().Should().BeEmpty();
        factory.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task StreamPreparedChatAsync_CancelledBeforeEnumeration_ReleasesWithoutCredentialsOrSend(string kind)
    {
        var config = HttpConfig(kind);
        var factory = Substitute.For<IHttpClientFactory>();
        var secrets = Substitute.For<ISecretProvider>();
        var admission = new RecordingAiAdmission();
        var service = Service(config, Adapter(kind, factory, secrets), admission);
        await using var prepared = await service.PrepareChatAsync(new()
        {
            Messages = [new() { Role = StudioAiRole.User, Content = "original input" }]
        }, RecordingAiAdmission.Context(), default);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await FluentActions.Awaiting(async () =>
        {
            await foreach (var _ in service.StreamPreparedChatAsync(prepared, new(), cancellation.Token)) { }
        }).Should().ThrowAsync<OperationCanceledException>();
        admission.Released.Should().Be(1);
        secrets.ReceivedCalls().Should().BeEmpty();
        factory.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task StreamAsync_AlreadyCancelledWithInvalidDestination_PreservesInitialPermitGate(string kind)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var factory = Substitute.For<IHttpClientFactory>();
        var secrets = Substitute.For<ISecretProvider>();
        var adapter = Adapter(kind, factory, secrets);
        var stream = adapter.StreamAsync(new() { Kind = kind, Endpoint = "invalid", Model = "original-model" },
            new() { Messages = [new() { Role = StudioAiRole.User, Content = "original input" }] },
            RecordingAiAdmission.TransportPermit(), cancellation.Token);
        await FluentActions.Awaiting(async () => { await foreach (var _ in stream) { } })
            .Should().ThrowAsync<OperationCanceledException>();
        secrets.ReceivedCalls().Should().BeEmpty();
        factory.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task PrepareChatAsync_InvalidFinalDestination_RejectsBeforeAdmissionOrCredentials(string kind)
    {
        var config = HttpConfig(kind);
        config.Providers["original"].Endpoint = "not an absolute URI";
        var factory = Substitute.For<IHttpClientFactory>();
        var secrets = Substitute.For<ISecretProvider>();
        var admission = new RecordingAiAdmission();
        var service = Service(config, Adapter(kind, factory, secrets), admission);
        var error = await FluentActions.Awaiting(() => service.PrepareChatAsync(new()
        {
            Messages = [new() { Role = StudioAiRole.User, Content = "original input" }]
        }, RecordingAiAdmission.Context(), default)).Should().ThrowAsync<AiAdmissionException>();
        error.Which.Code.Should().Be("invalid_context");
        admission.Acquired.Should().Be(0);
        secrets.ReceivedCalls().Should().BeEmpty();
        factory.ReceivedCalls().Should().BeEmpty();
    }

    private static StudioAiProxyConfiguration HttpConfig(string kind)
    {
        var config = new StudioAiProxyConfiguration { Enabled = true, DefaultProvider = "original" };
        config.Providers["original"] = new()
        {
            Kind = kind,
            Endpoint = "https://original.invalid",
            Model = "original-model",
            ApiKey = "secret://fixture-provider",
            MaxTokens = 4096,
            TimeoutSeconds = 10
        };
        config.Disclosure.Approvals.Add(new()
        {
            Provider = "original",
            Kind = kind,
            Destination = "https://original.invalid",
            Model = "original-model",
            UseCase = "studio-chat",
            DataClassification = "unclassified"
        });
        return config;
    }

    private sealed class AfterAcquireAdmission(Action after) : IAiExecutionAdmission
    {
        public RecordingAiAdmission Inner { get; } = new();
        public async Task<IAiExecutionPermit> AcquireAsync(AiExecutionContext context, CancellationToken cancellationToken)
        {
            var permit = await Inner.AcquireAsync(context, cancellationToken);
            after();
            return permit;
        }

        public Task<AiFinancialPriceBasis?> GetFinancialBasisAsync(AiExecutionContext context, CancellationToken cancellationToken)
            => Inner.GetFinancialBasisAsync(context, cancellationToken);

        public async Task<IAiExecutionPermit> AcquireAsync(AiExecutionContext context, AiFinancialRequest request, CancellationToken cancellationToken)
        {
            var permit = await Inner.AcquireAsync(context, request, cancellationToken);
            after();
            return permit;
        }
    }

    private static StudioAiProxyService Service(StudioAiProxyConfiguration config, IStudioAiProxyAdapter adapter, IAiExecutionAdmission admission,
        ISecretProvider? secrets = null)
        => new(Options.Create(config), [adapter], new StudioAiTranscriptSigner(Options.Create(config), TimeProvider.System, secrets),
            NullLogger<StudioAiProxyService>.Instance, admission);

    private static IStudioAiProxyAdapter Adapter(string kind, IHttpClientFactory factory, ISecretProvider? secrets = null)
        => kind == "openai"
            ? new OpenAiCompatibleStudioAiProxyAdapter(factory, new StudioAiProxyApiKeyResolver(secrets), NullLogger<OpenAiCompatibleStudioAiProxyAdapter>.Instance)
            : new AnthropicStudioAiProxyAdapter(factory, new StudioAiProxyApiKeyResolver(secrets), NullLogger<AnthropicStudioAiProxyAdapter>.Instance);

    private sealed class MutatingAdmission(Action mutate) : IAiExecutionAdmission
    {
        private readonly RecordingAiAdmission _inner = new();
        public async Task<IAiExecutionPermit> AcquireAsync(AiExecutionContext context, CancellationToken cancellationToken)
        {
            await Task.Yield();
            mutate();
            return await _inner.AcquireAsync(context, cancellationToken);
        }

        public Task<AiFinancialPriceBasis?> GetFinancialBasisAsync(AiExecutionContext context, CancellationToken cancellationToken)
            => _inner.GetFinancialBasisAsync(context, cancellationToken);

        public async Task<IAiExecutionPermit> AcquireAsync(AiExecutionContext context, AiFinancialRequest request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            mutate();
            return await _inner.AcquireAsync(context, request, cancellationToken);
        }
    }

    private sealed class CapturingHandler(string kind) : HttpMessageHandler
    {
        public int Sends { get; private set; }
        public string? Destination { get; private set; }
        public string? Body { get; private set; }
        public string? ContentType { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            Destination = request.RequestUri!.AbsoluteUri;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            ContentType = request.Content.Headers.ContentType!.ToString();
            var response = kind == "openai"
                ? "data: {\"model\":\"original-model\",\"choices\":[{\"delta\":{\"content\":\"observed\"},\"finish_reason\":null}]}\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"
                : "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"model\":\"original-model\"}}\n\nevent: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
            return new(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "text/event-stream") };
        }
    }
}
