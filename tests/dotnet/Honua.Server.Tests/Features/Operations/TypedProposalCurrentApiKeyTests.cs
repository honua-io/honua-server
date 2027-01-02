// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Collections.Concurrent;
using Honua.ControlPlane;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.Logging;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Server.Tests.Features.Admin;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using CanonicalExecutor = Honua.Core.Features.Operations.Abstractions.IOperationExecutor;

namespace Honua.Server.Tests.Features.OperationsToolset;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.TestInfrastructure)]
public sealed class TypedProposalCurrentApiKeyTests(TypedProposalCurrentApiKeyTests.TypedProposalHost host)
    : IClassFixture<TypedProposalCurrentApiKeyTests.TypedProposalHost>, IAsyncLifetime
{
    private readonly WebAppFixture _fixture = host.Fixture;
    private readonly HumanApprovalHttpClient _human = host.Human;
    private readonly CountingPublishExecutor _executor = host.Executor;
    private readonly List<HttpClient> _clients = [];
    private readonly IAdminApiKeyStore _keys = host.Keys;
    private readonly LookupSwitchStore _lookup = host.Lookup;
    private readonly ConcurrentQueue<string> _audit = host.Audit;
    private readonly RecordingLogs _logs = host.Logs;
    private const string Canary = "synthetic-private-store-error-canary";
    private readonly IOperationProposalStore _proposals = host.Proposals;

    public Task InitializeAsync()
    {
        host.Reset();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        foreach (HttpClient client in _clients) client.Dispose();
        return Task.CompletedTask;
    }

    // One host per class. Each case starts with no executor calls, no lookup interception,
    // empty audit and log captures and a working denial audit.
    public sealed class TypedProposalHost : IAsyncLifetime
    {
        private readonly AdminAuthEndpointsTests.StubHttpClientFactory _identityProvider = AdminAuthEndpointsTests.CreateStubFactory();
        private LookupSwitchStore? _lookup;

        internal WebAppFixture Fixture { get; } = new WebAppFixture().WithProductionJobSubstrate();
        internal CountingPublishExecutor Executor { get; } = new();
        internal ConcurrentQueue<string> Audit { get; } = new();
        internal RecordingLogs Logs { get; } = new();
        internal string DenialAuditMode { get; set; } = "ok";
        internal LookupSwitchStore Lookup => _lookup ?? throw new InvalidOperationException("The API key store was not resolved.");
        internal HumanApprovalHttpClient Human { get; private set; } = null!;
        internal IAdminApiKeyStore Keys { get; private set; } = null!;
        internal IOperationProposalStore Proposals { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            HumanApprovalHttpClient.Configure(Fixture, _identityProvider).ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
                builder.UseSetting("Licensing:DevGrantEdition", "Pro");
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Operations:Policy:Enabled"] = "true",
                        ["Operations:Policy:Rules:0:OperationId"] = "service.publish",
                        ["Operations:Policy:Rules:0:Decision"] = "RequireApproval",
                        ["Operations:Policy:Rules:0:Reason"] = "test-separate-review"
                    }));
            }).ConfigureServices(services =>
            {
                // The real descriptor, policy, mapper, dispatcher, durable stores, gateway,
                // authentication and approval routes remain composed. Never publish a cloud asset.
                var keyDescriptor = services.Last(descriptor => descriptor.ServiceType == typeof(IAdminApiKeyStore));
                services.RemoveAll<IAdminApiKeyStore>();
                services.AddSingleton<IAdminApiKeyStore>(provider => _lookup = new LookupSwitchStore(
                    ResolveDescriptor<IAdminApiKeyStore>(provider, keyDescriptor)));
                var auditDescriptor = services.Last(descriptor => descriptor.ServiceType == typeof(IAuditLog));
                services.RemoveAll<IAuditLog>();
                services.AddScoped<IAuditLog>(provider => new CapturingAudit(
                    ResolveDescriptor<IAuditLog>(provider, auditDescriptor), Audit, () => DenialAuditMode));
                services.AddLogging(logging => logging.AddProvider(Logs));
                services.RemoveAll<CanonicalExecutor>();
                services.AddSingleton<CanonicalExecutor>(Executor);
            });
            await Fixture.InitializeAsync();
            await Fixture.Postgres.DataSource.ClearJobSubstrateAsync();
            Keys = Fixture.Services.GetRequiredService<IAdminApiKeyStore>();
            Proposals = Fixture.Services.GetRequiredService<IOperationProposalStore>();
            Executor.ScopeReader = (ILayerPublicationScopeReader)Fixture.Services.GetRequiredService<ILayerPublishingService>();
            Human = await HumanApprovalHttpClient.AuthenticateAsync(Fixture, _identityProvider, "typed-proposal-reviewer");
        }

        internal void Reset()
        {
            Executor.Reset();
            Lookup.Reset();
            Audit.Clear();
            Logs.Messages.Clear();
            DenialAuditMode = "ok";
        }

        public async Task DisposeAsync()
        {
            Human?.Dispose();
            using var identityProvider = _identityProvider;
            await Fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task SubmitThenRevoke_HumanApprovalRefusesBeforeTypedEffect()
    {
        var proposer = await CreateKeyAsync("proposer");
        OperationProposal proposal = await SubmitAsync(proposer);
        await _keys.RevokeAsync(proposer.Record.Id, CancellationToken.None);
        using HttpResponseMessage response = await _human.ApproveAsync(proposal.ProposalId);
        var persisted = await _proposals.GetAsync(proposal.ProposalId, CancellationToken.None);
        using var assertions = new AssertionScope();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _executor.Calls.Should().Be(0);
        persisted!.Status.Should().Be(OperationProposalStatus.AwaitingApproval);
        await AssertDenialAuditAsync(proposal, _human.ActorId, "current_authority");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task CurrentKey_HumanApprovalExecutesOnceWithOriginalPrincipal()
    {
        var proposer = await CreateKeyAsync("current-proposer");
        OperationProposal proposal = await SubmitAsync(proposer);
        var review = await _human.OpenReviewAsync(proposal.ProposalId);
        using HttpResponseMessage first = await _human.SubmitReviewAsync(proposal.ProposalId, review);
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        _executor.Calls.Should().Be(1);
        _executor.LastPrincipal.Should().Be($"apikey:api-key:{proposer.Record.Id:D}");
        using HttpResponseMessage replay = await _human.SubmitReviewAsync(proposal.ProposalId, review);
        replay.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _executor.Calls.Should().Be(1);
        (await ReadAuditsAsync(proposal.ProposalId)).Should()
            .NotContain(entry => entry.Action == "operation.approval_denied");
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InlineData("missing")]
    [InlineData("expired")]
    [InlineData("read-only")]
    [InlineData("outage")]
    public async Task CurrentKeyLookupDenies_ApprovalCannotUseSealedOldAuthority(string state)
    {
        var proposer = await CreateKeyAsync("changed-proposer");
        OperationProposal proposal = await SubmitAsync(proposer);
        _lookup.Target = proposer.Record.Id;
        _lookup.Transform = record => state switch
        {
            "missing" => null,
            "expired" => record! with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            "read-only" => record! with { Permissions = ["admin:read"] },
            _ => record
        };
        if (state == "outage") _lookup.OnRead = (_, _) => throw new InvalidOperationException(Canary);
        using HttpResponseMessage response = await _human.ApproveAsync(proposal.ProposalId);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(Canary);
        _executor.Calls.Should().Be(0);
        (await _proposals.GetAsync(proposal.ProposalId, CancellationToken.None))!.Status
            .Should().Be(OperationProposalStatus.AwaitingApproval);
        await AssertDenialAuditAsync(proposal, _human.ActorId, "current_authority");
        _audit.Should().OnlyContain(message => !message.Contains(Canary));
        _logs.Messages.Should().OnlyContain(message => !message.Contains(Canary));
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterClaimAuthorityLoss_FailsDurablyBeforeEffectWithoutRawErrors(bool outage)
    {
        var proposer = await CreateKeyAsync("claim-proposer");
        OperationProposal proposal = await SubmitAsync(proposer);
        _lookup.Target = proposer.Record.Id;
        _lookup.OnRead = async (count, token) =>
        {
            if (count != 2) return;
            (await _proposals.GetAsync(proposal.ProposalId, token))!.Status.Should().Be(OperationProposalStatus.Executing);
            if (outage) throw new InvalidOperationException(Canary);
            await _keys.RevokeAsync(proposer.Record.Id, token);
        };
        using HttpResponseMessage response = await _human.ApproveAsync(proposal.ProposalId);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _lookup.Reads.Should().Be(2);
        _executor.Calls.Should().Be(0);
        var persisted = (await _proposals.GetAsync(proposal.ProposalId, CancellationToken.None))!;
        persisted.Status.Should().Be(OperationProposalStatus.Failed);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(Canary);
        JsonSerializer.Serialize(persisted).Should().NotContain(Canary);
        _logs.Messages.Should().Contain(message => message.Contains(OperationProposerApiKeyAuthority.Refusal));
        _logs.Messages.Should().OnlyContain(message => !message.Contains(Canary));
        _audit.Should().NotBeEmpty();
        _audit.Should().OnlyContain(message => !message.Contains(Canary));
        var audits = await ReadAuditsAsync(proposal.ProposalId);
        audits.Should().ContainSingle(entry => entry.Action == "operation.apply_failed");
        audits.Should().NotContain(entry => entry.Action == "operation.approval_denied");
    }

    [IntegrationTest]
    public async Task AfterClaimCallerCancellation_CompensatesWithoutEffect()
    {
        var proposer = await CreateKeyAsync("cancel-proposer");
        OperationProposal proposal = await SubmitAsync(proposer);
        using var cancellation = new CancellationTokenSource();
        _lookup.Target = proposer.Record.Id;
        _lookup.OnRead = async (count, token) =>
        {
            if (count != 2) return;
            (await _proposals.GetAsync(proposal.ProposalId, token))!.Status.Should().Be(OperationProposalStatus.Executing);
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
        };
        var review = await _human.OpenReviewAsync(proposal.ProposalId);
        var act = () => _human.SubmitReviewAsync(proposal.ProposalId, review, cancellation.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while ((await _proposals.GetAsync(proposal.ProposalId, CancellationToken.None))!.Status == OperationProposalStatus.Executing
            && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(20);
        _executor.Calls.Should().Be(0);
        (await _proposals.GetAsync(proposal.ProposalId, CancellationToken.None))!.Status
            .Should().Be(OperationProposalStatus.Cancelled);
        (await ReadAuditsAsync(proposal.ProposalId)).Should()
            .NotContain(entry => entry.Action == "operation.approval_denied");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ApiKeyRequester_CannotApproveTypedProposal()
    {
        var proposer = await CreateKeyAsync("self-proposer");
        OperationProposal proposal = await SubmitAsync(proposer);
        using HttpResponseMessage response = await Client(proposer.Key).PostAsync(
            $"/api/v1/admin/proposals/{proposal.ProposalId}/approve", null);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _executor.Calls.Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ExistingRotationSemantics_ActiveSameIdCanStillBeApproved()
    {
        var proposer = await CreateKeyAsync("rotate-proposer");
        OperationProposal proposal = await SubmitAsync(proposer);
        var rotated = await _keys.RotateAsync(proposer.Record.Id, rotatedBy: [], CancellationToken.None);
        rotated.Should().NotBeNull();
        rotated!.Record.Id.Should().Be(proposer.Record.Id);
        using HttpResponseMessage response = await _human.ApproveAsync(proposal.ProposalId);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _executor.Calls.Should().Be(1);
    }

    // Approval re-checks the proposer's persisted key, and the bootstrap credential has none,
    // so a proposal it filed could never be approved. Both channels refuse before filing one.
    [IntegrationTest]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    public async Task BootstrapCredential_RestSubmit_RefusesWithoutFilingProposal()
    {
        int before = await CountActiveProposalsAsync();
        using HttpResponseMessage response = await Client(WebAppFixture.SharedAdminPassword).PostAsJsonAsync(
            "/api/v1/operations/service.publish/submit", new
            {
                connectionId = Guid.NewGuid().ToString("D"),
                serviceName = "synthetic-bootstrap",
                parameters = new { schema = "public", table = "synthetic", layerName = "Synthetic" }
            });
        string body = await response.Content.ReadAsStringAsync();
        using var assertions = new AssertionScope();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("data").GetProperty("status").GetString().Should().Be("Denied");
        body.Should().Contain("/api/v1/admin/api-keys");
        (await CountActiveProposalsAsync()).Should().Be(before);
        _executor.Calls.Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("POST /mcp tools/call honua_publish_service")]
    public async Task BootstrapCredential_McpToolCall_RefusesWithoutFilingProposal()
    {
        int before = await CountActiveProposalsAsync();
        using HttpResponseMessage response = await Client(WebAppFixture.SharedAdminPassword).PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new
            {
                name = "honua_publish_service",
                arguments = new
                {
                    connectionId = Guid.NewGuid().ToString("D"),
                    schema = "public",
                    table = "synthetic",
                    layerName = "Synthetic",
                    serviceName = "synthetic-bootstrap-mcp"
                }
            }
        });
        string body = await response.Content.ReadAsStringAsync();
        using var assertions = new AssertionScope();
        body.Should().Contain("/api/v1/admin/api-keys").And.NotContain("\"proposalId\":\"");
        (await CountActiveProposalsAsync()).Should().Be(before);
        _executor.Calls.Should().Be(0);
    }

    private async Task<int> CountActiveProposalsAsync()
        => (await _proposals.ListActiveAsync(cancellationToken: CancellationToken.None)).Count;

    private Task<AdminApiKeyCreateResult> CreateKeyAsync(string name) =>
        _keys.CreateAsync($"{name}-{Guid.NewGuid():N}", ["admin:*"], DateTimeOffset.UtcNow.AddHours(1), "test", CancellationToken.None);

    private HttpClient Client(string key)
    {
        HttpClient client = _fixture.CreateClient(value => value.DefaultRequestHeaders.Add("X-API-Key", key));
        _clients.Add(client);
        return client;
    }

    [IntegrationTheory]
    [InlineData("null")]
    [InlineData("throw")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task CurrentAuthorityRefused_AuditUnavailable_ReturnsSafe503BeforeClaim(string mode)
    {
        var proposer = await CreateKeyAsync("audit-unavailable-proposer");
        var proposal = await SubmitAsync(proposer);
        await _keys.RevokeAsync(proposer.Record.Id, CancellationToken.None);
        host.DenialAuditMode = mode;
        using var response = await _human.ApproveAsync(proposal.ProposalId);
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).Should().NotContain(Canary);
        _executor.Calls.Should().Be(0);
        (await _proposals.GetAsync(proposal.ProposalId, CancellationToken.None))!.Status
            .Should().Be(OperationProposalStatus.AwaitingApproval);
        (await ReadAuditsAsync(proposal.ProposalId)).Should()
            .NotContain(entry => entry.Action == "operation.approval_denied");
        _logs.Messages.Should().OnlyContain(message => !message.Contains(Canary));
    }

    private async Task<IReadOnlyList<AuditEventRecord>> ReadAuditsAsync(string proposalId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var page = await scope.ServiceProvider.GetRequiredService<IAuditLogReader>().ListAsync(
            new AuditLogFilter { ResourceId = proposalId, PageSize = 20 });
        return page.Items;
    }

    private async Task AssertDenialAuditAsync(OperationProposal proposal, string actor, string reason)
    {
        var denial = (await ReadAuditsAsync(proposal.ProposalId)).Should()
            .ContainSingle(entry => entry.Action == "operation.approval_denied").Subject;
        denial.Actor.Should().Be(actor);
        denial.CorrelationId.Should().Be(proposal.Audit.CorrelationId ?? proposal.ProposalId);
        denial.Outcome.Should().Be(AuditOutcome.Denied);
        using var details = JsonDocument.Parse(denial.Details);
        details.RootElement.GetProperty("reason").GetString().Should().Be(reason);
        JsonSerializer.Serialize(denial).Should().NotContain(Canary);
    }

    private async Task<OperationProposal> SubmitAsync(AdminApiKeyCreateResult proposer)
    {
        using HttpResponseMessage response = await Client(proposer.Key).PostAsJsonAsync(
            "/api/v1/operations/service.publish/submit", new
            {
                connectionId = Guid.NewGuid().ToString("D"),
                serviceName = "synthetic",
                parameters = new { schema = "public", table = "synthetic", layerName = "Synthetic" }
            });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        string id = body.RootElement.GetProperty("data").GetProperty("proposalId").GetString()!;
        OperationProposal proposal = (await _proposals.GetAsync(id, CancellationToken.None))!;
        proposal.Evidence.Should().BeNull("this is the actual typed REST mapper, without model evidence");
        proposal.RequestedBy.Should().Be($"apikey:api-key:{proposer.Record.Id:D}");
        proposal.Status.Should().Be(OperationProposalStatus.AwaitingApproval);
        proposal.OperationId.Should().Be("service.publish");
        proposal.SealedPlanHash.Should().NotBeNullOrWhiteSpace();
        _executor.Calls.Should().Be(0);
        return proposal;
    }

    private static T ResolveDescriptor<T>(IServiceProvider provider, ServiceDescriptor descriptor) where T : class
        => descriptor.ImplementationInstance as T ?? descriptor.ImplementationFactory?.Invoke(provider) as T
            ?? (T)ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!);

    internal sealed class LookupSwitchStore(IAdminApiKeyStore inner) : IAdminApiKeyStore
    {
        internal Guid Target { get; set; }
        internal int Reads { get; private set; }
        internal Func<int, CancellationToken, Task>? OnRead { get; set; }
        internal Func<AdminApiKeyRecord?, AdminApiKeyRecord?>? Transform { get; set; }
        internal void Reset()
        {
            Target = Guid.Empty;
            Reads = 0;
            OnRead = null;
            Transform = null;
        }
        public async Task<AdminApiKeyRecord?> GetAsync(Guid id, CancellationToken token)
        {
            if (id != Target) return await inner.GetAsync(id, token);
            Reads++;
            if (OnRead is { } callback) await callback(Reads, token);
            var record = await inner.GetAsync(id, token);
            return Transform is { } transform ? transform(record) : record;
        }
        public Task<IReadOnlyList<AdminApiKeyRecord>> ListAsync(CancellationToken token) => inner.ListAsync(token);
        public Task<AdminApiKeyCreateResult> CreateAsync(string name, IReadOnlyList<string> permissions, DateTimeOffset? expires,
            string? createdBy, CancellationToken token) => inner.CreateAsync(name, permissions, expires, createdBy, token);
        public Task<AdminApiKeyCreateResult> CreateAsync(string name, IReadOnlyList<string> permissions, DateTimeOffset? expires,
            AdminApiKeyIssuer issuer, AdminApiKeyRestrictions? restrictions, CancellationToken token) =>
            inner.CreateAsync(name, permissions, expires, issuer, restrictions, token);
        public Task<AdminApiKeyCreateResult?> RotateAsync(Guid id, IReadOnlyList<string> rotatedBy, CancellationToken token) =>
            inner.RotateAsync(id, rotatedBy, token);
        public Task<AdminApiKeyRecord?> RevokeAsync(Guid id, CancellationToken token) => inner.RevokeAsync(id, token);
        public Task<AdminApiKeyRecord?> UpdateRestrictionsAsync(Guid id, AdminApiKeyRestrictions restrictions, CancellationToken token) =>
            inner.UpdateRestrictionsAsync(id, restrictions, token);
        public Task<AdminApiKeyValidationResult?> ValidateAsync(string key, CancellationToken token) => inner.ValidateAsync(key, token);
    }

    private sealed class CapturingAudit(IAuditLog inner, ConcurrentQueue<string> events, Func<string> mode) : IAuditLog
    {
        public bool IsPersisted => inner.IsPersisted;
        public Task<string?> RecordAsync(AuditEvent entry, CancellationToken token = default)
        {
            events.Enqueue(JsonSerializer.Serialize(entry));
            if (entry.Action == "operation.approval_denied")
            {
                if (mode() == "throw") throw new InvalidOperationException(Canary);
                if (mode() == "null") return Task.FromResult<string?>(null);
            }
            return inner.RecordAsync(entry, token);
        }
    }

    internal sealed class RecordingLogs : ILoggerProvider
    {
        internal ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Recorder(Messages);
        public void Dispose() { }
        private sealed class Recorder(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => messages.Enqueue(formatter(state, exception) + " " + exception);
        }
    }

    // Pins each new proposal to its publication scope as the real publish executor does, so the
    // approval route finds it approvable; approved replay keeps the sealed pin.
    internal sealed class CountingPublishExecutor : CanonicalExecutor, IOperationRequestPreparer
    {
        private int _calls;
        internal ILayerPublicationScopeReader? ScopeReader { get; set; }
        public string OperationId => "service.publish";
        public async Task<OperationRequest> PrepareAsync(OperationRequest request, OperationPolicyContext context,
            CancellationToken cancellationToken = default)
        {
            if (context.ApprovedProposalId is not null || ScopeReader is null)
            {
                return request;
            }

            var target = new LayerPublicationTarget(request.ServiceName, request.Parameters.GetValueOrDefault("folderId"));
            var scope = await ScopeReader.ReadPublicationScopeAsync(target, cancellationToken);
            return request with
            {
                Parameters = new Dictionary<string, string?>(request.Parameters, StringComparer.Ordinal)
                {
                    ["pinnedPublicationScope"] = scope,
                },
            };
        }

        internal int Calls => Volatile.Read(ref _calls);
        internal string? LastPrincipal { get; private set; }
        internal void Reset()
        {
            Volatile.Write(ref _calls, 0);
            LastPrincipal = null;
        }
        public Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new OperationValidation { IsValid = true, Status = "valid" });
        public Task<OperationHandle> SubmitAsync(OperationRequest request, OperationPolicyContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            LastPrincipal = context.PrincipalId;
            return Task.FromResult(new OperationHandle
            {
                OperationId = OperationId,
                OperationInstanceId = context.OperationInstanceId!,
                CorrelationId = context.CorrelationId!,
                Status = OperationHandleStatus.Completed,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }
        public Task<OperationStatus> GetStatusAsync(OperationHandle handle, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
