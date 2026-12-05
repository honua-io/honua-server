// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Npgsql;
using NpgsqlTypes;

namespace Honua.ControlPlane.Security;

// IXmlRepository is synchronous, so the commands are too.
internal sealed class PostgresDataProtectionKeyRepository(
    NpgsqlDataSource dataSource,
    JobStoreDatabase database) : IXmlRepository
{
    private readonly string _keys = database.Table("data_protection_keys");

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var command = dataSource.CreateCommand($"SELECT element FROM {_keys} ORDER BY key_sequence");
        using var reader = command.ExecuteReader();
        var elements = new List<XElement>();
        while (reader.Read())
        {
            elements.Add(XElement.Parse(reader.GetString(0), LoadOptions.PreserveWhitespace));
        }

        return elements;
    }

    public async Task<IReadOnlyCollection<XElement>> ReadAllElementsAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"SELECT element FROM {_keys} ORDER BY key_sequence");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var elements = new List<XElement>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            elements.Add(XElement.Parse(reader.GetString(0), LoadOptions.PreserveWhitespace));
        }

        return elements;
    }

    public async Task<IReadOnlyCollection<XElement>> ReadAllElementsIfPresentAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAllElementsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState is
            PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
        {
            return [];
        }
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);

        using var command = dataSource.CreateCommand(
            $"INSERT INTO {_keys} (friendly_name, element) VALUES (@friendly_name, @element)");
        command.Parameters.Add(new NpgsqlParameter("friendly_name", NpgsqlDbType.Text) { Value = (object?)friendlyName ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("element", NpgsqlDbType.Text) { Value = element.ToString(SaveOptions.DisableFormatting) });
        command.ExecuteNonQuery();
    }

    public void EnsureAllElementsAreProtected()
        => DataProtectionKeyElementProtection.EnsureAllProtected(GetAllElements());
}
