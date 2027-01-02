// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Configuration;

public class LimitsOptionsValidatorTests
{
    private readonly LimitsOptionsValidator _validator = new();

    [UnitTest]
    public void Validate_ValidConfiguration_ReturnsSuccess()
    {
        // Arrange
        var options = new LimitsOptions
        {
            Query = new QueryLimits
            {
                MaxRecordCount = 2000,
                DefaultRecordCount = 1000,
                MaxOffset = 100000,
                MaxBboxAreaSqKm = 500,
                QueryTimeout = TimeSpan.FromSeconds(30)
            },
            Geometry = new GeometryLimits
            {
                MaxVerticesPerGeometry = 50000,
                MaxGeometrySize = 5242880, // 5MB
                MaxCoordinatePrecision = 8,
                SimplifyTolerance = null
            },
            Edits = new EditLimits
            {
                MaxFeaturesPerEdit = 500,
                MaxEditsPerTransaction = 2500,
                MaxPayloadSize = 26214400 // 25MB
            },
            Attachments = new AttachmentLimits
            {
                MaxAttachmentSize = 5242880, // 5MB
                MaxAttachmentsPerFeature = 5,
                MaxTotalAttachmentSize = 52428800, // 50MB
                AllowedMimeTypes = "image/*,application/pdf"
            },
            Tiles = new TileLimits
            {
                MaxTileZoom = 18,
                MinTileZoom = 0,
                MaxFeaturesPerTile = 50000,
                TileTimeout = TimeSpan.FromSeconds(5),
                MaxTileSize = 256000
            },
            Connections = new ConnectionLimits
            {
                MaxConcurrentQueries = 50,
                MaxConnectionPoolSize = 50,
                RequestTimeout = TimeSpan.FromSeconds(60)
            }
        };

        // Act
        var result = _validator.Validate(null, options);

        // Assert
        Assert.True(result.Succeeded);
        Assert.Empty(result.Failures ?? Array.Empty<string>());
    }

    [UnitTest]
    public void Validate_GeoParquetArtifactBounds_RejectsOutOfRangeValues()
    {
        foreach (var rowsPerRowGroup in new int?[] { 0, GeoParquetLimits.SpecMaxRowsPerRowGroup + 1 })
        {
            var options = new LimitsOptions
            {
                GeoParquet = new GeoParquetLimits { RowsPerRowGroup = rowsPerRowGroup }
            };
            var result = _validator.Validate(null, options);
            Assert.False(result.Succeeded);
        }

        var overSize = new LimitsOptions
        {
            GeoParquet = new GeoParquetLimits { MaxArtifactBytes = (long)Array.MaxLength + 1 }
        };
        Assert.False(_validator.Validate(null, overSize).Succeeded);
    }

    [UnitTest]
    public void ForArtifact_ClampsAnUnsetCapToWhatAByteArrayCanHold()
    {
        var artifact = GeoParquetLimits.ForArtifact(new GeoParquetLimits { MaxResponseBytes = int.MaxValue });
        Assert.Equal(Array.MaxLength, artifact.MaxArtifactBytes);
        Assert.Equal(int.MaxValue, artifact.MaxResponseBytes);

        var explicitCap = GeoParquetLimits.ForArtifact(new GeoParquetLimits
        {
            MaxResponseBytes = int.MaxValue,
            MaxArtifactBytes = 1024,
        });
        Assert.Equal(1024, explicitCap.MaxArtifactBytes);
    }

    [UnitTest]
    public void Validate_ReplicaMaxChangesPerLayerOutOfRange_ReturnsFail()
    {
        // The Replica section carries [Range(100, 1000000)]; it must be validated like every other section.
        // codeql[cs/linq/missed-select]: each out-of-range value is validated on its own options instance
        foreach (var maxChangesPerLayer in new[] { 0, 99, 1_000_001 })
        {
            var options = new LimitsOptions
            {
                Replica = new ReplicaLimits { MaxChangesPerLayer = maxChangesPerLayer }
            };

            var result = _validator.Validate(null, options);

            Assert.False(result.Succeeded);
            Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("MaxChangesPerLayer"));
        }

        Assert.True(_validator.Validate(null, new LimitsOptions()).Succeeded);
    }

    [UnitTest]
    public void Validate_DefaultRecordCountExceedsMaxRecordCount_ReturnsFail()
    {
        // Arrange
        var options = new LimitsOptions
        {
            Query = new QueryLimits
            {
                MaxRecordCount = 1000,
                DefaultRecordCount = 2000 // Invalid: exceeds max
            }
        };

        // Act
        var result = _validator.Validate(null, options);

        // Assert
        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("Query.DefaultRecordCount") && f.Contains("must not exceed Query.MaxRecordCount"));
    }

    [UnitTest]
    public void Validate_MinTileZoomExceedsMaxTileZoom_ReturnsFail()
    {
        // Arrange
        var options = new LimitsOptions
        {
            Tiles = new TileLimits
            {
                MinTileZoom = 10,
                MaxTileZoom = 5 // Invalid: min exceeds max
            }
        };

        // Act
        var result = _validator.Validate(null, options);

        // Assert
        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("Tiles.MinTileZoom") && f.Contains("must not exceed Tiles.MaxTileZoom"));
    }

    [UnitTest]
    public void Validate_AttachmentSizeLimitsInconsistent_ReturnsFail()
    {
        // Arrange
        var options = new LimitsOptions
        {
            Attachments = new AttachmentLimits
            {
                MaxAttachmentSize = 10485760, // 10MB
                MaxAttachmentsPerFeature = 10,
                MaxTotalAttachmentSize = 52428800, // 50MB - but 10MB * 10 = 100MB exceeds this
                AllowedMimeTypes = "image/*"
            }
        };

        // Act
        var result = _validator.Validate(null, options);

        // Assert
        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("MaxAttachmentSize") && f.Contains("exceeds MaxTotalAttachmentSize"));
    }

    [UnitTest]
    public void Validate_EmptyAllowedMimeTypes_ReturnsFail()
    {
        // Arrange
        var options = new LimitsOptions
        {
            Attachments = new AttachmentLimits
            {
                AllowedMimeTypes = "" // Invalid: empty
            }
        };

        // Act
        var result = _validator.Validate(null, options);

        // Assert
        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("AllowedMimeTypes") && f.Contains("cannot be empty"));
    }

    [UnitTest]
    public void Validate_InvalidMimeType_ReturnsFail()
    {
        // Arrange
        var options = new LimitsOptions
        {
            Attachments = new AttachmentLimits
            {
                AllowedMimeTypes = "image/*,invalid-mime-type,application/pdf" // Invalid MIME type
            }
        };

        // Act
        var result = _validator.Validate(null, options);

        // Assert
        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("invalid MIME type"));
    }

    [UnitTest]
    public void Validate_QueryTimeoutOutOfRange_ReturnsFail()
    {
        // Arrange
        var options = new LimitsOptions
        {
            Query = new QueryLimits
            {
                QueryTimeout = TimeSpan.FromSeconds(2) // Too short
            }
        };

        // Act
        var result = _validator.Validate(null, options);

        // Assert
        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("QueryTimeout") && f.Contains("between 5 seconds and 2 minutes"));
    }

    [UnitTest]
    public void Validate_DataAnnotationViolations_ReturnsFail()
    {
        // Arrange
        var options = new LimitsOptions
        {
            Query = new QueryLimits
            {
                MaxRecordCount = 50, // Below minimum of 100
                DefaultRecordCount = 50 // Below minimum of 100
            }
        };

        // Act
        var result = _validator.Validate(null, options);

        // Assert
        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("MaxRecordCount", StringComparison.Ordinal) && f.Contains("between 100", StringComparison.Ordinal));
        Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("DefaultRecordCount", StringComparison.Ordinal) && f.Contains("between 100", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_NullOptions_ThrowsArgumentNullException()
    {
        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => _validator.Validate(null, null!));
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("auto")]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("AUTO")]
    [InlineData("True")]
    [InlineData("FALSE")]
    [InlineData(null)]
    [InlineData("")]
    [Trait("Category", "Unit")]
    public void Validate_MultiplexingAllowedValue_ReturnsSuccess(string? value)
    {
        var options = new LimitsOptions
        {
            Connections = new ConnectionLimits { Multiplexing = value! }
        };

        var result = _validator.Validate(null, options);

        Assert.DoesNotContain(
            result.Failures ?? Array.Empty<string>(),
            f => f.Contains("Connections.Multiplexing", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("fasle")]
    [InlineData("yes")]
    [InlineData("on")]
    [InlineData("enabled")]
    [Trait("Category", "Unit")]
    public void Validate_MultiplexingInvalidValue_ReturnsFail(string value)
    {
        // Regression — a typo like "fasle" must fail fast at startup rather
        // than silently enabling multiplexing at runtime.
        var options = new LimitsOptions
        {
            Connections = new ConnectionLimits { Multiplexing = value }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(
            result.Failures ?? Array.Empty<string>(),
            f => f.Contains("Connections.Multiplexing", StringComparison.Ordinal) && f.Contains("invalid value", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_ValidMimeTypes_ReturnsSuccess()
    {
        // Arrange
        var options = new LimitsOptions
        {
            Attachments = new AttachmentLimits
            {
                AllowedMimeTypes = "image/png,image/jpeg,image/*,application/pdf,text/plain"
            }
        };

        // Act
        var result = _validator.Validate(null, options);

        // Assert
        Assert.True(result.Succeeded);
    }

    [UnitTest]
    public void Validate_ZeroBboxArea_TurnsTheCheckOffAndSucceeds()
    {
        var options = new LimitsOptions { Query = new QueryLimits { MaxBboxAreaSqKm = 0 } };

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded, string.Join("; ", result.Failures ?? []));
    }

    [UnitTest]
    public void Validate_NegativeBboxArea_ReturnsFail()
    {
        // Arrange
        var options = new LimitsOptions
        {
            Query = new QueryLimits
            {
                MaxBboxAreaSqKm = -100 // Invalid: negative
            }
        };

        // Act
        var result = _validator.Validate(null, options);

        // Assert
        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("MaxBboxAreaSqKm", StringComparison.Ordinal) && f.Contains("between", StringComparison.Ordinal));
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(500)]
    [InlineData(30L * 24 * 60 * 60 * 1000)]
    public void Validate_IdleInTransactionTimeoutOutsideOneSecondToOneHour_ReturnsFail(long milliseconds)
    {
        var options = new LimitsOptions
        {
            Connections = new ConnectionLimits { IdleInTransactionTimeout = TimeSpan.FromMilliseconds(milliseconds) }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("Connections.IdleInTransactionTimeout"));
    }

    [UnitTest]
    public void Validate_RequestTimeoutOutOfRange_ReturnsFail()
    {
        // Arrange
        var options = new LimitsOptions
        {
            Connections = new ConnectionLimits
            {
                RequestTimeout = TimeSpan.FromSeconds(5) // Too short
            }
        };

        // Act
        var result = _validator.Validate(null, options);

        // Assert
        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures ?? Array.Empty<string>(), f => f.Contains("RequestTimeout") && f.Contains("between 10 seconds and 10 minutes"));
    }

    [UnitTest]
    public void Validate_ElevationDefaultSampleCountExceedsMax_ReturnsFail()
    {
        var options = new LimitsOptions
        {
            Elevation = new ElevationLimits
            {
                DefaultSampleCount = 600,
                MaxSampleCount = 500
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(
            result.Failures ?? Array.Empty<string>(),
            f => f.Contains("Elevation.DefaultSampleCount", StringComparison.Ordinal)
                 && f.Contains("Elevation.MaxSampleCount", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_ElevationMinIntervalExceedsMaxInterval_ReturnsFail()
    {
        var options = new LimitsOptions
        {
            Elevation = new ElevationLimits
            {
                MinIntervalMeters = 5000,
                MaxIntervalMeters = 1000
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(
            result.Failures ?? Array.Empty<string>(),
            f => f.Contains("Elevation.MinIntervalMeters", StringComparison.Ordinal)
                 && f.Contains("Elevation.MaxIntervalMeters", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_ElevationDefaultSampleCountBelowRange_ReturnsFail()
    {
        // DefaultSampleCount must be >= 2 per Range attribute on ElevationLimits.
        var options = new LimitsOptions
        {
            Elevation = new ElevationLimits
            {
                DefaultSampleCount = 1
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(
            result.Failures ?? Array.Empty<string>(),
            f => f.Contains("Elevation", StringComparison.Ordinal)
                 && f.Contains("DefaultSampleCount", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_AnalyticsMaxInputBytesBelowRange_ReturnsFail()
    {
        // MaxInputBytes must be >= 1 per the trim-safe Range attribute on AnalyticsLimits.
        var options = new LimitsOptions
        {
            Analytics = new AnalyticsLimits
            {
                MaxInputBytes = 0
            }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(
            result.Failures ?? Array.Empty<string>(),
            f => f.Contains("Analytics", StringComparison.Ordinal)
                 && f.Contains("MaxInputBytes", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_AnalyticsMaxInputBytesAtInt64Max_ReturnsSuccess()
    {
        // The upper bound stays long.MaxValue: the full Int64 range above the floor is accepted.
        var options = new LimitsOptions
        {
            Analytics = new AnalyticsLimits
            {
                MaxInputBytes = long.MaxValue
            }
        };

        var result = _validator.Validate(null, options);

        Assert.True(result.Succeeded, string.Join("; ", result.Failures ?? Array.Empty<string>()));
    }

    [UnitTest]
    public void Validate_MaxOverlayCandidatePairsBelowRange_ReturnsFail()
    {
        var options = new LimitsOptions
        {
            Geometry = new GeometryLimits { MaxOverlayCandidatePairs = 999 }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(
            result.Failures ?? Array.Empty<string>(),
            f => f.Contains("MaxOverlayCandidatePairs", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_MaxOverlayCandidatePairsAboveInt32Max_ReturnsFailWithoutThrowing()
    {
        var options = new LimitsOptions
        {
            Geometry = new GeometryLimits { MaxOverlayCandidatePairs = long.MaxValue }
        };

        var result = _validator.Validate(null, options);

        Assert.False(result.Succeeded);
        Assert.Contains(
            result.Failures ?? Array.Empty<string>(),
            f => f.Contains("MaxOverlayCandidatePairs", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_GeometryValidationOptionsOutOfRange_ReturnsFail()
    {
        var cases = new (string FieldName, Action<GeometryValidationOptions> Mutate)[]
        {
            (nameof(GeometryValidationOptions.MaxWkbSize), v => v.MaxWkbSize = 0),
            (nameof(GeometryValidationOptions.MaxWkbSize), v => v.MaxWkbSize = -1),
            (nameof(GeometryValidationOptions.MaxVertices), v => v.MaxVertices = 0),
            (nameof(GeometryValidationOptions.MaxRings), v => v.MaxRings = 0),
            (nameof(GeometryValidationOptions.MaxCoordinatePrecision), v => v.MaxCoordinatePrecision = 0),
            (nameof(GeometryValidationOptions.RingClosureTolerance), v => v.RingClosureTolerance = -0.1),
            (nameof(GeometryValidationOptions.RingClosureTolerance), v => v.RingClosureTolerance = 1.5),
        };

        foreach (var (fieldName, mutate) in cases)
        {
            var options = new LimitsOptions();
            mutate(options.Validation);

            var result = _validator.Validate(null, options);

            Assert.False(result.Succeeded, $"Expected failure for {fieldName}.");
            Assert.Contains(
                result.Failures ?? Array.Empty<string>(),
                f => f.Contains("Validation", StringComparison.Ordinal)
                     && f.Contains(fieldName, StringComparison.Ordinal));
        }

        Assert.True(_validator.Validate(null, new LimitsOptions()).Succeeded);
    }
}
