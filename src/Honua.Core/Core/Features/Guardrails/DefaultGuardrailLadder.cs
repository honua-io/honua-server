// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Core.Features.Guardrails;

public sealed record GuardrailLadderServices(
    IOpsActionGuardrailCatalog? ActionCatalog = null,
    ILogger<DefaultGuardrailLadder>? Logger = null);

public sealed partial class DefaultGuardrailLadder : IGuardrailLadder
{
    public const string DefaultPolicySource = "default-policy";
    public const string InvalidOverrideSource = "invalid-override-fail-closed";

    private readonly ILicenseEntitlementService _entitlements;
    private readonly GuardrailLadderOptions _options;
    private readonly IOpsActionGuardrailCatalog? _actionCatalog;
    private readonly ILogger<DefaultGuardrailLadder>? _logger;

    public DefaultGuardrailLadder(
        ILicenseEntitlementService entitlements,
        IOptions<GuardrailLadderOptions> options,
        IOpsActionGuardrailCatalog? actionCatalog = null)
        : this(entitlements, options, new GuardrailLadderServices(actionCatalog))
    {
    }

    public DefaultGuardrailLadder(
        ILicenseEntitlementService entitlements,
        IOptions<GuardrailLadderOptions> options,
        GuardrailLadderServices services)
    {
        ArgumentNullException.ThrowIfNull(entitlements);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        _entitlements = entitlements;
        _options = options.Value;
        _actionCatalog = services.ActionCatalog;
        _logger = services.Logger;
    }

    public GuardrailDecision Resolve(OperationClass operationClass)
        => Resolve(operationClass, _entitlements.GetSnapshot().Edition);

    public GuardrailDecision Resolve(OperationClass operationClass, string? actionDiscriminator)
        => Resolve(operationClass, actionDiscriminator, _entitlements.GetSnapshot().Edition);

    public GuardrailDecision Resolve(OperationClass operationClass, string? actionDiscriminator, HonuaEdition edition)
    {
        // No discriminator: fall back to operation-class-only resolution.
        if (string.IsNullOrWhiteSpace(actionDiscriminator))
        {
            return Resolve(operationClass, edition);
        }

        // Platform-declared actions resolve without the ops-action catalog, so a host that
        // registers no catalog still routes them through their declared floor.
        if (BuiltInGuardrailActions.TryGetTier(actionDiscriminator, out var builtInTier))
        {
            return ApplyActionFloor(operationClass, edition, builtInTier, $"built-in-action:{actionDiscriminator}");
        }

        // Discriminated resolution: an action the catalog does not recognize (or when
        // no catalog is registered) fails closed to Blocked, so a malformed or unknown
        // action can never slip through as direct-execute.
        if (_actionCatalog is null ||
            !_actionCatalog.TryGetTier(actionDiscriminator, out var actionTier) ||
            !Enum.IsDefined(actionTier))
        {
            return new GuardrailDecision(GuardrailTier.Blocked, operationClass, edition, "unknown-action-blocked");
        }

        return ApplyActionFloor(operationClass, edition, actionTier, $"action-catalog:{actionDiscriminator}");
    }

    // A per-action tier can only tighten the edition policy.
    private GuardrailDecision ApplyActionFloor(
        OperationClass operationClass,
        HonuaEdition edition,
        GuardrailTier actionTier,
        string source)
    {
        var baseline = Resolve(operationClass, edition);
        var effective = (GuardrailTier)Math.Max((int)actionTier, (int)baseline.Tier);
        return new GuardrailDecision(effective, operationClass, edition, source);
    }

    public GuardrailDecision Resolve(OperationClass operationClass, HonuaEdition edition)
    {
        // Unknown/undeclared operation classes fail closed (or open in dev).
        if (!Enum.IsDefined(operationClass))
        {
            return _options.FailClosed
                ? new GuardrailDecision(GuardrailTier.RequiresApproval, operationClass, edition, "fail-closed-unknown-class")
                : new GuardrailDecision(GuardrailTier.DirectExecute, operationClass, edition, "dev-open-unknown-class");
        }

        if (ResolveOverride(operationClass, edition) is { } overridden)
        {
            return overridden;
        }

        return new GuardrailDecision(ResolveDefaultTier(edition), operationClass, edition, DefaultPolicySource);
    }

    internal static GuardrailTier? ParseGuardrailTier(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return Enum.TryParse<GuardrailTier>(raw.Trim(), ignoreCase: true, out var tier) && Enum.IsDefined(tier)
            ? tier
            : null;
    }

    private static GuardrailTier ResolveDefaultTier(HonuaEdition edition) => edition switch
    {
        // Enterprise routes in-scope mutating classes through approval.
        HonuaEdition.Enterprise => GuardrailTier.RequiresApproval,

        // Community/Pro execute directly (subject to RBAC + entitlement).
        HonuaEdition.Community or HonuaEdition.Pro => GuardrailTier.DirectExecute,

        // Defensive default: any future/unknown edition fails closed to approval.
        _ => GuardrailTier.RequiresApproval,
    };

    private GuardrailDecision? ResolveOverride(OperationClass operationClass, HonuaEdition edition)
    {
        if (_options.Overrides.Count == 0 ||
            !_options.Overrides.TryGetValue(operationClass.ToString(), out var raw))
        {
            return null;
        }

        if (ParseGuardrailTier(raw) is { } tier)
        {
            return new GuardrailDecision(tier, operationClass, edition, "operator-override");
        }

        if (_logger is not null)
        {
            LogInvalidOverride(_logger, operationClass, raw ?? string.Empty);
        }

        return new GuardrailDecision(GuardrailTier.RequiresApproval, operationClass, edition, InvalidOverrideSource);
    }

    [LoggerMessage(
        EventId = 8872,
        Level = LogLevel.Warning,
        Message = "Invalid guardrail override tier '{RawTier}' configured for operation class {OperationClass}; failing closed to RequiresApproval.")]
    private static partial void LogInvalidOverride(ILogger logger, OperationClass operationClass, string rawTier);
}

public sealed class GuardrailLadderOptionsValidator : IValidateOptions<GuardrailLadderOptions>
{
    public ValidateOptionsResult Validate(string? name, GuardrailLadderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Overrides.Count == 0)
        {
            return ValidateOptionsResult.Success;
        }

        var failures = new List<string>();
        foreach (var (key, value) in options.Overrides)
        {
            ValidateOverrideEntry(key, value, failures);
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateOverrideEntry(string key, string? value, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(key) ||
            !Enum.TryParse<OperationClass>(key.Trim(), ignoreCase: true, out var operationClass) ||
            !Enum.IsDefined(operationClass))
        {
            failures.Add($"Guardrails:Overrides key '{key}' is not a valid OperationClass.");
        }

        if (DefaultGuardrailLadder.ParseGuardrailTier(value) is null)
        {
            failures.Add($"Guardrails:Overrides:{key} value '{value}' is not a valid GuardrailTier.");
        }
    }
}
