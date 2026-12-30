// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Console.Abstractions;
using Honua.Core.Features.Console.Domain;
using Honua.Core.Features.DataEnrichment.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FieldWorkflows.Export;
using Honua.Core.Features.FieldWorkflows.Review;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Metadata.Services;
using Honua.Core.Features.Mobile.FieldCollection.Abstractions;
using Honua.Core.Features.Portal.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.SpatialAnalytics.Abstractions;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Core.Queries.Filters;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Collaboration.FeatureLocks;
using Honua.Server.Features.Console;
using Honua.Server.Features.Console.Services;
using Honua.Server.Features.DataEnrichment;
using Honua.Server.Features.DataEnrichment.Models;
using Honua.Server.Features.FieldWorkflows.Export;
using Honua.Server.Features.FieldWorkflows.Review;
using Honua.Server.Features.Forms;
using Honua.Server.Features.Geocoding;
using Honua.Server.Features.Mobile.FieldCollection;
using Honua.Server.Tests.Features.Alerts;
using Honua.Server.Tests.Infrastructure.Telemetry;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests;

[Protocol(TestProtocols.Admin)]
public sealed class AuditFixServer_Batch3FeaturesTests
{
    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task FEAT01_FormSubmissionService_ValidatesEffectiveDescriptorContentTypeWithFileUploadSecurity()
    {
        var graphProvider = new TestMetadataV2GraphProvider(new TestMetadataV2GraphBuilder().Build());
        var targetMetadataResolver = new FormTargetMetadataResolver(graphProvider);
        var limits = new LimitsOptions();
        var service = new FormSubmissionService(
            Substitute.For<IFormPackageStore>(),
            new FormPackageValidator(targetMetadataResolver, Options.Create(limits)),
            targetMetadataResolver,
            new FormSubmissionEdits(
                new FormTargetStore(
                    Substitute.For<IEditProcessor>(),
                    Substitute.For<IFeatureReader>(),
                    Substitute.For<IFeatureWriter>()),
                new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()),
                NullLogger<FormSubmissionEdits>.Instance),
            Substitute.For<IAttachmentStore>(),
            Options.Create(limits),
            Options.Create(new FileUploadSecurityOptions()),
            NullAuditLog.Instance,
            NullLogger<FormSubmissionService>.Instance);

        // Upload with benign multipart Content-Type "image/png" (allowed by both AttachmentLimits
        // and FileUploadSecurity) while the descriptor claims "image/svg+xml" (matches image/* in
        // AttachmentLimits so AttachmentContentTypeAllowed passes, but FileUploadSecurity blocks it).
        // FileUploadSecurity must receive effectiveContentType ("image/svg+xml") and reject it.
        var payload = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
        using var stream = new MemoryStream(payload);
        var formFile = new FormFile(stream, 0, payload.Length, "icon_part", "icon.png")
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/png",
        };
        var files = new FormFileCollection { formFile };
        var request = new FormSubmissionRequest
        {
            Attachments =
            [
                new FormSubmissionAttachmentDescriptor
                {
                    ClientAttachmentId = "att-1",
                    FieldId = "icon",
                    PartName = "icon_part",
                    Filename = "icon.png",
                    ContentType = "image/svg+xml",
                },
            ],
        };
        var packageVersion = new FormPackageVersion
        {
            FormId = "form-1",
            Version = 1,
            Package = new FormPackageDocument
            {
                AttachmentPolicy = new FormAttachmentPolicy
                {
                    Enabled = true,
                    AllowedContentTypes = ["image/png", "image/svg+xml"],
                },
            },
        };

        var (issues, _) = await service.ValidateAttachmentFilesAsync(request, files, packageVersion, CancellationToken.None);

        issues.Should().Contain(issue => issue.Code == "attachmentSecurityRejected",
            "effective descriptor content type 'image/svg+xml' must be validated by FileUploadSecurity");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void FEAT03_FeatureLockMutationRequest_FallsBackToNameIdentifierSubAndApiKeyIdWhenIdentityNameIsNull()
    {
        var request = new FeatureLockMutationRequest
        {
            ServiceName = "parcels",
            LayerId = 0,
            FeatureId = "1",
            HolderId = "holder-1",
        };

        var nameIdPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "oidc-user-42")], "Bearer"));
        request.ToHolder(nameIdPrincipal).PrincipalName.Should().Be("oidc-user-42");

        var subPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "sub-user-99")], "Bearer"));
        request.ToHolder(subPrincipal).PrincipalName.Should().Be("sub-user-99");

        var apiKeyPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("api_key_id", "key-77")], "ApiKey"));
        request.ToHolder(apiKeyPrincipal).PrincipalName.Should().Be("key-77");

        var unauthenticated = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "ignored")]));
        request.ToHolder(unauthenticated).PrincipalName.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task FEAT07_GeocodingHandler_RejectsNaNAndInfinityInSearchExtentAndLocation()
    {
        var coordinator = Substitute.For<IGeocodeCoordinatorService>();
        var registry = Substitute.For<IGeocodeProviderRegistry>();
        var handler = new GeocodingHandler(
            coordinator,
            registry,
            Options.Create(new GeocodingOptions()),
            NullLogger<GeocodingLogCategory>.Instance);

        var extentCtx = new DefaultHttpContext();
        extentCtx.Request.QueryString = new QueryString("?text=Main&searchExtent=NaN,0,1,1");
        var extentResult = await handler.HandleSuggestAsync(extentCtx, locatorName: null, CancellationToken.None);
        ((IStatusCodeHttpResult)extentResult).StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var locCtx = new DefaultHttpContext();
        locCtx.Request.QueryString = new QueryString("?text=Main&location=Infinity,37.8");
        var locResult = await handler.HandleSuggestAsync(locCtx, locatorName: null, CancellationToken.None);
        ((IStatusCodeHttpResult)locResult).StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var jsonLocCtx = new DefaultHttpContext();
        jsonLocCtx.Request.QueryString = new QueryString("?location=%7B%22x%22%3A%22NaN%22%2C%22y%22%3A37.8%7D");
        var revResult = await handler.HandleReverseGeocodeAsync(jsonLocCtx, locatorName: null, CancellationToken.None);
        ((IStatusCodeHttpResult)revResult).StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        await coordinator.DidNotReceiveWithAnyArgs().SuggestAsync(default!, default, default, default);
        await coordinator.DidNotReceiveWithAnyArgs().ReverseGeocodeAsync(default!, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task FEAT08_AlertPipeline_KeysServiceLookupByStorageLayerIdAcrossMultipleServices()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("resource.shared", "SharedParcels")
            .AddStorageBinding("binding.shared", "resource.shared", "shared_parcels", storageLayerId: 42)
            .AddService("service.alpha", "svc-alpha")
            .AddService("service.beta", "svc-beta")
            .AddPublication("pub.alpha.0", "service.alpha", "resource.shared", layerIndex: 0)
            .AddPublication("pub.beta.1", "service.beta", "resource.shared", layerIndex: 1)
            .Build();
        var graphProvider = new TestMetadataV2GraphProvider(graph);

        var changeReader = Substitute.For<IAlertChangeReader>();
        var ruleRepository = Substitute.For<IAlertRuleRepository>();
        var stateStore = Substitute.For<IAlertStateStore>();
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var featureReader = Substitute.For<IFeatureReader>();
        var evaluator = Substitute.For<IAlertEvaluator>();
        var editionPolicy = Substitute.For<IAlertEditionPolicy>();

        var alphaRule = new AlertRuleDefinition
        {
            RuleId = 101,
            ServiceId = "svc-alpha",
            LayerId = 42,
            RuleName = "alpha-rule",
            TriggerType = AlertTriggerType.Enter,
            Severity = AlertSeverity.Warning,
            EditionRequired = AlertEdition.Pro,
            Channels = ImmutableArray<AlertChannelType>.Empty,
            IsActive = true,
        };
        var betaRule = alphaRule with { RuleId = 102, ServiceId = "svc-beta", RuleName = "beta-rule" };

        changeReader.GetChangesAfterAsync(0, 10, Arg.Any<CancellationToken>())
            .Returns([new AlertChange
            {
                Generation = 5,
                LayerId = 42,
                ObjectId = 1,
                Operation = AlertChangeOperation.Update,
                ChangedAt = DateTimeOffset.UtcNow,
            }]);

        IReadOnlyCollection<AlertRuleLookupKey>? capturedKeys = null;
        ruleRepository.GetActiveRulesAsync(Arg.Any<IReadOnlyCollection<AlertRuleLookupKey>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedKeys = call.Arg<IReadOnlyCollection<AlertRuleLookupKey>>();
                return new Dictionary<AlertRuleLookupKey, IReadOnlyList<AlertRuleDefinition>>
                {
                    [new AlertRuleLookupKey("svc-alpha", 42)] = [alphaRule],
                    [new AlertRuleLookupKey("svc-beta", 42)] = [betaRule],
                };
            });
        ruleRepository.GetZonesAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, AlertZoneDefinition>());
        stateStore.GetManyAsync(Arg.Any<IReadOnlyCollection<AlertStateLookupKey>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<AlertStateLookupKey, AlertStateSnapshot>());
        featureReader.GetAsync(42, 1, Arg.Any<CancellationToken>())
            .Returns(Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty));
        editionPolicy.IsRuleAllowed(Arg.Any<AlertRuleDefinition>()).Returns(true);
        evaluator.EvaluateAsync(Arg.Any<AlertChange>(), Arg.Any<Feature?>(), Arg.Any<AlertRuleDefinition>(), Arg.Any<AlertZoneDefinition?>(), Arg.Any<AlertStateSnapshot?>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new AlertEvaluationResult());

        var dispatchWriter = new AlertDispatchWriter(outbox, TestTelemetry.CreateAlertPipelineMetrics(), NullLogger<AlertDispatchWriter>.Instance);
        var pipeline = new AlertPipeline(
            changeReader, ruleRepository, stateStore, featureReader, graphProvider, evaluator, editionPolicy, dispatchWriter, NullLogger<AlertPipeline>.Instance);

        await pipeline.ProcessChangesAsync(0, 10, DateTimeOffset.UtcNow, CancellationToken.None);

        capturedKeys.Should().NotBeNull();
        capturedKeys.Should().Contain(new AlertRuleLookupKey("svc-alpha", 42));
        capturedKeys.Should().Contain(new AlertRuleLookupKey("svc-beta", 42));
        await evaluator.Received(1).EvaluateAsync(
            Arg.Any<AlertChange>(),
            Arg.Any<Feature?>(),
            alphaRule,
            Arg.Any<AlertZoneDefinition?>(),
            Arg.Any<AlertStateSnapshot?>(),
            Arg.Any<DateTimeOffset>(),
            Arg.Any<CancellationToken>());
        await evaluator.Received(1).EvaluateAsync(
            Arg.Any<AlertChange>(),
            Arg.Any<Feature?>(),
            betaRule,
            Arg.Any<AlertZoneDefinition?>(),
            Arg.Any<AlertStateSnapshot?>(),
            Arg.Any<DateTimeOffset>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task FEAT09_DigestFlushBackgroundService_EnforcesDisabledEditionSuppressionAndSecretResolution()
    {
        // 1. Disabled alerts must not claim or send even via scheduled tick handler.
        var disabledDispatchStore = Substitute.For<IAlertDispatchStore>();
        var disabledEventStore = Substitute.For<IAlertEventStore>();
        await using (var sp = new ServiceCollection()
            .AddSingleton(disabledDispatchStore)
            .AddSingleton(disabledEventStore)
            .BuildServiceProvider())
        {
            using var disabledSvc = new DigestFlushBackgroundService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<IHttpClientFactory>(),
                Options.Create(new AlertOptions
                {
                    Enabled = false,
                    Dispatch = new AlertDispatchOptions
                    {
                        Digest = new DigestAlertOptions { WebhookUrl = AlertTestFixtures.RoutableWebhookBaseUrl + "/digest", WebhookSecret = "sec" },
                    },
                }),
                NullLogger<DigestFlushBackgroundService>.Instance);
            var tickHandler = new DigestFlushScheduledTickHandler(disabledSvc);
            await tickHandler.RunTickAsync(CancellationToken.None);
        }
        await disabledDispatchStore.DidNotReceiveWithAnyArgs().ClaimPendingDigestAsync(default, default, default);

        // 2. Unentitled Digest channel must not claim or send.
        var unentitledDispatchStore = Substitute.For<IAlertDispatchStore>();
        var editionPolicy = Substitute.For<IAlertEditionPolicy>();
        editionPolicy.IsChannelAllowed(AlertChannelType.Digest).Returns(false);
        await using (var sp = new ServiceCollection()
            .AddSingleton(unentitledDispatchStore)
            .AddSingleton(Substitute.For<IAlertEventStore>())
            .AddSingleton(editionPolicy)
            .BuildServiceProvider())
        {
            using var svc = new DigestFlushBackgroundService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<IHttpClientFactory>(),
                Options.Create(new AlertOptions
                {
                    Enabled = true,
                    Dispatch = new AlertDispatchOptions
                    {
                        Digest = new DigestAlertOptions { WebhookUrl = AlertTestFixtures.RoutableWebhookBaseUrl + "/digest", WebhookSecret = "sec" },
                    },
                }),
                NullLogger<DigestFlushBackgroundService>.Instance);
            await svc.FlushAsync(CancellationToken.None);
        }
        await unentitledDispatchStore.DidNotReceiveWithAnyArgs().ClaimPendingDigestAsync(default, default, default);

        // 3. Suppressed event is rescheduled and never sent.
        var suppressedUntil = DateTimeOffset.UtcNow.AddHours(2);
        var supDispatchStore = Substitute.For<IAlertDispatchStore>();
        var supEventStore = Substitute.For<IAlertEventStore>();
        var lifecycleStore = Substitute.For<IAlertLifecycleStore>();
        var supItem = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with { DispatchId = 31, EventId = 301 };
        supDispatchStore.ClaimPendingDigestAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([supItem]);
        supEventStore.GetAsync(301, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-suppressed"));
        lifecycleStore.GetAsync(301, Arg.Any<CancellationToken>())
            .Returns(new AlertEventLifecycle
            {
                EventId = 301,
                Status = AlertLifecycleStatus.Suppressed,
                SuppressedUntil = suppressedUntil,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        var supHttpFactory = Substitute.For<IHttpClientFactory>();

        await using (var sp = new ServiceCollection()
            .AddSingleton(supDispatchStore)
            .AddSingleton(supEventStore)
            .AddSingleton(lifecycleStore)
            .BuildServiceProvider())
        {
            using var svc = new DigestFlushBackgroundService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                supHttpFactory,
                Options.Create(new AlertOptions
                {
                    Enabled = true,
                    Dispatch = new AlertDispatchOptions
                    {
                        Digest = new DigestAlertOptions { WebhookUrl = AlertTestFixtures.RoutableWebhookBaseUrl + "/digest", WebhookSecret = "sec" },
                    },
                }),
                NullLogger<DigestFlushBackgroundService>.Instance);
            await svc.FlushAsync(CancellationToken.None);
        }
        await supDispatchStore.Received(1).RescheduleAsync(31, supItem.ClaimToken, suppressedUntil, Arg.Any<CancellationToken>());
        supHttpFactory.DidNotReceiveWithAnyArgs().CreateClient(default!);

        // 4. Secret reference is resolved via ISecretProvider before HMAC signing.
        var secDispatchStore = Substitute.For<IAlertDispatchStore>();
        var secEventStore = Substitute.For<IAlertEventStore>();
        var secretProvider = Substitute.For<ISecretProvider>();
        var secItem = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with { DispatchId = 41, EventId = 401 };
        secDispatchStore.ClaimPendingDigestAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([secItem]);
        secEventStore.GetAsync(401, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-secret"));
        secretProvider.IsSecretReference("aws:secretsmanager:digest-key").Returns(true);
        secretProvider.GetSecretAsync("aws:secretsmanager:digest-key", Arg.Any<CancellationToken>())
            .Returns("resolved-actual-hmac-secret");

        using var captureHandler = new CaptureSignatureHandler();
        using var httpClient = new HttpClient(captureHandler);
        var secHttpFactory = Substitute.For<IHttpClientFactory>();
        secHttpFactory.CreateClient("alerts-digest").Returns(httpClient);

        await using (var sp = new ServiceCollection()
            .AddSingleton(secDispatchStore)
            .AddSingleton(secEventStore)
            .AddSingleton(secretProvider)
            .BuildServiceProvider())
        {
            using var svc = new DigestFlushBackgroundService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                secHttpFactory,
                Options.Create(new AlertOptions
                {
                    Enabled = true,
                    Dispatch = new AlertDispatchOptions
                    {
                        Digest = new DigestAlertOptions
                        {
                            WebhookUrl = AlertTestFixtures.RoutableWebhookBaseUrl + "/digest",
                            WebhookSecret = "aws:secretsmanager:digest-key",
                        },
                    },
                }),
                NullLogger<DigestFlushBackgroundService>.Instance);
            await svc.FlushAsync(CancellationToken.None);
        }

        captureHandler.LastSignature.Should().NotBeNullOrWhiteSpace();
        var expectedSig = "sha256=" + WebhookDeliveryHelper.ComputeSignature(
            "resolved-actual-hmac-secret", captureHandler.LastTimestamp!, captureHandler.LastBody);
        captureHandler.LastSignature.Should().Be(expectedSig,
            "digest signature must use resolved secret, never raw secret reference text");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task FEAT10_GeocodingSuggest_EnforcesQueryLimitsAndCountryFilterValidation()
    {
        var coordinator = Substitute.For<IGeocodeCoordinatorService>();
        var registry = Substitute.For<IGeocodeProviderRegistry>();
        var handler = new GeocodingHandler(
            coordinator,
            registry,
            Options.Create(new GeocodingOptions()),
            NullLogger<GeocodingLogCategory>.Instance);

        // Oversized text exceeds GeocodeQueryLimits.MaxQueryLength.
        var longTextCtx = new DefaultHttpContext();
        longTextCtx.Request.QueryString = new QueryString("?text=" + new string('a', 600));
        var longResult = await handler.HandleSuggestAsync(longTextCtx, locatorName: null, CancellationToken.None);
        ((IStatusCodeHttpResult)longResult).StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        // Invalid countryCodes rejected before provider dispatch.
        var badCountryCtx = new DefaultHttpContext();
        badCountryCtx.Request.QueryString = new QueryString("?text=Main&countryCodes=NOT_A_VALID_COUNTRY_CODE_999");
        var badCountryResult = await handler.HandleSuggestAsync(badCountryCtx, locatorName: null, CancellationToken.None);
        ((IStatusCodeHttpResult)badCountryResult).StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        await coordinator.DidNotReceiveWithAnyArgs().SuggestAsync(default!, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task FEAT11_ConsoleShareStores_RejectEmbedTokenWhenAudienceHasChanged()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var inMemory = new InMemoryConsoleShareStore(new FixedTimeProvider(now));

        await inMemory.SetEmbedAsync("item-1", ConsoleShareAccessTier.PublicLink, enabled: true, ConsoleEmbedAudience.Content, "admin-1");
        var token = await inMemory.MintEmbedTokenAsync("item-1", ConsoleShareAccessTier.PublicLink, ConsoleEmbedAudience.Content, TimeSpan.FromMinutes(30), "admin-1");
        token.Token.Should().NotBeNullOrEmpty();

        (await inMemory.RedeemEmbedTokenAsync(token.Token!)).Should().NotBeNull();

        // Operator changes embed audience from Content to Map — previously minted Content token must no longer redeem.
        await inMemory.SetEmbedAsync("item-1", ConsoleShareAccessTier.PublicLink, enabled: true, ConsoleEmbedAudience.Map, "admin-1");
        (await inMemory.RedeemEmbedTokenAsync(token.Token!)).Should().BeNull(
            "InMemoryConsoleShareStore must reject embed tokens whose audience no longer matches the share's EmbedAudience");

        // Verify PostgresConsoleShareStore validation predicate enforces identical audience and private-tier checks.
        var pgShare = new StoredConsoleShare
        {
            ItemId = "item-1",
            AccessTier = ConsoleShareAccessTier.PublicLink,
            EmbedEnabled = true,
            EmbedAudience = ConsoleEmbedAudience.Map,
        };
        var matchingToken = new StoredConsoleEmbedToken
        {
            TokenId = "tok-1",
            ItemId = "item-1",
            Audience = ConsoleEmbedAudience.Map,
            ExpiresAt = now.AddMinutes(30),
        };
        var staleAudienceToken = matchingToken with { Audience = ConsoleEmbedAudience.Content };
        var privateShare = pgShare with { AccessTier = ConsoleShareAccessTier.Private };

        PostgresConsoleShareStore.IsEmbedTokenValid(pgShare, matchingToken, now).Should().BeTrue();
        PostgresConsoleShareStore.IsEmbedTokenValid(pgShare, staleAudienceToken, now).Should().BeFalse(
            "PostgresConsoleShareStore must reject embed tokens whose audience no longer matches share.EmbedAudience");
        PostgresConsoleShareStore.IsEmbedTokenValid(privateShare, matchingToken, now).Should().BeFalse(
            "PostgresConsoleShareStore must reject embed tokens when share access tier is Private");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task FEAT12_ConsoleSessionAndActionEndpoints_DenyTenantBoundAdmin403()
    {
        using var host = await StartTenantBoundAdminHostAsync(
            services =>
            {
                services.AddHttpContextAccessor();
                services.AddSingleton<IAuthoredConsoleContent>(new InMemoryConsoleContentStore(TimeProvider.System));
                services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(new TestMetadataV2GraphBuilder().Build()));
                services.AddSingleton(Substitute.For<IAccessPolicyEvaluator>());
                services.AddSingleton(Substitute.For<IPortalResourceReadAuthorizer>());
                services.AddSingleton<PublishedMetadataProjection>();
                services.AddScoped<PublishedConsoleContent>();
                services.AddScoped<ProjectedConsoleContentStore>();
                services.AddSingleton(ConsolePersistenceNotice.InMemory);
                services.AddSingleton(Substitute.For<IRuntimeServerSettingsStore>());
                services.AddSingleton(Substitute.For<IConsoleActionEvaluator>());
                services.AddSingleton(Substitute.For<IConsoleContentStore>());
            },
            endpoints =>
            {
                endpoints.MapConsoleSessionEndpoints();
                endpoints.MapConsoleActionEndpoints();
            });

        using var client = host.GetTestClient();
        var sessionResp = await client.GetAsync("/api/v1/console/session");
        using var actionBody = new StringContent("{\"targets\":[]}", Encoding.UTF8, "application/json");
        var actionResp = await client.PostAsync("/api/v1/console/actions/check", actionBody);

        sessionResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        actionResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await sessionResp.Content.ReadAsStringAsync()).Should().Contain(PlatformDeployAuthority.DenialCode);
        (await actionResp.Content.ReadAsStringAsync()).Should().Contain(PlatformDeployAuthority.DenialCode);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task FEAT13_FieldReviewAndExportEndpoints_DenyTenantBoundAdmin403()
    {
        using var host = await StartTenantBoundAdminHostAsync(
            services =>
            {
                services.AddSingleton<IAuditLog>(NullAuditLog.Instance);
                services.AddSingleton(Substitute.For<IFieldReviewStore>());
                services.AddSingleton(Substitute.For<IFieldExportStore>());
                services.AddScoped<FieldReviewService>();
                services.AddScoped<FieldExportService>();
            },
            endpoints =>
            {
                endpoints.MapFieldReviewEndpoints();
                endpoints.MapFieldExportEndpoints();
            });

        using var client = host.GetTestClient();
        var reviewResp = await client.GetAsync("/api/v1/admin/field-workflows/submissions");
        var exportResp = await client.GetAsync("/api/v1/admin/field-workflows/exports");

        reviewResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        exportResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reviewResp.Content.ReadAsStringAsync()).Should().Contain(PlatformDeployAuthority.DenialCode);
        (await exportResp.Content.ReadAsStringAsync()).Should().Contain(PlatformDeployAuthority.DenialCode);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task FEAT14_FieldCollectionSyncEndpoints_DenyTenantBoundAdmin403()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddApiVersioning();
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(AuthenticationExtensions.AdminPolicy, p => p.RequireAuthenticatedUser());
        builder.Services.AddSingleton<IOptions<TenantContextOptions>>(
            Options.Create(new TenantContextOptions { Enabled = true }));
        builder.Services.AddSingleton(Substitute.For<IFieldCollectionSyncStore>());

        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "tenant-admin-1"),
                new Claim(ClaimTypes.Role, "admin"),
                new Claim("tenant_id", "tenant-a"),
            ], "Bearer"));
            await next().ConfigureAwait(false);
        });
        app.UseRouting();
        app.UseAuthorization();
        app.MapFieldCollectionSyncEndpoints();

        await app.StartAsync();
        using var client = app.GetTestClient();
        var response = await client.GetAsync("/api/v1/fieldcollection/generation");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain(PlatformDeployAuthority.DenialCode);
        await app.StopAsync();
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task FEAT15_DataEnrichment_RejectsNullAggregateElementAndAppliesStatisticFieldTypes()
    {
        // 1. Null aggregate element must return clean validation error, not throw NullReferenceException.
        var ok = DataEnrichmentRequestHandlers.TryBuildStatistics([null!], out var stats, out var error);
        ok.Should().BeFalse();
        stats.Should().BeNull();
        error.Should().Contain("null");

        // 2. HandleEnrichPost must populate FieldType on OutStatistics before invoking QuerySpatialJoinAsync.
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-source",
                "SourceParcels",
                fields: [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer }])
            .AddStorageBinding("bind-source", "res-source", "source_parcels", storageLayerId: 1)
            .AddResource(
                "res-census",
                "CensusTracts",
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                    new MetadataV2Field { Name = "median_income", Type = MetadataV2FieldType.Double },
                ])
            .AddStorageBinding("bind-census", "res-census", "census_tracts", storageLayerId: 2)
            .AddService("svc-enrich", "enrichment")
            .AddPublication("pub-source", "svc-enrich", "res-source", layerIndex: 1)
            .AddPublication("pub-census", "svc-enrich", "res-census", layerIndex: 2)
            .Build();
        var graphProvider = new TestMetadataV2GraphProvider(graph);

        var catalogOptions = Options.Create(new EnrichmentCatalogOptions
        {
            Datasets =
            [
                new EnrichmentDatasetOptions
                {
                    Key = "census",
                    DisplayName = "Census",
                    Category = "demographics",
                    LayerId = 2,
                    Predicate = "intersects",
                    Attributes = ["median_income"],
                },
            ],
        });
        var catalogService = new EnrichmentDatasetCatalogService(
            store: null,
            new EnrichmentCatalog(catalogOptions),
            cache: null,
            schemaContext: null);

        var entitlementService = Substitute.For<ILicenseEntitlementService>();
        entitlementService.CheckEntitlement(Arg.Any<string>()).Returns(call =>
            new LicenseEntitlementDecision(
                call.Arg<string>(),
                IsActive: true,
                HonuaEdition.Enterprise,
                LicenseValidationState.Valid,
                RequiredEdition: null,
                UpgradeMessage: string.Empty));
        entitlementService.GetSnapshot().Returns(new LicenseSnapshot(
            HonuaEdition.Enterprise,
            IsValid: true,
            LicenseValidationState.Valid,
            ExpiresAt: null,
            LicensedTo: null,
            LicenseId: null,
            IssuedAt: null,
            Entitlements: [],
            ActiveEntitlementKeys: new HashSet<string>(["analytics.spatial-join"]),
            SnapshotVersion: 1,
            KeyId: null));

        SpatialJoinQuery? capturedJoinQuery = null;
        var reader = Substitute.For<ISpatialAnalyticsReader>();
        reader.QuerySpatialJoinAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<SpatialJoinQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedJoinQuery = call.Arg<SpatialJoinQuery>();
                return Task.FromResult(ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty);
            });

        var licenseStatusProvider = Substitute.For<ILicenseStatusProvider>();
        licenseStatusProvider.GetCurrentStatus().Returns(new LicenseStatus(
            HonuaEdition.Enterprise,
            IsValid: true,
            ExpiresAt: null,
            LicensedTo: null));

        var accessEvaluator = Substitute.For<IAccessPolicyEvaluator>();
        accessEvaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns((Honua.Core.Features.Security.Domain.AccessDecision)AccessDecision.Allowed());
        accessEvaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(Task.FromResult((Honua.Core.Features.Security.Domain.AccessDecision)AccessDecision.Allowed()));

        await using var sp = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(catalogService)
            .AddSingleton(entitlementService)
            .AddSingleton(licenseStatusProvider)
            .AddSingleton(accessEvaluator)
            .AddSingleton(Substitute.For<IFilterExpressionService>())
            .AddSingleton(reader)
            .AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions()))
            .BuildServiceProvider();

        const string bodyJson = """
            {
              "datasetKey": "census",
              "sourceLayerId": 1,
              "aggregates": [
                { "statisticType": "sum", "onField": "median_income", "outName": "total_income" }
              ]
            }
            """;
        using var requestBody = new MemoryStream(Encoding.UTF8.GetBytes(bodyJson));
        var httpContext = new DefaultHttpContext { RequestServices = sp };
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.Body = requestBody;

        var result = await DataEnrichmentRequestHandlers.HandleEnrichPost(httpContext);

        (((IStatusCodeHttpResult)result).StatusCode ?? StatusCodes.Status200OK).Should().Be(StatusCodes.Status200OK);
        capturedJoinQuery.Should().NotBeNull();
        capturedJoinQuery!.Value.OutStatistics.Should().NotBeNull();
        capturedJoinQuery.Value.OutStatistics!.Value.Should().ContainSingle()
            .Which.FieldType.Should().Be(MetadataV2FieldType.Double,
                "HandleEnrichPost must call ApplyStatisticFieldTypes so string/numeric aggregate typing works in SQL generation");
    }

    private static async Task<IHost> StartTenantBoundAdminHostAsync(
        Action<IServiceCollection> configureServices,
        Action<IEndpointRouteBuilder> mapEndpoints)
    {
        var host = new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder
                    .UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddApiVersioning();
                        services.AddAuthorizationBuilder()
                            .AddPolicy(AuthenticationExtensions.AdminPolicy, p => p.RequireAuthenticatedUser());
                        services.AddSingleton<IOptions<TenantContextOptions>>(
                            Options.Create(new TenantContextOptions { Enabled = true }));
                        configureServices(services);
                    })
                    .Configure(app =>
                    {
                        app.Use(async (context, next) =>
                        {
                            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                            [
                                new Claim(ClaimTypes.NameIdentifier, "tenant-admin-1"),
                                new Claim(ClaimTypes.Role, "admin"),
                                new Claim("tenant_id", "tenant-a"),
                            ], "Bearer"));
                            await next().ConfigureAwait(false);
                        });
                        app.UseRouting();
                        app.UseAuthorization();
                        app.UseEndpoints(mapEndpoints);
                    });
            })
            .Build();

        await host.StartAsync();
        return host;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class CaptureSignatureHandler : HttpMessageHandler
    {
        public string LastBody { get; private set; } = string.Empty;
        public string? LastTimestamp { get; private set; }
        public string? LastSignature { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            LastTimestamp = request.Headers.GetValues("X-Honua-Event-Timestamp").Single();
            LastSignature = request.Headers.GetValues("X-Honua-Signature").Single();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
