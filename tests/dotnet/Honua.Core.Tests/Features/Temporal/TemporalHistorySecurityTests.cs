// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Honua.Core.Features.Temporal.Services;
using Honua.Core.Queries.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Core.Tests.Features.Temporal;

public sealed partial class TemporalHistorySecurityTests
{
    private const string ServiceId = "svc-temporal";
    private const string ServiceName = "temporal-svc";
    private const int LayerId = 10;
    private const int StorageLayerId = 10;

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task AddTemporalHistory_RegistersLayerReadSecurityMaskingPolicyAsScoped()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IMetadataV2GraphProvider>());
        services.AddScoped(_ => Substitute.For<IChangeTracker>());
        services.AddScoped(_ => Substitute.For<IFeatureReader>());
        services.AddScoped(_ => Substitute.For<IFeatureWriter>());
        services.AddScoped(_ => Substitute.For<ITemporalRollbackAnnouncer>());
        services.AddScoped(_ => Substitute.For<IRowLevelSecurityFilterSource>());
        services.AddScoped(_ => Substitute.For<IFieldMaskSource>());
        services.AddTemporalHistory();

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();

        var maskingPolicy = scope.ServiceProvider.GetRequiredService<ITemporalMaskingPolicy>();
        maskingPolicy.Should().BeOfType<LayerReadSecurityTemporalMaskingPolicy>();
        scope.ServiceProvider.GetRequiredService<ITemporalHistoryService>().Should().BeOfType<TemporalHistoryService>();
        scope.ServiceProvider.GetRequiredService<TemporalRollbackExecution>().Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiffAsync_WithPolicyHiddenAndSourceColumnMasks_RedactsUpdateAndAddedValues()
    {
        var harness = CreateMaskedDiffHarness();

        var result = await harness.Service.DiffAsync(
            ServiceId,
            LayerId,
            new TemporalDiffRequest(TemporalCheckpoint.ForGeneration(2), TemporalCheckpoint.ForGeneration(20), null, null));

        result.Changes.Should().HaveCount(2);

        var addedFields = result.Changes.Single(c => c.ObjectId == 100).FieldChanges.ToDictionary(f => f.Field);
        addedFields["name"].Masked.Should().BeFalse();
        addedFields["name"].NewValue.Should().Be("alice");
        AssertAllMasked(addedFields, "ssn", "internal_note", "emp_salary", "tax_code");

        var updatedFields = result.Changes.Single(c => c.ObjectId == 200).FieldChanges.ToDictionary(f => f.Field);
        updatedFields["name"].Masked.Should().BeFalse();
        updatedFields["name"].OldValue.Should().BeOfType<JsonElement>().Which.GetString().Should().Be("old");
        updatedFields["name"].NewValue.Should().BeOfType<JsonElement>().Which.GetString().Should().Be("new");
        AssertAllMasked(updatedFields, "ssn", "internal_note", "emp_salary", "tax_code");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsOfAsync_WithPolicyMaskedAndHiddenFields_StripsMaskedAttributes()
    {
        var harness = CreateMaskedAsOfHarness();

        var result = await harness.Service.ReadAsOfAsync(ServiceId, LayerId, new TemporalAsOfRequest(Generation: 1));

        var attributes = result.Features.Should().ContainSingle().Subject.Attributes!;
        attributes.Should().ContainKey("name").WhoseValue.Should().Be("visible");
        attributes.Should().NotContainKey("ssn");
        attributes.Should().NotContainKey("hidden_col");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TemporalOperations_WithActiveRowLevelSecurity_RefuseAllHistoryAndRollbackAndHideCapabilities()
    {
        var rlsSource = Substitute.For<IRowLevelSecurityFilterSource>();
        rlsSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new SqlFragment("region = @p0", ["west"]));

        var harness = CreateHarness(new HarnessOptions { RlsFilterSource = rlsSource });
        harness.ChangeTracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(20L);
        harness.ChangeTracker.GetCommittedGenerationAsync(Arg.Any<CancellationToken>()).Returns(20L);

        var capability = await harness.Service.GetCapabilityAsync(ServiceId, LayerId);
        capability.SupportsHistory.Should().BeFalse();
        capability.SupportsAsOf.Should().BeFalse();
        capability.DeferredCapabilities.SupportsDiff.Should().BeFalse();
        capability.DeferredCapabilities.SupportsTimeline.Should().BeFalse();
        capability.DeferredCapabilities.SupportsAttribution.Should().BeFalse();
        capability.DeferredCapabilities.SupportsRollback.Should().BeFalse();

        await AssertAllOperationsRefusedWithMessageAsync(harness, "*row-level security*");
        await AssertNoStoreReadsOccurredAsync(harness);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TemporalOperations_WithStacInheritedPermanentFilter_RefuseReadsAndHideCapabilities()
    {
        var graph = BuildGraphWithStacInheritedFilter();
        var harness = CreateHarness(new HarnessOptions { GraphOverride = graph });

        var capability = await harness.Service.GetCapabilityAsync(ServiceId, LayerId);
        capability.SupportsHistory.Should().BeFalse();
        capability.DeferredCapabilities.SupportsRollback.Should().BeFalse();

        await FluentActions.Awaiting(() => harness.Service.DiffAsync(
                ServiceId, LayerId, new TemporalDiffRequest(TemporalCheckpoint.ForGeneration(1), null, null, null)))
            .Should().ThrowAsync<TemporalNotSupportedException>().WithMessage("*has a filter*");
        await FluentActions.Awaiting(() => harness.Service.ReadAsOfAsync(ServiceId, LayerId, new TemporalAsOfRequest(Generation: 1)))
            .Should().ThrowAsync<TemporalNotSupportedException>().WithMessage("*has a filter*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Rollback_OnMaskedLayer_IsRefusedWhileHistoryReadsRemainAdvertised()
    {
        var fieldMaskSource = Substitute.For<IFieldMaskSource>();
        fieldMaskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("ssn"));

        var harness = CreateHarness(new HarnessOptions { FieldMaskSource = fieldMaskSource });
        harness.ChangeTracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(20L);
        harness.ChangeTracker.GetCommittedGenerationAsync(Arg.Any<CancellationToken>()).Returns(20L);

        await AssertRollbackRefusedWhileHistoryAdvertisedAsync(harness, "*masked*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Rollback_WhenScopedRlsPolicyExistsForAnotherRole_IsRefusedEvenWhenCallerIsExempt()
    {
        var rlsStore = Substitute.For<IRlsPolicyStore>();
        rlsStore.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new RlsPolicy
            {
                PolicyId = Guid.NewGuid(),
                Role = "analyst",
                Service = ServiceName,
                Layer = "temporal-layer",
                Attribute = "region",
                ClaimType = "region",
                FilterExpression = "region = 'east'",
            },
        ]);

        var harness = CreateHarness(new HarnessOptions { RlsPolicyStore = rlsStore });
        harness.ChangeTracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(20L);
        harness.ChangeTracker.GetCommittedGenerationAsync(Arg.Any<CancellationToken>()).Returns(20L);

        await AssertRollbackRefusedWhileHistoryAdvertisedAsync(harness, "*row-level security*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Rollback_WhenScopedFieldMaskPolicyExistsForAnotherRole_IsRefusedEvenWhenCallerIsExempt()
    {
        var maskStore = Substitute.For<IFieldMaskPolicyStore>();
        maskStore.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new FieldMaskPolicy
            {
                PolicyId = Guid.NewGuid(),
                Role = "analyst",
                Service = ServiceName,
                Layer = "temporal-layer",
                Attribute = "ssn",
            },
        ]);

        var harness = CreateHarness(new HarnessOptions { FieldMaskPolicyStore = maskStore });
        harness.ChangeTracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(20L);
        harness.ChangeTracker.GetCommittedGenerationAsync(Arg.Any<CancellationToken>()).Returns(20L);

        await AssertRollbackRefusedWhileHistoryAdvertisedAsync(harness, "*masked*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TemporalRollbackExecution_WhenLayerHasMaskedFieldOrLiveFilter_RefusesWithoutWriting()
    {
        var historyStore = Substitute.For<ITemporalHistoryStore>();
        var writer = Substitute.For<IFeatureWriter>();
        var changeTracker = Substitute.For<IChangeTracker>();
        var announcer = Substitute.For<ITemporalRollbackAnnouncer>();
        var fieldMaskSource = Substitute.For<IFieldMaskSource>();
        fieldMaskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("ssn"));

        var execution = new TemporalRollbackExecution(new TemporalRollbackDependencies
        {
            HistoryStore = historyStore,
            FeatureWriter = writer,
            ChangeTracker = changeTracker,
            Announcer = announcer,
            ReadSecurity = new LayerReadSecurityResolver(null, null, null, fieldMaskSource),
        });

        await FluentActions.Awaiting(() => execution.RunAsync(CreateRollbackSubmission(), CancellationToken.None))
            .Should().ThrowAsync<TemporalNotSupportedException>().WithMessage("*masked*");
        await writer.DidNotReceiveWithAnyArgs().ApplyEditsAsync(default, default, default);
        await historyStore.DidNotReceiveWithAnyArgs().GetRollbackFeaturesAsync(default!, default);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsOfAsync_WhenHistoryIsCompactedPastRequestedGeneration_ThrowsValidationException()
    {
        var harness = CreateHarness(new HarnessOptions());
        harness.ChangeTracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(10L);
        harness.ChangeTracker.GetChangesInWindowAsync(Arg.Any<FeatureChangeWindow>(), Arg.Any<CancellationToken>())
            .Returns([]);
        harness.ChangeTracker.GetCompactedThroughGenerationAsync(Arg.Any<CancellationToken>()).Returns(5L);

        await FluentActions.Awaiting(() => harness.Service.ReadAsOfAsync(ServiceId, LayerId, new TemporalAsOfRequest(Generation: 0)))
            .Should().ThrowAsync<TemporalValidationException>()
            .WithMessage("*older than the retained change history*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadAsOfAsync_WhenHistoryIsCompactedToRequestedGeneration_Succeeds()
    {
        var harness = CreateHarness(new HarnessOptions());
        harness.ChangeTracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(10L);
        harness.ChangeTracker.GetChangesInWindowAsync(Arg.Any<FeatureChangeWindow>(), Arg.Any<CancellationToken>())
            .Returns([]);
        harness.ChangeTracker.GetCompactedThroughGenerationAsync(Arg.Any<CancellationToken>()).Returns(5L);

        var result = await harness.Service.ReadAsOfAsync(ServiceId, LayerId, new TemporalAsOfRequest(Generation: 5));

        result.ResolvedGeneration.Should().Be(5L);
    }
}
