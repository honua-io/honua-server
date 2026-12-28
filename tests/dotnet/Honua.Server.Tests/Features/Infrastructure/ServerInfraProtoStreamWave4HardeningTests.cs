// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Alerts;
using Honua.Alerts.Ops;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Infrastructure.AuditLog;
using Honua.Server.Features.Orchestration;
using Honua.Server.Features.Protocols.Cog;
using Honua.Server.Features.Temporal;
using Honua.Server.Tests.Features.Alerts;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure;

public sealed class ServerInfraProtoStreamWave4HardeningTests
{
    [UnitTest]
    public void CspBuilder_EmptyAndExplicitHelpers_OmitDefaults()
    {
        var custom = ContentSecurityPolicyBuilder.Empty()
            .AddDirective("default-src", "'none'")
            .AddDirective("style-src", "'self'")
            .AllowExplicitMappingCdns("cdn.company.internal")
            .AllowExplicitTileServers("tiles.company.internal");

        var policy = custom.Build();

        policy.Should().Contain("default-src 'none'");
        policy.Should().NotContain("default-src 'self'");
        policy.Should().NotContain("'unsafe-inline'");
        policy.Should().Contain("script-src cdn.company.internal");
        policy.Should().NotContain("unpkg.com");
        policy.Should().NotContain("cdn.jsdelivr.net");
        policy.Should().NotContain("cdnjs.cloudflare.com");
        policy.Should().Contain("img-src tiles.company.internal");
        policy.Should().NotContain("openstreetmap.org");
    }

    [UnitTest]
    public async Task SecurityHeadersMiddleware_CustomCspWithTrustedCdns_DoesNotInjectDefaults()
    {
        var options = Options.Create(new SecurityHeadersOptions
        {
            Csp = new ContentSecurityPolicyConfig
            {
                PolicyType = CspPolicyType.Custom,
                CustomDirectives = new Dictionary<string, string>
                {
                    ["default-src"] = "'none'",
                    ["style-src"] = "'self'",
                },
                TrustedCdns = ["cdn.company.internal"],
            }
        });
        var middleware = new SecurityHeadersMiddleware(
            _ => Task.CompletedTask,
            NullLogger<SecurityHeadersMiddleware>.Instance,
            options);
        var context = new DefaultHttpContext();

        await middleware.InvokeAsync(context);

        var csp = context.Response.Headers.ContentSecurityPolicy.ToString();
        csp.Should().Contain("default-src 'none'");
        csp.Should().NotContain("'unsafe-inline'");
        csp.Should().Contain("cdn.company.internal");
        csp.Should().NotContain("unpkg.com");
        csp.Should().NotContain("cdn.jsdelivr.net");
    }

    [UnitTheory]
    [InlineData("*.example.com")]
    [InlineData("https://*.com")]
    [InlineData("https://*.example.com:8443")]
    public void CorsConfiguration_DescribeUnsupportedOrigin_RejectsWeakWildcards(string origin)
    {
        CorsConfiguration.DescribeUnsupportedOrigin(origin).Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void CorsConfiguration_DescribeUnsupportedOrigin_AllowsHttpsMultiLabelWildcard()
    {
        CorsConfiguration.DescribeUnsupportedOrigin("https://*.example.com").Should().BeNull();
    }

    [UnitTest]
    public async Task AuditChainHealthCheck_ConsecutiveFailuresAndRecovery_ReportsDegradedThenHealthy()
    {
        var shouldFail = false;
        var verifier = Substitute.For<IAuditLogIntegrityVerifier>();
        verifier.VerifyAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            shouldFail
                ? Task.FromException<AuditIntegrityReport>(new InvalidOperationException("db timeout"))
                : Task.FromResult(new AuditIntegrityReport { Verified = true, RowsChecked = 10, UnhashedRows = 0 }));

        using var services = new ServiceCollection()
            .AddScoped(_ => verifier)
            .BuildServiceProvider();
        var options = Options.Create(new AuditChainVerificationOptions { Interval = TimeSpan.FromMinutes(10) });
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        var worker = new AuditChainVerificationBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(),
            options,
            NullLogger<AuditChainVerificationBackgroundService>.Instance)
        {
            Clock = clock
        };
        var healthCheck = new AuditChainIntegrityHealthCheck(worker, new AuditChainHeadPublication(options, clock));

        await worker.VerifyOnceAsync(CancellationToken.None);
        var healthy = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        healthy.Status.Should().Be(HealthStatus.Healthy);

        shouldFail = true;
        await worker.VerifyOnceAsync(CancellationToken.None);
        var degraded = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        degraded.Status.Should().Be(HealthStatus.Degraded);
        degraded.Data.Should().ContainKey("consecutive_failures").WhoseValue.Should().Be(1);

        shouldFail = false;
        await worker.VerifyOnceAsync(CancellationToken.None);
        var recovered = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        recovered.Status.Should().Be(HealthStatus.Healthy);
    }

    [UnitTest]
    public async Task AuditChainHealthCheck_StaleVerification_ReportsDegraded()
    {
        var verifier = Substitute.For<IAuditLogIntegrityVerifier>();
        verifier.VerifyAsync(Arg.Any<CancellationToken>())
            .Returns(new AuditIntegrityReport { Verified = true, RowsChecked = 5, UnhashedRows = 0 });

        using var services = new ServiceCollection()
            .AddScoped(_ => verifier)
            .BuildServiceProvider();
        var options = Options.Create(new AuditChainVerificationOptions { Interval = TimeSpan.FromMinutes(10) });
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        var worker = new AuditChainVerificationBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(),
            options,
            NullLogger<AuditChainVerificationBackgroundService>.Instance)
        {
            Clock = clock
        };
        var healthCheck = new AuditChainIntegrityHealthCheck(worker, new AuditChainHeadPublication(options, clock));

        await worker.VerifyOnceAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(25));

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        result.Status.Should().Be(HealthStatus.Degraded);
    }

    [UnitTest]
    public void CogControlGridCell_InterpolateDegenerateBounds_ReturnsNaNWithoutThrowing()
    {
        var cell = new CogControlGridCell
        {
            Bounds = new CogControlBounds { MinX = 10, MaxX = 10, MinY = 20, MaxY = 25 },
            GridX = new double[17 * 17],
            GridY = new double[17 * 17],
        };

        var result = cell.Interpolate(10, 22);

        double.IsNaN(result.X).Should().BeTrue();
        double.IsNaN(result.Y).Should().BeTrue();
        double.IsNaN(cell.ResolutionAtCenter(1.0, 1.0)).Should().BeTrue();
    }

    [UnitTest]
    public async Task TemporalHistoryAuthorization_MissingServiceOrLayer_FailsClosedWith404()
    {
        var graph = Substitute.For<IMetadataV2GraphProvider>();
        graph.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(new MetadataV2Graph(), "empty", DateTimeOffset.UtcNow));
        using var services = new ServiceCollection()
            .AddSingleton(graph)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var blankResult = await TemporalHistoryAuthorization.AuthorizeAsync(context, " ", 0, requireWrite: false, CancellationToken.None);
        var missingResult = await TemporalHistoryAuthorization.AuthorizeAsync(context, "missing-svc", 0, requireWrite: false, CancellationToken.None);

        blankResult.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        missingResult.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [UnitTest]
    public async Task EmailAlertDeliverySink_UnresolvedSecretReference_FailsClosedRetryably()
    {
        var secrets = Substitute.For<ISecretProvider>();
        secrets.IsSecretReference("env:SMTP_PASS").Returns(true);
        secrets.GetSecretAsync("env:SMTP_PASS", Arg.Any<CancellationToken>()).Returns((string?)null);
        var options = Options.Create(new AlertDeliveryOptions
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                Email = new EmailChannelOptions
                {
                    SmtpHost = "smtp.example.invalid",
                    FromAddress = "alerts@example.com",
                    DefaultRecipient = "ops@example.com",
                    Username = "mailer",
                    Password = "env:SMTP_PASS",
                }
            }
        });
        var sink = new EmailAlertDeliverySink(options, NullLogger<EmailAlertDeliverySink>.Instance, secrets);
        var item = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Email, "ops@example.com");

        var result = await sink.DeliverAsync(item, CreateOpsEvent("title", "body"), CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeTrue();
        result.Error.Should().Contain("secret");
    }

    [UnitTest]
    public async Task SlackAndTeamsSinks_EscapeUntrustedOpsFormattingCharacters()
    {
        var opsEvent = CreateOpsEvent(
            title: "Import <https://evil.example|bad> [click](https://evil.example)",
            body: "Check <!channel> & *bold* _it_ `code`");
        var slackHandler = new CapturingHttpMessageHandler(HttpStatusCode.OK);
        var teamsHandler = new CapturingHttpMessageHandler(HttpStatusCode.OK);
        using var slackClient = new HttpClient(slackHandler);
        using var teamsClient = new HttpClient(teamsHandler);
        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient("alerts-slack").Returns(slackClient);
        httpFactory.CreateClient("alerts-teams").Returns(teamsClient);
        var options = Options.Create(new AlertDeliveryOptions
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                Slack = new SlackChannelOptions { WebhookUrl = AlertTestFixtures.RoutableWebhookBaseUrl + "/slack" },
                Teams = new TeamsChannelOptions { WebhookUrl = AlertTestFixtures.RoutableWebhookBaseUrl + "/teams" },
            }
        });
        var guard = AlertTestFixtures.GuardResolvingTo("8.8.8.8");

        await new SlackAlertDeliverySink(httpFactory, options, destinationGuard: guard)
            .DeliverAsync(AlertTestFixtures.CreateDispatchItem(AlertChannelType.Slack), opsEvent);
        await new TeamsAlertDeliverySink(httpFactory, options, destinationGuard: guard)
            .DeliverAsync(AlertTestFixtures.CreateDispatchItem(AlertChannelType.MicrosoftTeams), opsEvent);

        AssertEscapedSlackPayload(slackHandler.LastRequestBody!);
        AssertEscapedTeamsPayload(teamsHandler.LastRequestBody!);
    }

    private static void AssertEscapedSlackPayload(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var attachment = doc.RootElement.GetProperty("attachments")[0];
        var title = attachment.GetProperty("title").GetString()!;
        var text = attachment.GetProperty("text").GetString()!;
        title.Should().Contain("&lt;https://evil.example|bad&gt;");
        text.Should().NotContain("<!channel>").And.Contain("&lt;!channel&gt;").And.Contain("&amp;");
    }

    private static void AssertEscapedTeamsPayload(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var section = doc.RootElement.GetProperty("sections")[0];
        section.GetProperty("activityTitle").GetString()!.Should().Contain("\\[click\\]\\(https://evil.example\\)");
        section.GetProperty("activitySubtitle").GetString()!
            .Should().Contain("\\*bold\\*").And.Contain("\\_it\\_").And.Contain("\\`code\\`");
    }

    [UnitTest]
    public async Task FileSystemObjectStoreTriggerProbe_SkipsDirectorySymlinkEscape()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("honua-probe-root-");
        var outside = Directory.CreateTempSubdirectory("honua-probe-outside-");
        try
        {
            await File.WriteAllTextAsync(Path.Join(outside.FullName, "secret.csv"), "data");
            Directory.CreateSymbolicLink(Path.Join(root.FullName, "escape"), outside.FullName);

            var probe = new FileSystemObjectStoreTriggerProbe(new Dictionary<string, string> { ["store"] = root.FullName });
            var escaped = await probe.ProbeNewestAsync(new ObjectStoreTriggerConfig { StoreId = "store", Prefix = "escape" });
            var traversed = await probe.ProbeNewestAsync(new ObjectStoreTriggerConfig { StoreId = "store", Prefix = "" });

            escaped.Should().BeNull();
            traversed.Should().BeNull();
        }
        finally
        {
            root.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    private static AlertEventEnvelope CreateOpsEvent(string title, string body)
        => new()
        {
            DedupeKey = "ops:test:1",
            RuleId = 0,
            ServiceId = "deploy",
            LayerId = 0,
            ObjectId = 0,
            TriggerType = AlertTriggerType.Threshold,
            Generation = 0,
            Severity = AlertSeverity.Warning,
            OccurredAt = DateTimeOffset.UtcNow,
            PayloadJson = JsonSerializer.Serialize(
                new OpsAlertPayload
                {
                    Source = "deploy",
                    Severity = nameof(AlertSeverity.Warning),
                    Title = title,
                    Body = body,
                },
                OpsNotificationJsonContext.Default.OpsAlertPayload),
            IncidentStatus = AlertIncidentStatus.Started,
            Source = AlertEventSources.Ops,
        };

    private sealed class TestTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
