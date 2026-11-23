// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Infrastructure.Services;

public static partial class GeoParquetFeatureWriter
{
    // An undeclared value of an unknown type never drives inference, but it can fill a
    // column another row typed. Its text fills string columns; the integer, real and
    // boolean conversions it offered are captured so numeric columns convert as before.
    private sealed class ScratchOpaque : IConvertible
    {
        private ScratchOpaque(string text) => Text = text;

        public string Text { get; }

        private long? Integer { get; init; }

        private double? Real { get; init; }

        private bool? Flag { get; init; }

        public static ScratchOpaque From(object value)
        {
            var text = value.ToString() ?? string.Empty;
            return value is IConvertible convertible
                ? new(text)
                {
                    Integer = Capture(() => convertible.ToInt64(null)),
                    Real = Capture(() => convertible.ToDouble(CultureInfo.InvariantCulture)),
                    Flag = Capture(() => convertible.ToBoolean(null)),
                }
                : new(text);
        }

        public void Write(BinaryWriter writer)
        {
            writer.Write(Text);
            WriteOptional(writer, Integer, writer.Write);
            WriteOptional(writer, Real, writer.Write);
            WriteOptional(writer, Flag, writer.Write);
        }

        public static ScratchOpaque Read(BinaryReader reader) => new(reader.ReadString())
        {
            Integer = reader.ReadBoolean() ? reader.ReadInt64() : null,
            Real = reader.ReadBoolean() ? reader.ReadDouble() : null,
            Flag = reader.ReadBoolean() ? reader.ReadBoolean() : null,
        };

        private static T? Capture<T>(Func<T> convert) where T : struct
        {
            try
            {
                return convert();
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException or NotSupportedException)
            {
                return null;
            }
        }

        private static void WriteOptional<T>(BinaryWriter writer, T? value, Action<T> write) where T : struct
        {
            writer.Write(value.HasValue);
            if (value is { } present)
            {
                write(present);
            }
        }

        private long IntegerValue => Integer ?? throw new InvalidCastException();

        private double RealValue => Real ?? throw new InvalidCastException();

        public override string ToString() => Text;

        public TypeCode GetTypeCode() => TypeCode.Object;

        public bool ToBoolean(IFormatProvider? provider) => Flag ?? throw new InvalidCastException();

        public byte ToByte(IFormatProvider? provider) => checked((byte)IntegerValue);

        public char ToChar(IFormatProvider? provider) => throw new InvalidCastException();

        public DateTime ToDateTime(IFormatProvider? provider) => throw new InvalidCastException();

        public decimal ToDecimal(IFormatProvider? provider) => Integer ?? (decimal)RealValue;

        public double ToDouble(IFormatProvider? provider) => RealValue;

        public short ToInt16(IFormatProvider? provider) => checked((short)IntegerValue);

        public int ToInt32(IFormatProvider? provider) => checked((int)IntegerValue);

        public long ToInt64(IFormatProvider? provider) => IntegerValue;

        public sbyte ToSByte(IFormatProvider? provider) => checked((sbyte)IntegerValue);

        public float ToSingle(IFormatProvider? provider) => (float)RealValue;

        public string ToString(IFormatProvider? provider) => Text;

        public object ToType(Type conversionType, IFormatProvider? provider)
            => conversionType == typeof(string) ? Text : Convert.ChangeType(IntegerValue, conversionType, provider);

        public ushort ToUInt16(IFormatProvider? provider) => checked((ushort)IntegerValue);

        public uint ToUInt32(IFormatProvider? provider) => checked((uint)IntegerValue);

        public ulong ToUInt64(IFormatProvider? provider) => checked((ulong)IntegerValue);
    }
}
