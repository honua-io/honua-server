// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Server.Hosting.KeyRingReset;

internal sealed record KeyRingResetOutcome(string Code, int ExitCode)
{
    internal static readonly KeyRingResetOutcome Completed = new("completed", 0);

    internal static readonly KeyRingResetOutcome CompletedWithoutAudit = new("completed_without_audit", 1);

    internal static readonly KeyRingResetOutcome Failed = new("failed", 1);

    internal static readonly KeyRingResetOutcome Refused = new("refused", 2);

    internal static readonly KeyRingResetOutcome Cancelled = new("cancelled", 130);
}

internal sealed class KeyRingResetSummary
{
    internal const string SummaryFormat = "honua.key-ring-reset/v1";

    internal static readonly string[] DefaultReentryChecklist =
    [
        "Re-configure OIDC / external sign-in providers (configuration_documents: oidc-provider).",
        "Re-save rate-limit and agent-authority policies (configuration_documents).",
        "Add the lost revocations to client-certificate trust profiles, disable again the mappings that were disabled, and enable the profiles; they come back from configuration as disabled (configuration_documents: client-certificate-trust).",
        "Re-apply principal and API-key revocations since the last backup from independent audit records (security_tokens).",
        "Require users to sign in again; active sessions, pending sign-ins, OAuth grants, and temporary download handles were cleared (security_tokens).",
        "Re-issue any one-time operation credentials (operation_secrets).",
        "Reconcile and re-submit queued or in-flight execution jobs (execution_jobs).",
        "Re-save workflow definitions and re-submit workflow runs that carried sealed security contexts (workflow_definitions, workflow_runs).",
        "Re-submit and re-approve pending operation proposals and recorded human approvals (operation_proposals).",
        "Saved connection credentials use a separate managed wrapping key and were not modified."
    ];

    public string Format { get; init; } = SummaryFormat;

    [JsonIgnore]
    public KeyRingResetOutcome Outcome { get; private set; } = KeyRingResetOutcome.Failed;

    public string Status => Outcome.Code;

    public int ExitCode => Outcome.ExitCode;

    public string MetadataSchema { get; init; } = "honua";

    public string Actor { get; set; } = KeyRingResetMode.DefaultActor;

    public string? AuditId { get; set; }

    public string? Message { get; private set; }

    public Dictionary<string, long> DiscardedRows { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<string> ReentryChecklist { get; private set; } = [];

    public void Finish(KeyRingResetOutcome outcome, string? message)
    {
        Outcome = outcome;
        Message = message;
        ReentryChecklist = outcome == KeyRingResetOutcome.Completed || outcome == KeyRingResetOutcome.CompletedWithoutAudit
            ? DefaultReentryChecklist
            : [];
    }

    public string ToJson()
        => JsonSerializer.Serialize(this, KeyRingResetJsonContext.Default.KeyRingResetSummary);
}

internal sealed record KeyRingResetAuditDetails
{
    public required string MetadataSchema { get; init; }

    public string? Reason { get; init; }

    public required Dictionary<string, long> DiscardedRows { get; init; }
}

[JsonSerializable(typeof(KeyRingResetSummary))]
[JsonSerializable(typeof(KeyRingResetAuditDetails))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class KeyRingResetJsonContext : JsonSerializerContext
{
}
