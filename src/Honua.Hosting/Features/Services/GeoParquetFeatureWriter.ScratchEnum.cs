// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Infrastructure.Services;

public static partial class GeoParquetFeatureWriter
{
    // An undeclared enum attribute keeps both faces it has in the materialized writer: its
    // name fills a string column, and IConvertible yields its underlying number for numeric
    // columns. Like the enum itself, it never drives runtime type inference.
    private sealed class ScratchEnum(string name, IConvertible number) : IConvertible
    {
        public string Name { get; } = name;

        public IConvertible Number { get; } = number;

        public static ScratchEnum From(Enum value) => new(
            value.ToString(),
            (IConvertible)Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), CultureInfo.InvariantCulture));

        public override string ToString() => Name;

        public TypeCode GetTypeCode() => TypeCode.Object;

        public bool ToBoolean(IFormatProvider? provider) => Number.ToBoolean(provider);

        public byte ToByte(IFormatProvider? provider) => Number.ToByte(provider);

        public char ToChar(IFormatProvider? provider) => Number.ToChar(provider);

        public DateTime ToDateTime(IFormatProvider? provider) => Number.ToDateTime(provider);

        public decimal ToDecimal(IFormatProvider? provider) => Number.ToDecimal(provider);

        public double ToDouble(IFormatProvider? provider) => Number.ToDouble(provider);

        public short ToInt16(IFormatProvider? provider) => Number.ToInt16(provider);

        public int ToInt32(IFormatProvider? provider) => Number.ToInt32(provider);

        public long ToInt64(IFormatProvider? provider) => Number.ToInt64(provider);

        public sbyte ToSByte(IFormatProvider? provider) => Number.ToSByte(provider);

        public float ToSingle(IFormatProvider? provider) => Number.ToSingle(provider);

        public string ToString(IFormatProvider? provider) => Name;

        public object ToType(Type conversionType, IFormatProvider? provider) =>
            conversionType == typeof(string) ? Name : Number.ToType(conversionType, provider);

        public ushort ToUInt16(IFormatProvider? provider) => Number.ToUInt16(provider);

        public uint ToUInt32(IFormatProvider? provider) => Number.ToUInt32(provider);

        public ulong ToUInt64(IFormatProvider? provider) => Number.ToUInt64(provider);
    }
}
