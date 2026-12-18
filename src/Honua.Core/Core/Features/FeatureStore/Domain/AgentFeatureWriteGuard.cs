// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;

namespace Honua.Core.Features.FeatureStore.Domain;

// Raised when an unapproved agent attempts to mutate feature data directly.
public sealed class AgentFeatureWriteApprovalRequiredException : ResourceAccessDeniedException
{
    public const string DefaultMessage =
        "Agent feature-data edits require human approval. Submit changes through an approved workflow instead of mutating feature data directly.";

    public override string Message => DefaultMessage;
}

// Explicit write-access state stored in the ambient feature-write guard scope.
public enum AgentFeatureWriteAccess
{
    Allowed = 0,
    Blocked = 1,
}

// Ambient write guard preventing unapproved agent requests from mutating feature data.
// Stores only a primitive enum state so ambient scopes never capture or retain an HTTP context.
public static class AgentFeatureWriteGuard
{
    private static readonly AsyncLocal<GuardState?> CurrentState = new();

    public static bool IsBlocked => CurrentState.Value?.Access == AgentFeatureWriteAccess.Blocked;

    public static void EnsureAllowed()
    {
        if (IsBlocked)
        {
            throw new AgentFeatureWriteApprovalRequiredException();
        }
    }

    public static IDisposable BeginBlocked() => Begin(AgentFeatureWriteAccess.Blocked);

    public static IDisposable BeginAllowed() => Begin(AgentFeatureWriteAccess.Allowed);

    public static IDisposable Begin(AgentFeatureWriteAccess access)
    {
        var previous = CurrentState.Value;
        CurrentState.Value = new GuardState(access);
        return new Releaser(previous);
    }

    public static void Update(AgentFeatureWriteAccess access)
    {
        if (CurrentState.Value is { } state)
        {
            state.Access = access;
        }
    }

    private sealed class GuardState(AgentFeatureWriteAccess initialAccess)
    {
        private volatile int _access = (int)initialAccess;

        public AgentFeatureWriteAccess Access
        {
            get => (AgentFeatureWriteAccess)_access;
            set => _access = (int)value;
        }
    }

    private sealed class Releaser(GuardState? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            CurrentState.Value = previous;
            _disposed = true;
        }
    }
}
