using System.Text.Json;
using System.Text.Json.Serialization;

namespace DrammenMJKConfig;

// The pin(s) that drive one switch motor. One pin: the second H-bridge line
// comes from an inverter. Two pins: both on the same chip, always driven
// opposite, so they switch in one write and never pass 00/11 (PLAN_Phase3.md,
// 3.4). Level is pin 1's level -- the value a switch's polarity stores. A
// two-pin motor at 00 or 11 has not been driven yet (Level null).
[JsonConverter(typeof(MotorPinsJsonConverter))]
readonly record struct MotorPins(Pin Pin1, int? Pin2Index = null)
{
    public Pin? Pin2 => Pin2Index is int i ? new Pin(Pin1.VAddr, i) : null;

    public (Pin Pin, bool High)[] Levels(bool level) =>
        Pin2 is { } p2 ? [(Pin1, level), (p2, !level)] : [(Pin1, level)];

    public bool Drive(PinIo io, bool level) => io.Write(Levels(level));

    // From all 16 levels of the motor's chip.
    public bool? Level(int chipPins)
    {
        bool p1 = Pin1.IsHighIn(chipPins);
        if (Pin2 is not { } p2) return p1;
        return p1 != p2.IsHighIn(chipPins) ? p1 : null;
    }

    // Board-relative name, as in boards.json: "B1" or "A0+A1".
    public string Name => Pin2 is { } p2 ? $"{Pin1.Name}+{p2.Name}" : Pin1.Name;

    // "0x32:A0+A1" or "0x40:B1". FormatException if it isn't one.
    public static MotorPins Parse(string text)
    {
        string[] parts = text.Split('+');
        var pin1 = Pin.Parse(parts[0]);
        if (parts.Length == 1) return new MotorPins(pin1);
        if (parts.Length == 2 && Pin.IndexOf(parts[1]) is int i && i != pin1.Index) return new MotorPins(pin1, i);
        throw new FormatException($"'{text}' is not a motor (expected e.g. 0x32:A0+A1).");
    }

    public override string ToString() => $"0x{Pin1.VAddr:X2}:{Name}";
}

sealed class MotorPinsJsonConverter : JsonConverter<MotorPins>
{
    public override MotorPins Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        MotorPins.Parse(reader.GetString() ?? "");

    public override void Write(Utf8JsonWriter writer, MotorPins value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
