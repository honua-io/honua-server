// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.Edit;

// The HTTP status that reports a row the writer did not apply. Writers return fixed, client-safe
// messages and codes, so the status is read from them; anything unrecognised is a server failure.
public static class EditOperationFailureStatus
{
    public const string RolledBackMessage = "Operation rolled back.";
    public const string ConflictMessage = "The operation conflicted with existing data.";
    public const string InvalidDataMessage = "Invalid feature data.";
    public const string GeometryRequiredMessage = "Geometry is required for create operation on a spatial layer";
    public const string GeometryRequiredForUpdateMessage = "Geometry is required for update operation on a spatial layer";

    private const int FailedDependencyStatus = 424;
    private const int ServerErrorStatus = 500;

    public static int Of(EditOperationResult result)
    {
        if (string.Equals(result.ErrorMessage, RolledBackMessage, StringComparison.Ordinal))
        {
            return FailedDependencyStatus;
        }

        // A rule or plugin refused the row; its wording must not be read as another status.
        if (result.ErrorCode == FeatureEditGate.RejectedErrorCode)
        {
            return FeatureEditGate.RejectedErrorCode;
        }

        if (result.IsPreconditionFailure || result.ErrorCode == EditOperationResult.PreconditionFailedErrorCode)
        {
            return EditOperationResult.PreconditionFailedErrorCode;
        }

        if (result.ErrorCode == EditOperationResult.ConcurrentChangeErrorCode)
        {
            return EditOperationResult.ConcurrentChangeErrorCode;
        }

        return ClassifyMessage(result.ErrorMessage) ?? ClassifyCode(result.ErrorCode);
    }

    public static bool IsServerFailure(int status) => status >= ServerErrorStatus;

    private static int? ClassifyMessage(string? message)
    {
        if (!string.IsNullOrWhiteSpace(message) && message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return 404;
        }

        return message switch
        {
            ConflictMessage => 409,
            InvalidDataMessage or GeometryRequiredMessage or GeometryRequiredForUpdateMessage => 400,
            _ => null,
        };
    }

    private static int ClassifyCode(int errorCode) => errorCode switch
    {
        EditOperationResult.NotPermittedErrorCode => EditOperationResult.NotPermittedErrorCode,
        EditOperationResult.ConcurrentChangeErrorCode => EditOperationResult.ConcurrentChangeErrorCode,
        EditOperationResult.PreconditionFailedErrorCode => EditOperationResult.PreconditionFailedErrorCode,
        >= ServerErrorStatus => ServerErrorStatus,
        _ => 400,
    };
}
