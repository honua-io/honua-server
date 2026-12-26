// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Tests.Helpers;

public sealed class TestKitCoreHelpersTests
{
    [UnitTest]
    public void ManualTimeProvider_AdvanceAndSetUtcNow_FiresOneShotAndPeriodicTimersDeterministically()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var oneShotCount = 0;
        var periodicCount = 0;

        using var oneShot = clock.CreateTimer(_ => Interlocked.Increment(ref oneShotCount), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        using var periodic = clock.CreateTimer(_ => Interlocked.Increment(ref periodicCount), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));

        clock.Advance(TimeSpan.FromSeconds(1));
        oneShotCount.Should().Be(0);
        periodicCount.Should().Be(0);

        clock.Advance(TimeSpan.FromSeconds(1));
        periodicCount.Should().Be(1);
        oneShotCount.Should().Be(0);

        clock.Advance(TimeSpan.FromSeconds(3));
        periodicCount.Should().Be(2);
        oneShotCount.Should().Be(1);

        clock.SetUtcNow(start.AddSeconds(10));
        periodicCount.Should().Be(3);
        oneShotCount.Should().Be(1);
    }

    [UnitTest]
    public void ManualTimeProvider_WithCancellationTokenSource_CancelsAtExactDeadline()
    {
        var clock = new ManualTimeProvider();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1), clock);

        clock.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
        cts.IsCancellationRequested.Should().BeFalse();

        clock.Advance(TimeSpan.FromTicks(1));
        cts.IsCancellationRequested.Should().BeTrue();
    }

    [UnitTest]
    public async Task StubHttpMessageHandler_QueuedResponses_CapturesRequestsAndThrowsWhenExhausted()
    {
        using var handler = new StubHttpMessageHandler()
            .EnqueueJson("""{"ok":true}""", HttpStatusCode.Created)
            .EnqueueText("plain", "text/plain", HttpStatusCode.Accepted);
        using var client = new HttpClient(handler);

        using var first = await client.GetAsync("https://example.test/one");
        using var second = await client.GetAsync("https://example.test/two");

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        first.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        (await first.Content.ReadAsStringAsync()).Should().Be("""{"ok":true}""");

        second.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await second.Content.ReadAsStringAsync()).Should().Be("plain");
        handler.Requests.Select(static r => r.RequestUri!.ToString())
            .Should().Equal("https://example.test/one", "https://example.test/two");

        var act = () => client.GetAsync("https://example.test/three");
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [UnitTest]
    public async Task StubHttpMessageHandler_FromDelegate_InvokesResponderAndRecordsRequests()
    {
        using var handler = StubHttpMessageHandler.FromDelegate(
            request => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath),
            });
        using var client = new HttpClient(handler);

        using var response = await client.GetAsync("https://example.test/ping");

        (await response.Content.ReadAsStringAsync()).Should().Be("/ping");
        handler.Requests.Should().ContainSingle();
    }

    [UnitTest]
    public void StaticOptionsMonitor_GetAndOnChange_ReturnsFixedValueAndNoopDisposable()
    {
        var value = new TestOptions("alpha");
        var monitor = new StaticOptionsMonitor<TestOptions>(value);

        monitor.CurrentValue.Should().BeSameAs(value);
        monitor.Get("named").Should().BeSameAs(value);
        using var sub = monitor.OnChange((_, _) => { });
        sub.Should().NotBeNull();
    }

    [UnitTest]
    public void RecordingLogger_LogAndClear_CapturesStructuredEntriesRespectingMinimumLevel()
    {
        var logger = new RecordingLogger<TestKitCoreHelpersTests> { MinimumLevel = LogLevel.Information };

        logger.Log(LogLevel.Debug, new EventId(1, "Debug"), "ignored", exception: null, static (state, _) => state);
        logger.Log(LogLevel.Warning, new EventId(42, "Test"), "recorded 7", exception: null, static (state, _) => state);

        logger.Entries.Should().ContainSingle();
        logger.Entries[0].Level.Should().Be(LogLevel.Warning);
        logger.Entries[0].EventId.Id.Should().Be(42);
        logger.Messages.Should().ContainSingle().Which.Should().Be("recorded 7");

        logger.Clear();
        logger.Entries.Should().BeEmpty();
    }

    [UnitTest]
    public async Task CapturingAuditLog_RecordAndClear_CapturesEventsAndTokens()
    {
        var auditLog = new CapturingAuditLog { AssignedEventId = "evt-9" };
        using var cts = new CancellationTokenSource();
        var evt = new AuditEvent
        {
            Timestamp = DateTimeOffset.UnixEpoch,
            EventType = AuditEventType.AdminAction,
            Actor = "tester",
            ActorType = AuditActorType.UserId,
            ResourceType = "role",
            Action = "create",
            Outcome = AuditOutcome.Success,
            CorrelationId = "corr-1",
        };

        var id = await auditLog.RecordAsync(evt, cts.Token);

        id.Should().Be("evt-9");
        auditLog.Events.Should().ContainSingle().Which.Should().Be(evt);
        auditLog.CapturedTokens.Should().ContainSingle().Which.Should().Be(cts.Token);

        auditLog.Clear();
        auditLog.Events.Should().BeEmpty();
    }

    [UnitTest]
    public async Task InMemoryRoleStore_CrudAndPermissions_EnforcesNameUniquenessAndBuiltInProtection()
    {
        var builtIn = new RoleDefinition
        {
            RoleId = Guid.NewGuid(),
            Name = "admin",
            IsBuiltIn = true,
            Permissions = [new PermissionGrant { Service = "*", Layer = "*", Operation = "*" }],
        };
        var store = new InMemoryRoleStore([builtIn]);
        store.GrantsByRole["editor"] = [new PermissionGrant { Service = "s1", Layer = "0", Operation = "edit" }];

        var duplicateAct = () => store.CreateRoleAsync(new RoleDefinition { Name = "ADMIN" });
        await duplicateAct.Should().ThrowAsync<RoleNameConflictException>();

        (await store.DeleteRoleAsync(builtIn.RoleId)).Should().BeFalse();

        var custom = await store.CreateRoleAsync(new RoleDefinition
        {
            Name = "analyst",
            Permissions = [new PermissionGrant { Service = "s1", Layer = "0", Operation = "query" }],
        });
        var effective = await store.GetEffectivePermissionsAsync("u1", ["analyst", "editor"]);
        effective.Permissions.Select(static p => p.Operation).Should().BeEquivalentTo(["query", "edit"]);

        (await store.DeleteRoleAsync(custom.RoleId)).Should().BeTrue();
        var reuseAct = () => store.CreateRoleAsync(new RoleDefinition { Name = "analyst" });
        await reuseAct.Should().ThrowAsync<RoleNameConflictException>();
    }

    [UnitTest]
    public async Task StubDatabaseMigrationRunner_PlanAndRun_RecordsInvocationsAndReturnsConfiguredResults()
    {
        var runner = new StubDatabaseMigrationRunner
        {
            Plan = DatabaseMigrationPlan.Succeeded(pendingScripts: ["001.sql"]),
            Result = DatabaseMigrationResult.Succeeded(appliedScripts: ["001.sql"]),
        };

        var plan = await runner.PlanMigrationsAsync("Host=db", typeof(TestKitCoreHelpersTests).Assembly);
        var result = await runner.RunMigrationsAsync("Host=db", typeof(TestKitCoreHelpersTests).Assembly);

        plan.PendingScripts.Should().Equal("001.sql");
        result.AppliedScripts.Should().Equal("001.sql");
        runner.PlanCallCount.Should().Be(1);
        runner.RunCallCount.Should().Be(1);
        runner.PlannedConnectionStrings.Should().Equal("Host=db");
    }

    [UnitTest]
    public async Task InMemoryWorkflowOperationStore_LeasesAndQueries_TracksOwnershipRetentionAndOrdering()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var store = new InMemoryWorkflowOperationStore(clock);
        var op = CreateSucceededDeployOperation(clock.GetUtcNow());

        (await store.TryCreateAsync(op, TimeSpan.FromMinutes(30))).Should().BeTrue();
        (await store.TryCreateAsync(op)).Should().BeFalse();
        store.RequestedRetention["op-1"].Should().Be(TimeSpan.FromMinutes(30));

        (await store.TryAcquireLeaseAsync("op-1", "owner-a", TimeSpan.FromSeconds(10))).Should().BeTrue();
        (await store.TryAcquireLeaseAsync("op-1", "owner-b", TimeSpan.FromSeconds(10))).Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(10));
        (await store.TryAcquireLeaseAsync("op-1", "owner-b", TimeSpan.FromSeconds(10))).Should().BeTrue();

        var latest = await store.GetMostRecentSucceededDeployByTargetAsync("target-1");
        latest.Should().NotBeNull();
        latest!.OperationId.Should().Be("op-1");

        var page = await store.QueryAsync(new WorkflowOperationQuery { Kind = WorkflowOperationKind.Deploy, Page = 1, PageSize = 10 });
        page.TotalCount.Should().Be(1);
        page.HasMore.Should().BeFalse();
    }

    private static WorkflowOperationRecord CreateSucceededDeployOperation(DateTimeOffset now) => new()
    {
        OperationId = "op-1",
        Kind = WorkflowOperationKind.Deploy,
        Status = WorkflowOperationStatus.Succeeded,
        CreatedAt = now,
        UpdatedAt = now,
        CompletedAt = now,
        Deploy = new DeployOperationSpec
        {
            TargetId = "target-1",
            TargetKind = DeployTargetKind.Kubernetes,
            Backend = "honua-k8s",
            Environment = "staging",
            TargetName = "honua-server",
            ArtifactReference = "ghcr.io/honua/server:v1",
            CurrentRevision = "v0",
            DesiredRevision = "v1",
        },
    };

    [UnitTest]
    public void TempDirectory_CreateWriteAndDispose_CleansUpDirectory()
    {
        string path;
        using (var dir = new TempDirectory("honua-unit-"))
        {
            path = dir.DirectoryPath;
            var file = dir.WriteAllText("nested/data.txt", "hello");
            File.ReadAllText(file).Should().Be("hello");
        }

        Directory.Exists(path).Should().BeFalse();
    }

    [UnitTest]
    public void TestJwtTokenFactory_Hs256AndRs256_ProduceVerifiableTokens()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var hsKey = Encoding.UTF8.GetBytes("super-secret-test-signing-key-at-least-32-bytes");
        var descriptor = new TestJwtDescriptor
        {
            Issuer = "https://issuer.test",
            Audience = "Honua",
            Claims = new Dictionary<string, object?> { ["sub"] = "u-1", ["roles"] = new[] { "admin", "editor" } },
            KeyId = "k1",
            TimeProvider = clock,
        };
        var hsToken = TestJwtTokenFactory.CreateHs256Token(hsKey, descriptor);

        var hsParts = hsToken.Split('.');
        hsParts.Should().HaveCount(3);
        var expectedSig = HMACSHA256.HashData(hsKey, Encoding.ASCII.GetBytes($"{hsParts[0]}.{hsParts[1]}"));
        Base64Url.DecodeFromChars(hsParts[2]).Should().Equal(expectedSig);

        using var payloadDoc = JsonDocument.Parse(Base64Url.DecodeFromChars(hsParts[1]));
        payloadDoc.RootElement.GetProperty("iss").GetString().Should().Be("https://issuer.test");
        payloadDoc.RootElement.GetProperty("sub").GetString().Should().Be("u-1");
        payloadDoc.RootElement.GetProperty("exp").GetInt64().Should().Be(clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds());

        using var rsa = RSA.Create(2048);
        var rsToken = TestJwtTokenFactory.CreateRs256Token(rsa, descriptor);
        var rsParts = rsToken.Split('.');
        rsParts.Should().HaveCount(3);
        rsa.VerifyData(
            Encoding.ASCII.GetBytes($"{rsParts[0]}.{rsParts[1]}"),
            Base64Url.DecodeFromChars(rsParts[2]),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1).Should().BeTrue();
    }

    private sealed record TestOptions(string Name);
}
