// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Guardrails;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace Honua.Core.Tests.Features.Guardrails;

public class DefaultGuardrailLadderTests
{
    private static DefaultGuardrailLadder CreateLadder(
        HonuaEdition edition = HonuaEdition.Community,
        GuardrailLadderOptions? options = null,
        Honua.Core.Features.Guardrails.Abstractions.IOpsActionGuardrailCatalog? catalog = null,
        LicenseMode mode = LicenseMode.Enabled)
    {
        var entitlements = new Mock<ILicenseEntitlementService>();
        entitlements
            .Setup(service => service.GetSnapshot())
            .Returns(CreateSnapshot(edition, mode));

        return new DefaultGuardrailLadder(
            entitlements.Object,
            Options.Create(options ?? new GuardrailLadderOptions()),
            catalog);
    }

    // Mirrors DisabledLicenseService.CreateSnapshot: Disabled mode reports Enterprise with a
    // Disabled validation state.
    private static DefaultGuardrailLadder CreateDisabledLadder(GuardrailLadderOptions? options = null)
        => CreateLadder(HonuaEdition.Enterprise, options, mode: LicenseMode.Disabled);

    private static LicenseSnapshot CreateSnapshot(HonuaEdition edition, LicenseMode mode = LicenseMode.Enabled) => new(
        edition,
        IsValid: true,
        mode == LicenseMode.Disabled ? LicenseValidationState.Disabled : LicenseValidationState.Valid,
        ExpiresAt: null,
        LicensedTo: "test",
        LicenseId: "test",
        IssuedAt: null,
        Entitlements: [],
        ActiveEntitlementKeys: new HashSet<string>(),
        SnapshotVersion: 1,
        KeyId: null)
    {
        Mode = mode
    };

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(OperationClass.AdminConfigChange)]
    [InlineData(OperationClass.Deploy)]
    [InlineData(OperationClass.MetadataRelease)]
    [InlineData(OperationClass.Seed)]
    [InlineData(OperationClass.Geoprocess)]
    [InlineData(OperationClass.ServicePublish)]
    public void Resolve_LicensingDisabled_ClassesKeepEnterpriseApprovalDefault(OperationClass operationClass)
    {
        var ladder = CreateDisabledLadder();

        var decision = ladder.Resolve(operationClass);

        Assert.Equal(GuardrailTier.RequiresApproval, decision.Tier);
        Assert.Equal("default-policy", decision.Source);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(HonuaEdition.Community, OperationClass.AdminConfigChange, GuardrailTier.DirectExecute)]
    [InlineData(HonuaEdition.Community, OperationClass.Deploy, GuardrailTier.DirectExecute)]
    [InlineData(HonuaEdition.Community, OperationClass.MetadataRelease, GuardrailTier.DirectExecute)]
    [InlineData(HonuaEdition.Community, OperationClass.Seed, GuardrailTier.DirectExecute)]
    [InlineData(HonuaEdition.Pro, OperationClass.AdminConfigChange, GuardrailTier.DirectExecute)]
    [InlineData(HonuaEdition.Pro, OperationClass.Deploy, GuardrailTier.DirectExecute)]
    [InlineData(HonuaEdition.Pro, OperationClass.MetadataRelease, GuardrailTier.DirectExecute)]
    [InlineData(HonuaEdition.Pro, OperationClass.Seed, GuardrailTier.DirectExecute)]
    [InlineData(HonuaEdition.Enterprise, OperationClass.AdminConfigChange, GuardrailTier.RequiresApproval)]
    [InlineData(HonuaEdition.Enterprise, OperationClass.Deploy, GuardrailTier.RequiresApproval)]
    [InlineData(HonuaEdition.Enterprise, OperationClass.MetadataRelease, GuardrailTier.RequiresApproval)]
    [InlineData(HonuaEdition.Enterprise, OperationClass.Seed, GuardrailTier.RequiresApproval)]
    public void Resolve_DefaultPolicy_ReturnsExpectedTierForEditionAndClass(
        HonuaEdition edition,
        OperationClass operationClass,
        GuardrailTier expectedTier)
    {
        var ladder = CreateLadder(edition);

        var decision = ladder.Resolve(operationClass, edition);

        Assert.Equal(expectedTier, decision.Tier);
        Assert.Equal(operationClass, decision.OperationClass);
        Assert.Equal(edition, decision.Edition);
    }

    [UnitTest]
    public void Resolve_UsesActiveEditionFromSnapshot_WhenEditionNotSupplied()
    {
        var ladder = CreateLadder(HonuaEdition.Enterprise);

        var decision = ladder.Resolve(OperationClass.Deploy);

        Assert.Equal(GuardrailTier.RequiresApproval, decision.Tier);
        Assert.Equal(HonuaEdition.Enterprise, decision.Edition);
    }

    [UnitTest]
    public void Resolve_OperatorOverride_TightensCommunityToApproval()
    {
        var options = new GuardrailLadderOptions
        {
            Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Deploy"] = "RequiresApproval"
            }
        };
        var ladder = CreateLadder(HonuaEdition.Community, options);

        var decision = ladder.Resolve(OperationClass.Deploy, HonuaEdition.Community);

        Assert.Equal(GuardrailTier.RequiresApproval, decision.Tier);
        Assert.Equal("operator-override", decision.Source);
    }

    [UnitTest]
    public void Resolve_OperatorOverride_CanBlockOperation()
    {
        var options = new GuardrailLadderOptions
        {
            Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Seed"] = "Blocked"
            }
        };
        var ladder = CreateLadder(HonuaEdition.Pro, options);

        var decision = ladder.Resolve(OperationClass.Seed, HonuaEdition.Pro);

        Assert.Equal(GuardrailTier.Blocked, decision.Tier);
    }

    [UnitTest]
    public void Resolve_InvalidOverrideValue_FailsClosedAndLogsWarning()
    {
        var logger = new CapturingLogger<DefaultGuardrailLadder>();
        var options = new GuardrailLadderOptions
        {
            Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Deploy"] = "not-a-tier"
            }
        };
        var ladder = new DefaultGuardrailLadder(
            new FixedLicenseEntitlementService(CreateSnapshot(HonuaEdition.Enterprise)),
            Options.Create(options),
            logger: logger);

        var decision = ladder.Resolve(OperationClass.Deploy, HonuaEdition.Enterprise);

        Assert.Equal(GuardrailTier.RequiresApproval, decision.Tier);
        Assert.Equal(DefaultGuardrailLadder.InvalidOverrideSource, decision.Source);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(8872, entry.EventId.Id);
        Assert.Contains("not-a-tier", entry.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void GuardrailLadderOptionsValidator_RejectsInvalidOverridesAndAcceptsValidOnes()
    {
        var validator = new GuardrailLadderOptionsValidator();

        var valid = validator.Validate(null, new GuardrailLadderOptions
        {
            Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Deploy"] = "Blocked",
                ["Seed"] = "RequiresApproval"
            }
        });
        Assert.True(valid.Succeeded);

        var invalidTier = validator.Validate(null, new GuardrailLadderOptions
        {
            Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Deploy"] = "Blokced"
            }
        });
        Assert.True(invalidTier.Failed);
        Assert.Contains("Blokced", invalidTier.FailureMessage, StringComparison.Ordinal);

        var invalidKey = validator.Validate(null, new GuardrailLadderOptions
        {
            Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["NotAClass"] = "Blocked"
            }
        });
        Assert.True(invalidKey.Failed);
        Assert.Contains("NotAClass", invalidKey.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(HonuaEdition.Community, "Blokced")]
    [InlineData(HonuaEdition.Pro, "Deny")]
    [InlineData(HonuaEdition.Community, "   ")]
    [InlineData(HonuaEdition.Pro, "999")]
    public void Resolve_UnparseableOverrideOnCommunityOrPro_FailsClosedToRequiresApproval(
        HonuaEdition edition,
        string invalidTier)
    {
        var options = new GuardrailLadderOptions
        {
            Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Deploy"] = invalidTier
            }
        };
        var ladder = CreateLadder(edition, options);

        var decision = ladder.Resolve(OperationClass.Deploy, edition);

        Assert.Equal(GuardrailTier.RequiresApproval, decision.Tier);
        Assert.Equal("invalid-override-fail-closed", decision.Source);
    }

    [UnitTest]
    public void Resolve_UnknownClass_FailsClosedWhenConfigured()
    {
        var ladder = CreateLadder(
            HonuaEdition.Pro,
            new GuardrailLadderOptions { FailClosed = true });

        var decision = ladder.Resolve((OperationClass)999, HonuaEdition.Pro);

        Assert.Equal(GuardrailTier.RequiresApproval, decision.Tier);
        Assert.Equal("fail-closed-unknown-class", decision.Source);
    }

    [UnitTest]
    public void Resolve_UnknownClass_OpensInDevelopmentWhenFailClosedDisabled()
    {
        var ladder = CreateLadder(
            HonuaEdition.Pro,
            new GuardrailLadderOptions { FailClosed = false });

        var decision = ladder.Resolve((OperationClass)999, HonuaEdition.Pro);

        Assert.Equal(GuardrailTier.DirectExecute, decision.Tier);
    }

    // ------------------------------------------------------------------
    // Ops-action discriminator resolution
    // ------------------------------------------------------------------

    [UnitTest]
    public void Resolve_NullDiscriminator_FallsBackToClassResolution()
    {
        var ladder = CreateLadder(HonuaEdition.Community, catalog: new StubActionCatalog());

        var decision = ladder.Resolve(OperationClass.AdminConfigChange, actionDiscriminator: null, HonuaEdition.Community);

        Assert.Equal(GuardrailTier.DirectExecute, decision.Tier);
        Assert.Equal("default-policy", decision.Source);
    }

    [UnitTest]
    public void Resolve_UnknownAction_FailsClosedToBlocked()
    {
        var ladder = CreateLadder(HonuaEdition.Community, catalog: new StubActionCatalog());

        var decision = ladder.Resolve(OperationClass.AdminConfigChange, "cache.warm_everything", HonuaEdition.Community);

        Assert.Equal(GuardrailTier.Blocked, decision.Tier);
        Assert.Equal("unknown-action-blocked", decision.Source);
    }

    [UnitTest]
    public void Resolve_DiscriminatorWithoutCatalog_FailsClosedToBlocked()
    {
        var ladder = CreateLadder(HonuaEdition.Community);

        var decision = ladder.Resolve(OperationClass.AdminConfigChange, "alerts.redrive_dead_letters", HonuaEdition.Community);

        Assert.Equal(GuardrailTier.Blocked, decision.Tier);
        Assert.Equal("unknown-action-blocked", decision.Source);
    }

    [UnitTest]
    public void Resolve_KnownAction_TightensDirectExecuteEditionToActionTier()
    {
        var catalog = new StubActionCatalog { ["alerts.redrive_dead_letters"] = GuardrailTier.RequiresApproval };
        var ladder = CreateLadder(HonuaEdition.Community, catalog: catalog);

        var decision = ladder.Resolve(OperationClass.AdminConfigChange, "alerts.redrive_dead_letters", HonuaEdition.Community);

        Assert.Equal(GuardrailTier.RequiresApproval, decision.Tier);
        Assert.Equal("action-catalog:alerts.redrive_dead_letters", decision.Source);
    }

    [UnitTest]
    public void Resolve_KnownAction_NeverLoosensEditionPolicy()
    {
        // Enterprise resolves AdminConfigChange to RequiresApproval; a DirectExecute
        // action tier must not loosen it.
        var catalog = new StubActionCatalog { ["alerts.resume_channel"] = GuardrailTier.DirectExecute };
        var ladder = CreateLadder(HonuaEdition.Enterprise, catalog: catalog);

        var decision = ladder.Resolve(OperationClass.AdminConfigChange, "alerts.resume_channel", HonuaEdition.Enterprise);

        Assert.Equal(GuardrailTier.RequiresApproval, decision.Tier);
    }

    [UnitTest]
    public void Resolve_DiscriminatorOverload_UsesActiveEditionSnapshot()
    {
        var catalog = new StubActionCatalog { ["db.tune_bounded_admission"] = GuardrailTier.RequiresApproval };
        var ladder = CreateLadder(HonuaEdition.Community, catalog: catalog);

        var decision = ladder.Resolve(OperationClass.AdminConfigChange, "db.tune_bounded_admission");

        Assert.Equal(GuardrailTier.RequiresApproval, decision.Tier);
        Assert.Equal(HonuaEdition.Community, decision.Edition);
    }

    private sealed class StubActionCatalog : Honua.Core.Features.Guardrails.Abstractions.IOpsActionGuardrailCatalog
    {
        private readonly Dictionary<string, GuardrailTier> _tiers = new(StringComparer.Ordinal);

        public GuardrailTier this[string action]
        {
            set => _tiers[action] = value;
        }

        public bool TryGetTier(string action, out GuardrailTier tier)
            => _tiers.TryGetValue(action, out tier);
    }

    private sealed class FixedLicenseEntitlementService(LicenseSnapshot snapshot) : ILicenseEntitlementService
    {
        public LicenseSnapshot GetSnapshot() => snapshot;

        public LicenseEntitlementDecision CheckEntitlement(string entitlementKey) => new(
            entitlementKey,
            snapshot.ActiveEntitlementKeys.Contains(entitlementKey),
            snapshot.Edition,
            snapshot.ValidationState,
            RequiredEdition: null,
            UpgradeMessage: string.Empty);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, eventId, formatter(state, exception)));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
