using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DrammenMJKConfig;

// One pin anywhere in the system: a chip (vaddr) and one of its 16 bits,
// 0-7 = A0-A7, 8-15 = B0-B7. Devices hold pins and never name a port; the
// port is derived here (PLAN_Phase3.md, 3.2).
[JsonConverter(typeof(PinJsonConverter))]
readonly record struct Pin(byte VAddr, int Index)
{
    public char Port => Index < 8 ? 'A' : 'B';
    public int Bit => Index & 7;
    public ushort Mask => (ushort)(1 << Index);

    // Schematic name: "A0".."B7".
    public string Name => $"{Port}{Bit}";

    // Wire form (SCU/SCD): vaddr and pin as 4 hex digits.
    public string Token => $"{VAddr:X2}{Index:X2}";
    public const string NoToken = "FFFF";

    public bool IsHighIn(int pins) => (pins & Mask) != 0;

    // "A0".."B7" (any case) -> 0-15; null if not a pin name.
    public static int? IndexOf(string name) =>
        name.ToUpperInvariant() is [var port and ('A' or 'B'), var bit and >= '0' and <= '7']
            ? (port == 'B' ? 8 : 0) + (bit - '0')
            : null;

    // "0x32:A5" (ToString's form). FormatException if it isn't one.
    public static Pin Parse(string text)
    {
        string[] parts = text.Split(':');
        if (parts.Length == 2 && parts[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && byte.TryParse(parts[0][2..], NumberStyles.HexNumber, null, out byte vaddr)
            && IndexOf(parts[1]) is int index)
            return new Pin(vaddr, index);
        throw new FormatException($"'{text}' is not a pin (expected e.g. 0x32:A5).");
    }

    // "VVPP" -> pin; "FFFF" -> null. FormatException if it's neither.
    public static Pin? FromToken(string token)
    {
        if (token == NoToken) return null;
        ushort v = ushort.Parse(token, NumberStyles.HexNumber);
        if (token.Length != 4 || (v & 0xFF) > 15) throw new FormatException($"'{token}' is not a pin token.");
        return new Pin((byte)(v >> 8), v & 0xFF);
    }

    public override string ToString() => $"0x{VAddr:X2}:{Name}";
}

sealed class PinJsonConverter : JsonConverter<Pin>
{
    public override Pin Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Pin.Parse(reader.GetString() ?? "");

    public override void Write(Utf8JsonWriter writer, Pin value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
