// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;

namespace Honua.Db.Postgres.Features.FileImport;

// The file became unreadable after some features were already skipped; carries their warning and row issues.
internal sealed class UnreadableSourceAfterSkippedFeaturesException(
    Exception unreadable, string skippedWarning, IReadOnlyList<ImportValidationIssue> skippedIssues)
    : Exception(unreadable.Message, unreadable)
{
    public string SkippedWarning { get; } = skippedWarning;

    public IReadOnlyList<ImportValidationIssue> SkippedIssues { get; } = skippedIssues;
}
