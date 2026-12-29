// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Core.Features.Infrastructure.Logging;

namespace Honua.Core.Features.Import.Domain;

// What a background import job shows when it fails. A failure the importer marked with a code whose
// message is known to be safe keeps that message; an unexpected exception shows only its type.
public sealed record BackgroundImportFailure(string? Code, string Message)
{
    public const string GenericMessage = "Import failed.";
    private const string UnexpectedOutcome = "Import failed";

    private static readonly FrozenSet<string> CodesWithSafeMessages = FrozenSet.Create(
        StringComparer.Ordinal,
        ImportFailureCodes.ServerFault,
        ImportFailureCodes.TargetIdsExhausted,
        ImportFailureCodes.SourceUnreadable,
        ImportFailureCodes.ReplaceNotApplied,
        ImportFailureCodes.TargetHasDependencies,
        ImportFailureCodes.PublishedLayerNotRefreshed,
        ImportValidationErrorCodes.DuplicateKey,
        ImportValidationErrorCodes.TargetExists,
        ImportValidationErrorCodes.TargetPublishedElsewhere,
        ImportValidationErrorCodes.EmptyDataset,
        ImportValidationErrorCodes.InvalidGeoJson,
        ImportValidationErrorCodes.TargetSchemaNotOperational,
        ImportValidationErrorCodes.SourceSridRequired,
        ImportValidationErrorCodes.SourceSridUnsupported,
        ImportValidationErrorCodes.TargetSridUnsupported,
        ImportValidationErrorCodes.ProjectionUnsupported,
        ImportValidationErrorCodes.SourceSridHeterogeneous,
        ImportValidationErrorCodes.CsvOptionsInvalid,
        ImportValidationErrorCodes.GeometryTooLarge,
        ImportValidationErrorCodes.FeatureLimitExceeded,
        ImportValidationErrorCodes.AllRowsFailed,
        ImportValidationErrorCodes.SourceFileInvalid);

    public static BackgroundImportFailure From(ImportResult result) => result.ErrorCode switch
    {
        ImportTableOwnershipException.Code => new(result.ErrorCode, ImportTableOwnershipException.CreateSafeMessage(result.TableName)),
        { } code when CodesWithSafeMessages.Contains(code) && !string.IsNullOrWhiteSpace(result.ErrorMessage) => new(code, result.ErrorMessage),
        _ => new(result.ErrorCode, GenericMessage),
    };

    public static BackgroundImportFailure From(Exception exception) => exception switch
    {
        ImportTargetSchemaRefusedException => new(ImportValidationErrorCodes.TargetSchemaNotOperational, ImportTargetSchemaPolicy.NotOperationalSchemaMessage),
        ImportObjectStoreException storeFailure => new(storeFailure.Code, storeFailure.Message),
        _ => new(null, FailureText.Unexpected(UnexpectedOutcome, exception)),
    };
}
