// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ProposalEndpointsTests
{
    // One host serves every case. Each case starts with the guardrail tier, executor and notifier
    // counts and identity-provider token of a fresh host; proposals and operation instances
    // persist, and every case seeds and reads its own ids.
    public sealed class ProposalHost : IAsyncLifetime
    {
        private HttpClient? _client;

        public ProposalHost()
        {
            Fixture = HumanApprovalHttpClient.Configure(new WebAppFixture(), IdentityProvider)
                .ConfigureWebHost(builder =>
                {
                    builder.UseEnvironment("Test");
                    builder.UseSetting("HONUA_DEV_AUTH", "false");
                    builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                })
                .ConfigureServices(ReplaceOperationServices);
        }

        internal TestProposalStore ProposalStore { get; } = new();

        internal StubGuardrailLadder Ladder { get; } = new();

        internal RecordingProposalNotifier Notifier { get; } = new();

        internal RecordingExecutor Executor { get; } = new();

        internal RecordingDeployExecutor DeployExecutor { get; } = new();

        internal AdminAuthEndpointsTests.StubHttpClientFactory IdentityProvider { get; } = AdminAuthEndpointsTests.CreateStubFactory();

        internal WebAppFixture Fixture { get; }

        internal HttpClient Client => _client ?? throw new InvalidOperationException("The proposal host has not started.");

        public async Task InitializeAsync()
        {
            await Fixture.InitializeAsync();
            _client = Fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        }

        public async Task DisposeAsync()
        {
            using var identityProvider = IdentityProvider;
            _client?.Dispose();
            await Fixture.DisposeAsync();
        }

        internal void ResetForCase()
        {
            Ladder.Tier = GuardrailTier.RequiresApproval;
            Executor.Reset();
            DeployExecutor.Reset();
            Notifier.Reset();
            ProposalStore.AdvanceVersionOnNextClaim = false;
            IdentityProvider.IdTokenOverride = null;
            IdentityProvider.LastTokenFormValues.Clear();
        }

        // The same client a fresh host's sign-in helper creates, with an address of its own.
        internal HttpClient CreateBrowserClient()
        {
            var client = Fixture.CreateClient();
            client.BaseAddress = new Uri("https://localhost");
            return PerClientAddress.Assign(client);
        }

        private void ReplaceOperationServices(IServiceCollection services)
        {
            services.RemoveAll<IOperationProposalStore>();
            services.RemoveAll<IGuardrailLadder>();
            services.RemoveAll<IProposalNotifier>();
            services.RemoveAll<IOperationGateway>();
            services.RemoveAll<IOperationExecutor>();
            services.RemoveAll<IOperationExecutorCatalog>();

            services.AddSingleton<IOperationProposalStore>(ProposalStore);
            services.AddSingleton<IGuardrailLadder>(Ladder);
            services.AddSingleton<IProposalNotifier>(Notifier);
            services.AddSingleton<IOperationExecutor>(Executor);
            services.AddSingleton<IOperationExecutor>(DeployExecutor);
            services.AddSingleton<IOperationExecutorCatalog>(
                new TestExecutorCatalog([OperationClass.AdminConfigChange, OperationClass.Deploy]));
            services.AddSingleton<IOperationGateway, Honua.ControlPlane.OperationGateway>();
            services.AddHttpClient(AdminApiOperationExecutor.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Fixture.CreateHandler());
            services.AddSingleton<IStartupFilter>(new LocalPortFilter());
            // Registered after the sign-in helper's fixed per-host address, so this one wins.
            PerClientAddress.Register(services);
        }
    }

    internal sealed class StubGuardrailLadder : IGuardrailLadder
    {
        public GuardrailTier Tier { get; set; } = GuardrailTier.RequiresApproval;

        public GuardrailDecision Resolve(OperationClass operationClass)
            => Resolve(operationClass, Honua.Core.Features.Licensing.Domain.HonuaEdition.Enterprise);

        public GuardrailDecision Resolve(
            OperationClass operationClass,
            Honua.Core.Features.Licensing.Domain.HonuaEdition edition)
            => new(Tier, operationClass, edition, "test-stub");

        public GuardrailDecision Resolve(OperationClass operationClass, string? actionDiscriminator)
            => Resolve(operationClass, actionDiscriminator, Honua.Core.Features.Licensing.Domain.HonuaEdition.Enterprise);

        public GuardrailDecision Resolve(
            OperationClass operationClass,
            string? actionDiscriminator,
            Honua.Core.Features.Licensing.Domain.HonuaEdition edition)
            => new(Tier, operationClass, edition, "test-stub");
    }

    internal sealed class TestExecutorCatalog(IReadOnlyCollection<OperationClass> supportedKinds)
        : IOperationExecutorCatalog
    {
        public IReadOnlyCollection<OperationClass> SupportedKinds { get; } = supportedKinds;
    }

    internal sealed class RecordingExecutor : IOperationExecutor
    {
        public bool Executed { get; private set; }

        public int ExecutionCount { get; private set; }

        public void Reset()
        {
            Executed = false;
            ExecutionCount = 0;
        }

        public OperationClass OperationClass => OperationClass.AdminConfigChange;

        public Task<OperationProposalPlan?> PlanAsync(
            OperationGatewayRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult<OperationProposalPlan?>(new OperationProposalPlan { Summary = "stub plan" });

        public Task<string?> ExecuteAsync(
            OperationGatewayRequest request,
            string? executionPayload,
            CancellationToken cancellationToken = default)
        {
            Executed = true;
            ExecutionCount++;
            return Task.FromResult<string?>("exec-1");
        }
    }

    internal sealed class RecordingDeployExecutor : IOperationExecutor
    {
        public Func<OperationGatewayRequest, Task<OperationProposalPlan?>>? PlanOverride { get; set; }

        public Func<OperationGatewayRequest, string?, Task<string?>>? ExecuteOverride { get; set; }

        public int ExecutionCount { get; private set; }

        public void Reset()
        {
            PlanOverride = null;
            ExecuteOverride = null;
            ExecutionCount = 0;
        }

        public OperationClass OperationClass => OperationClass.Deploy;

        public Task<OperationProposalPlan?> PlanAsync(
            OperationGatewayRequest request,
            CancellationToken cancellationToken = default)
            => PlanOverride is null
                ? Task.FromResult<OperationProposalPlan?>(new OperationProposalPlan { Summary = "stub deploy plan" })
                : PlanOverride(request);

        public Task<string?> ExecuteAsync(
            OperationGatewayRequest request,
            string? executionPayload,
            CancellationToken cancellationToken = default)
        {
            ExecutionCount++;
            return ExecuteOverride is null
                ? Task.FromResult<string?>("deploy-exec-1")
                : ExecuteOverride(request, executionPayload);
        }
    }

    internal sealed class RecordingProposalNotifier : IProposalNotifier
    {
        public int PendingCount { get; private set; }

        public int ResolvedCount { get; private set; }

        public void Reset()
        {
            PendingCount = 0;
            ResolvedCount = 0;
        }

        public Task NotifyPendingAsync(OperationProposal proposal, CancellationToken cancellationToken = default)
        {
            PendingCount++;
            return Task.CompletedTask;
        }

        public Task NotifyResolvedAsync(OperationProposal proposal, CancellationToken cancellationToken = default)
        {
            ResolvedCount++;
            return Task.CompletedTask;
        }
    }
}
