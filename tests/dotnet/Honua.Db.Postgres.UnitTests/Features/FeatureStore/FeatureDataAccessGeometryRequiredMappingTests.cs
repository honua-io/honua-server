// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Edit;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureDataAccessGeometryRequiredMappingTests
{
    private static PostgresException NotNullViolation(string columnName) =>
        new(
            messageText: $"null value in column \"{columnName}\" violates not-null constraint",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: PostgresErrorCodes.NotNullViolation,
            detail: null,
            hint: null,
            position: 0,
            internalPosition: 0,
            internalQuery: null,
            where: null,
            schemaName: null,
            tableName: "features",
            columnName: columnName,
            dataTypeName: null,
            constraintName: null,
            file: null,
            line: null,
            routine: null);

    [Theory]
    [InlineData("geometry")]
    [InlineData("GEOMETRY")]
    [InlineData("geom")]
    [InlineData("shape")]
    [InlineData("the_geom")]
    public void IsGeometryColumn_RecognizesCommonGeometryColumnNames(string columnName)
    {
        FeatureDataAccess.IsGeometryColumn(columnName).Should().BeTrue();
    }

    [Theory]
    [InlineData("name")]
    [InlineData("attributes")]
    [InlineData("layer_id")]
    [InlineData("")]
    [InlineData(null)]
    public void IsGeometryColumn_RejectsNonGeometryColumns(string? columnName)
    {
        FeatureDataAccess.IsGeometryColumn(columnName).Should().BeFalse();
    }

    [Fact]
    public void IsGeometryNotNullViolation_GeometryColumnNotNull_MapsToClean400()
    {
        // Non-nullable geometry column + null geometry create -> the database raises a
        // NOT NULL violation on the geometry column, which we surface as a clean 400.
        FeatureDataAccess.IsGeometryNotNullViolation(NotNullViolation("geometry")).Should().BeTrue();
    }

    [Fact]
    public void IsGeometryNotNullViolation_NonGeometryColumnNotNull_IsNotMapped()
    {
        // A NOT NULL violation on some other required column is unrelated to geometry and
        // must not be reported as a missing-geometry error.
        FeatureDataAccess.IsGeometryNotNullViolation(NotNullViolation("name")).Should().BeFalse();
    }

    [Fact]
    public void IsGeometryNotNullViolation_UniqueViolationOnGeometry_IsNotMapped()
    {
        var unique = new PostgresException(
            messageText: "duplicate key value violates unique constraint",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: PostgresErrorCodes.UniqueViolation,
            detail: null,
            hint: null,
            position: 0,
            internalPosition: 0,
            internalQuery: null,
            where: null,
            schemaName: null,
            tableName: "features",
            columnName: "geometry",
            dataTypeName: null,
            constraintName: null,
            file: null,
            line: null,
            routine: null);

        FeatureDataAccess.IsGeometryNotNullViolation(unique).Should().BeFalse();
    }

    [Fact]
    public void GetSafeEditOperationError_GeometryRequired_SurfacesActionableMessage()
    {
        var mapped = new GeometryRequiredForCreateException(NotNullViolation("geometry"));

        FeatureDataAccess.GetSafeEditOperationError(mapped, "Create")
            .Should().Be("Geometry is required for create operation on a spatial layer");
    }

    [Fact]
    public void GetSafeEditOperationError_GeometryRequiredForUpdate_SurfacesActionableMessageAnd400()
    {
        var mapped = new GeometryRequiredForUpdateException(NotNullViolation("geometry"));

        FeatureDataAccess.GetSafeEditOperationError(mapped, "Update")
            .Should().Be(EditOperationFailureStatus.GeometryRequiredForUpdateMessage);

        var result = FeatureDataAccess.CreateFailedOperationResult(mapped, "Update", objectId: 42);
        result.IsSuccess.Should().BeFalse();
        result.ObjectId.Should().Be(42);
        result.IsCommitOutcomeUnknown.Should().BeFalse();
        result.ErrorMessage.Should().Be(EditOperationFailureStatus.GeometryRequiredForUpdateMessage);
        EditOperationFailureStatus.Of(result).Should().Be(400);
    }

    [Fact]
    public void GetSafeEditOperationError_InvalidOperation_SurfacesFixedSentence()
    {
        FeatureDataAccess.GetSafeEditOperationError(
                new InvalidOperationException("Failed to create feature: no result returned"),
                "Create")
            .Should().Be("Failed to create feature: no result returned");
    }

    [Fact]
    public void GetSafeEditOperationError_InvalidOperationWithInternals_StaysGeneric()
    {
        FeatureDataAccess.GetSafeEditOperationError(
                new InvalidOperationException("failed at System.InvalidOperationException"),
                "Create")
            .Should().Be("Invalid feature data.");
    }

    [Fact]
    public void GetSafeEditOperationError_OtherProviderError_StaysGeneric()
    {
        // A generic NOT NULL violation on an unrelated column is not mapped to the
        // geometry message; it stays a safe generic error (no provider internals leak).
        FeatureDataAccess.GetSafeEditOperationError(NotNullViolation("name"), "Create")
            .Should().Be("Create failed.");
    }

    [Fact]
    public void CreateFailedOperationResult_ServerRejectedStatement_IsKnownNotCommitted()
    {
        var result = FeatureDataAccess.CreateFailedOperationResult(
            NotNullViolation("name"),
            "Create");

        result.IsSuccess.Should().BeFalse();
        result.IsCommitOutcomeUnknown.Should().BeFalse();
    }

    [Fact]
    public void CreateFailedOperationResult_LocalValidationFailure_IsKnownNotCommitted()
    {
        var result = FeatureDataAccess.CreateFailedOperationResult(
            new ValidationException("invalid"),
            "Update",
            objectId: 42);

        result.IsSuccess.Should().BeFalse();
        result.ObjectId.Should().Be(42);
        result.IsCommitOutcomeUnknown.Should().BeFalse();
    }

    [Fact]
    public void CreateFailedOperationResult_TransportFailure_RemainsUnknown()
    {
        var result = FeatureDataAccess.CreateFailedOperationResult(
            new TimeoutException("acknowledgement lost"),
            "Delete",
            objectId: 42);

        result.IsSuccess.Should().BeFalse();
        result.ObjectId.Should().Be(42);
        result.IsCommitOutcomeUnknown.Should().BeTrue();
    }

    [Theory]
    [InlineData("08006", "ERROR")]
    [InlineData("57P01", "ERROR")]
    [InlineData("40003", "ERROR")]
    [InlineData("23502", "FATAL")]
    [InlineData("23502", "PANIC")]
    public void CreateFailedOperationResult_UnknownOutcomePostgresException_RemainsUnknown(
        string sqlState,
        string severity)
    {
        var exception = new PostgresException(
            messageText: "simulated server/connection failure",
            severity: severity,
            invariantSeverity: severity,
            sqlState: sqlState,
            detail: null,
            hint: null,
            position: 0,
            internalPosition: 0,
            internalQuery: null,
            where: null,
            schemaName: null,
            tableName: null,
            columnName: null,
            dataTypeName: null,
            constraintName: null,
            file: null,
            line: null,
            routine: null);

        var result = FeatureDataAccess.CreateFailedOperationResult(exception, "Update", objectId: 42);

        result.IsSuccess.Should().BeFalse();
        result.ObjectId.Should().Be(42);
        result.IsCommitOutcomeUnknown.Should().BeTrue();
    }
}
