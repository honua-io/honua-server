// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Plugins.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Plugins;

internal sealed class PluginEditPipelineState
{
    public PluginCircuitBreaker AfterHookBreaker { get; } = new();

    public TimeSpan AfterHookTimeout { get; init; } = PluginEditPipeline.DefaultAfterHookTimeout;

    public int UnlicensedLogged;
}

internal sealed partial class PluginEditPipeline : IPluginEditPipeline
{
    internal static readonly TimeSpan DefaultAfterHookTimeout = TimeSpan.FromSeconds(10);
    private const string ValidateExtensionPoint = "validate";
    private const string FieldValidateExtensionPoint = "validate-field";
    private const string BeforeHookExtensionPoint = "before-hook";
    private const string AfterHookExtensionPoint = "after-hook";

    private readonly Lazy<IFeatureValidator[]> _validators;
    private readonly Lazy<IFieldValidator[]> _fieldValidators;
    private readonly Lazy<IEditHook[]> _hooks;
    private readonly bool _hasRegisteredPlugins;
    private readonly ILicenseEntitlementService _licensing;
    private readonly IAuditLog _auditLog;
    private readonly ILogger<PluginEditPipeline> _logger;
    private readonly IOptionsMonitor<PluginOptions>? _optionsMonitor;
    private readonly bool _enabledByConfig;
    private readonly PluginEditPipelineState _state;

    public PluginEditPipeline(
        IEnumerable<IFeatureValidator> validators,
        IEnumerable<IFieldValidator> fieldValidators,
        IEnumerable<IEditHook> hooks,
        ILicenseEntitlementService licensing,
        IAuditLog auditLog,
        IOptions<PluginOptions> options,
        ILogger<PluginEditPipeline> logger,
        PluginEditPipelineState? state = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var orderedValidators = OrderByPluginId(validators);
        var orderedFieldValidators = OrderByPluginId(fieldValidators);
        var orderedHooks = OrderByPluginId(hooks);
        _validators = new Lazy<IFeatureValidator[]>(() => orderedValidators);
        _fieldValidators = new Lazy<IFieldValidator[]>(() => orderedFieldValidators);
        _hooks = new Lazy<IEditHook[]>(() => orderedHooks);
        _hasRegisteredPlugins = orderedValidators.Length > 0 || orderedFieldValidators.Length > 0 || orderedHooks.Length > 0;
        _licensing = licensing ?? throw new ArgumentNullException(nameof(licensing));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _enabledByConfig = options.Value.Enabled;
        _state = state ?? new PluginEditPipelineState();
    }

    internal PluginEditPipeline(IServiceProvider services, int registeredPluginCount)
    {
        ArgumentNullException.ThrowIfNull(services);
        _validators = new Lazy<IFeatureValidator[]>(
            () => OrderByPluginId(services.GetServices<IFeatureValidator>()),
            LazyThreadSafetyMode.ExecutionAndPublication);
        _fieldValidators = new Lazy<IFieldValidator[]>(
            () => OrderByPluginId(services.GetServices<IFieldValidator>()),
            LazyThreadSafetyMode.ExecutionAndPublication);
        _hooks = new Lazy<IEditHook[]>(
            () => OrderByPluginId(services.GetServices<IEditHook>()),
            LazyThreadSafetyMode.ExecutionAndPublication);
        _hasRegisteredPlugins = registeredPluginCount > 0;
        _licensing = services.GetRequiredService<ILicenseEntitlementService>();
        _auditLog = services.GetRequiredService<IAuditLog>();
        _logger = services.GetRequiredService<ILogger<PluginEditPipeline>>();
        _optionsMonitor = services.GetService<IOptionsMonitor<PluginOptions>>();
        _enabledByConfig = _optionsMonitor?.CurrentValue.Enabled
            ?? services.GetService<IOptions<PluginOptions>>()?.Value.Enabled
            ?? true;
        _state = services.GetService<PluginEditPipelineState>() ?? new PluginEditPipelineState();
    }

    public bool HasPlugins => IsEnabledByConfig() && _hasRegisteredPlugins;

    private bool IsEnabledByConfig() => _optionsMonitor?.CurrentValue.Enabled ?? _enabledByConfig;

    public async ValueTask<PluginEditOutcome> ValidateAndRunBeforeHooksAsync(
        EditHookContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!HasPlugins || !IsEntitled())
        {
            return PluginEditOutcome.Allowed;
        }

        var validators = _validators.Value;
        var fieldValidators = _fieldValidators.Value;
        var hooks = _hooks.Value;
        var rejections = ImmutableArray.CreateBuilder<PluginEditRejection>();

        // Per-feature validators run over incoming features (creates/updates). Deletes carry no
        // inbound attributes for field-level rules, so validators do not see them.
        foreach (var item in context.Features)
        {
            if (item.Kind == EditKind.Delete || (validators.Length == 0 && fieldValidators.Length == 0))
            {
                continue;
            }

            var validationContext = new PluginValidationContext(
                context.ServiceId,
                context.LayerId,
                context.ResourceName,
                item.Kind,
                item.ObjectId,
                context.Actor);

            var rejected = false;
            foreach (var validator in validators)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var measure = PluginMetrics.Measure(PluginIdOf(validator), ValidateExtensionPoint);
                PluginValidationResult result;
                try
                {
                    result = await validator.ValidateAsync(item.Feature, validationContext, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    measure.MarkFailed();
                    throw;
                }

                if (!result.IsValid)
                {
                    rejections.Add(new PluginEditRejection(
                        item.Kind, item.RequestIndex, item.ObjectId, result.ErrorCode, result.ErrorMessage!));
                    await AuditRejectionAsync(context, item.ObjectId, result.ErrorMessage!, cancellationToken)
                        .ConfigureAwait(false);
                    rejected = true;
                    break; // short-circuit remaining validators for this feature
                }
            }

            // Field-level validators run after feature-level rules pass. Each only fires for the
            // attribute it governs; the first field rejection short-circuits the rest for this feature.
            if (!rejected)
            {
                foreach (var fieldValidator in fieldValidators)
                {
                    if (!TryGetAttribute(item.Feature, fieldValidator.FieldName, out var value))
                    {
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    using var measure = PluginMetrics.Measure(PluginIdOf(fieldValidator), FieldValidateExtensionPoint);
                    PluginValidationResult result;
                    try
                    {
                        result = await fieldValidator
                            .ValidateFieldAsync(value, item.Feature, validationContext, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        measure.MarkFailed();
                        throw;
                    }

                    if (!result.IsValid)
                    {
                        rejections.Add(new PluginEditRejection(
                            item.Kind, item.RequestIndex, item.ObjectId, result.ErrorCode, result.ErrorMessage!));
                        await AuditRejectionAsync(context, item.ObjectId, result.ErrorMessage!, cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    }
                }
            }
        }

        // Batch-level before hooks. A rejection here supersedes per-feature results and rejects
        // every feature in the batch.
        foreach (var hook in hooks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EditHookResult hookResult;
            using (var measure = PluginMetrics.Measure(PluginIdOf(hook), BeforeHookExtensionPoint))
            {
                try
                {
                    hookResult = await hook.OnBeforeEditAsync(context, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    measure.MarkFailed();
                    throw;
                }
            }

            if (hookResult.IsRejected)
            {
                await AuditRejectionAsync(context, objectId: null, hookResult.Reason!, cancellationToken)
                    .ConfigureAwait(false);
                var batch = ImmutableArray.CreateBuilder<PluginEditRejection>(context.Features.Length);
                foreach (var item in context.Features)
                {
                    batch.Add(new PluginEditRejection(
                        item.Kind, item.RequestIndex, item.ObjectId, hookResult.ErrorCode, hookResult.Reason!));
                }

                return new PluginEditOutcome(batch.ToImmutable(), BatchRejected: true);
            }
        }

        return rejections.Count == 0
            ? PluginEditOutcome.Allowed
            : new PluginEditOutcome(rejections.ToImmutable(), BatchRejected: false);
    }

    public async ValueTask RunAfterHooksAsync(EditHookContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!HasPlugins || !IsEntitled())
        {
            return;
        }

        foreach (var hook in _hooks.Value)
        {
            await InvokeAfterHookAsync(hook, context, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task InvokeAfterHookAsync(
        IEditHook hook,
        EditHookContext context,
        CancellationToken hostCancellation)
    {
        var pluginId = PluginIdOf(hook);
        if (!_state.AfterHookBreaker.IsAllowed(pluginId))
        {
            return;
        }

        using var measure = PluginMetrics.Measure(pluginId, AfterHookExtensionPoint);
        using var hookTimeout = CreateAfterHookTimeoutSource(hostCancellation);
        try
        {
            await hook.OnAfterEditAsync(context, hookTimeout.Token).ConfigureAwait(false);
            if (_state.AfterHookBreaker.RecordSuccess(pluginId))
            {
                Log.AfterHookRecovered(_logger, pluginId);
                await PluginExecutionAudit
                    .RecordRecoveredAsync(_auditLog, pluginId, AfterHookExtensionPoint, hostCancellation)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (hostCancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            measure.MarkFailed();
            await HandleAfterHookFailureAsync(
                new AfterHookFailure(pluginId, context, ex), hostCancellation).ConfigureAwait(false);
        }
    }

    private CancellationTokenSource CreateAfterHookTimeoutSource(CancellationToken hostCancellation)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(hostCancellation);
        if (_state.AfterHookTimeout > TimeSpan.Zero && _state.AfterHookTimeout != Timeout.InfiniteTimeSpan)
        {
            source.CancelAfter(_state.AfterHookTimeout);
        }

        return source;
    }

    private async Task HandleAfterHookFailureAsync(AfterHookFailure failure, CancellationToken hostCancellation)
    {
        Log.AfterHookFailed(_logger, failure.PluginId, failure.Context.ServiceId, failure.Context.LayerId, failure.Exception);
        if (_state.AfterHookBreaker.RecordFailure(failure.PluginId))
        {
            Log.AfterHookAutoDisabled(_logger, failure.PluginId);
            await PluginExecutionAudit
                .RecordAutoDisabledAsync(_auditLog, failure.PluginId, AfterHookExtensionPoint, hostCancellation)
                .ConfigureAwait(false);
        }
    }

    private readonly record struct AfterHookFailure(string PluginId, EditHookContext Context, Exception Exception);

    private bool IsEntitled()
    {
        if (_licensing.CheckEntitlement(FeatureCatalog.PluginSdkKey).IsActive)
        {
            return true;
        }

        if (Interlocked.Exchange(ref _state.UnlicensedLogged, 1) == 0)
        {
            var count = (_validators.IsValueCreated ? _validators.Value.Length : 0)
                + (_fieldValidators.IsValueCreated ? _fieldValidators.Value.Length : 0)
                + (_hooks.IsValueCreated ? _hooks.Value.Length : 0);
            Log.PluginsUnlicensed(_logger, count > 0 ? count : 1);
        }

        return false;
    }

    private async Task AuditRejectionAsync(
        EditHookContext context,
        long? objectId,
        string reason,
        CancellationToken cancellationToken)
    {
        var actor = context.Actor;
        var auditEvent = new AuditEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.Authorization,
            Actor = string.IsNullOrWhiteSpace(actor) ? AuditEvent.AnonymousActor : actor,
            ActorType = string.IsNullOrWhiteSpace(actor) ? AuditActorType.Anonymous : AuditActorType.UserId,
            ResourceType = "layer",
            ResourceId = objectId?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ?? context.LayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Action = "plugin.edit.reject",
            Outcome = AuditOutcome.Denied,
            CorrelationId = string.IsNullOrWhiteSpace(context.CorrelationId) ? "-" : context.CorrelationId,
            Details = reason,
        };

        await _auditLog.RecordAsync(auditEvent, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryGetAttribute(
        Honua.Core.Features.FeatureStore.Domain.Feature feature,
        string fieldName,
        out object? value)
    {
        if (feature.Attributes.TryGetValue(fieldName, out value))
        {
            return true;
        }

        // Fall back to a case-insensitive scan to honor the case-insensitive field-name contract
        // even when the attribute bag is keyed ordinally.
        foreach (var pair in feature.Attributes.Where(
            p => string.Equals(p.Key, fieldName, StringComparison.OrdinalIgnoreCase)))
        {
            value = pair.Value;
            return true;
        }

        value = null;
        return false;
    }

    private static T[] OrderByPluginId<T>(IEnumerable<T> instances)
        where T : class
        => [.. instances.OrderBy(PluginIdOf, StringComparer.Ordinal)];

    private static string PluginIdOf(object instance)
    {
        var type = instance.GetType();
        return type.GetCustomAttribute<PluginAttribute>()?.Id ?? type.FullName ?? type.Name;
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 9300, Level = LogLevel.Warning,
            Message = "Plugin SDK is not licensed (Enterprise required); {PluginCount} registered plugin extension point(s) are inactive.")]
        public static partial void PluginsUnlicensed(ILogger logger, int pluginCount);

        [LoggerMessage(EventId = 9301, Level = LogLevel.Error,
            Message = "Plugin after-edit hook '{PluginId}' failed for service {ServiceId} layer {LayerId}; edit already committed.")]
        public static partial void AfterHookFailed(ILogger logger, string pluginId, string serviceId, int layerId, Exception exception);

        [LoggerMessage(EventId = 9302, Level = LogLevel.Warning,
            Message = "Plugin after-edit hook '{PluginId}' auto-disabled after repeated failures; it will be retried after a cooldown.")]
        public static partial void AfterHookAutoDisabled(ILogger logger, string pluginId);

        [LoggerMessage(EventId = 9303, Level = LogLevel.Information,
            Message = "Plugin after-edit hook '{PluginId}' recovered and was re-enabled.")]
        public static partial void AfterHookRecovered(ILogger logger, string pluginId);
    }
}
