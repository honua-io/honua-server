// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Ai.Protocols.Mcp;

internal enum McpSessionEvictionPolicy
{
    EvictLeastRecentlyUsed,

    RejectNew
}

internal sealed class McpOptions
{
    public const string SectionName = "Mcp";

    // Runtime switch for /mcp and /.well-known/oauth-protected-resource/mcp registration.
    public bool Enabled { get; set; } = true;

    // When true, unauthenticated callers cannot invoke /mcp discovery (initialize, tools/list,
    // server/discover, etc.); they receive HTTP 401. RFC 9728 protected-resource metadata stays
    // public, because a client reads it to learn where to sign in.
    public bool RequireAuthForDiscovery { get; set; }

    // When true, authenticated /mcp callers must present a credential issued for an agent (an API
    // key created with kind "agent", a token carrying an MCP/agent binding or agent role, or a
    // configured OIDC agent audience/client id). A person's own credential is refused with HTTP 403.
    // Anonymous discovery remains governed by RequireAuthForDiscovery.
    public bool RequireAgentCredential { get; set; }

    internal static bool IsEnabled(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration.GetSection(SectionName).GetValue<bool?>(nameof(Enabled)) ?? true;
    }

    // Streaming defaults off because a buffering serverless gateway would hang the SDK's standalone GET stream.
    public bool ServerInitiatedStreamEnabled { get; set; }

    // Defaults off outside Development, because serving an unknown session as session-less drops the view negotiated at initialize; an explicit setting overrides that default.
    public bool StatelessSessionFallback { get; set; }

    internal static bool DefaultStatelessSessionFallback(IHostEnvironment? environment) =>
        environment?.IsDevelopment() == true;

    public McpSessionModeSetting SessionMode { get; set; } = McpSessionModeSetting.Auto;

    // Shared high-entropy secret that keys stateless session ids and MRTR requestState tokens.
    public string? SessionSigningKey { get; set; }

    // Console origin for in-client approval (MRTR URL-mode elicitation). Unset keeps the
    // Console-only approval path; the link opens /inbox?proposalId=... under this URL.
    public string? ApprovalConsoleUrl { get; set; }

    internal static readonly TimeSpan DefaultStatelessSessionLifetime = TimeSpan.FromHours(8);

    public TimeSpan StatelessSessionLifetime { get; set; } = DefaultStatelessSessionLifetime;

    public int MaxSessions { get; set; } = 10_000;

    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    public McpSessionEvictionPolicy SessionEvictionPolicy { get; set; }
        = McpSessionEvictionPolicy.EvictLeastRecentlyUsed;

    public int SessionCapacityRetryAfterSeconds { get; set; } = 5;

    public int MaxAnonymousSessions { get; set; } = 1_000;

    public const int DefaultMaxSessionsPerPrincipal = 32;

    public int MaxSessionsPerPrincipal { get; set; } = DefaultMaxSessionsPerPrincipal;

    public int MaxBatchSize { get; set; } = 50;

    public int MaxAnonymousBatchSize { get; set; } = 5;

    // The 10 MiB default leaves room for the 4 MiB inline dataset after JSON string escaping.
    public long MaxRequestBodyBytes { get; set; } = 10L * 1024 * 1024;
}
