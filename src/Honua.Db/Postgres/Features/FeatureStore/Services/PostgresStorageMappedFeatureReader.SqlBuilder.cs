// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private sealed class SqlBuilder
    {
        private static readonly string[] CommonPlaceholders = ["$1", "$2", "$3", "$4", "$5", "$6", "$7", "$8"];
        private readonly StringBuilder _text = new();
        private readonly List<object?> _parameters = [];

        public IReadOnlyList<object?> Parameters => _parameters;

        public bool IsFeaturePage { get; init; }

        public bool ProbesNextPage { get; init; }

        public string? ServedRowCondition { get; set; }

        public string ForServedRows(string expression) =>
            ServedRowCondition is { } condition ? FiniteGeometrySql.NullUnless(condition, expression) : expression;

        public void BindTo(NpgsqlParameterCollection parameters)
        {
            foreach (var value in _parameters)
            {
                if (value is ViewportParameter viewport)
                {
                    // Send the EWKB as hex in text format. The explicit ::geometry cast
                    // resolves its type at parse time without a driver type mapping.
                    parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Unknown, viewport.Hex);
                }
                else
                {
                    parameters.AddWithValue(FeatureDataAccess.NormalizeParameterValue(value));
                }
            }
        }

        public bool HasOuterFilter { get; set; }

        public SmallintComparison? SmallintComparison { get; init; }

        public bool ProjectsMatchedTotal { get; init; }

        public bool ReusesTableTotal { get; init; }

        public bool ReadsTableTotal { get; set; }

        public bool ProjectsTotalBasis { get; set; }

        // Both halves come from the same query, and a total is remembered only when both were written.
        public bool RemembersTableTotal => ReadsTableTotal && ProjectsTotalBasis;

        private string? _tableParameter;

        public string TableParameter(string qualifiedTableName) => _tableParameter ??= AddParameter(qualifiedTableName);

        // One builder per statement. Do not share a projection across requests or field masks.
        public MetadataV2Field[]? AttributeFields { get; set; }

        public string[] NativeAttributeNames { get; set; } = [];

        public bool HasJsonAttributeFields { get; set; } = true;

        public void Append(string value) => _text.Append(value);

        public StringBuilder Append(IFormatProvider provider, string value)
            => _text.Append(value);

        public string AddParameter(object? value)
        {
            _parameters.Add(value);
            var position = _parameters.Count;
            return position <= CommonPlaceholders.Length
                ? CommonPlaceholders[position - 1]
                : "$" + position.ToString(CultureInfo.InvariantCulture);
        }

        public string BuildScopedSelect(ScopedPlannerStatement plan)
        {
            const string select = "SELECT";
            var length = checked(_text.Length + plan.SelectPrefix.Length - select.Length);
            return string.Create(length, (Text: _text, Prefix: plan.SelectPrefix), static (buffer, state) =>
            {
                // Reserve room for the trusted planner tag. Validate the original SQL in
                // the final buffer before adding the tag, since dynamic comments are forbidden.
                var original = buffer[(state.Prefix.Length - select.Length)..];
                state.Text.CopyTo(0, original, original.Length);
                PostgresSqlSafety.ValidateReadOnlySingleStatement(original);
                if (!original.StartsWith("SELECT ", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("The scoped planner query must begin with SELECT.");
                }

                state.Prefix.AsSpan().CopyTo(buffer);
            });
        }

        public override string ToString() => _text.ToString();
    }
}
