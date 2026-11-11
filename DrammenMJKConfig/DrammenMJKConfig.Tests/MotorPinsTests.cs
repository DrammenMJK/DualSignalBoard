using NSubstitute;

namespace DrammenMJKConfig.Tests;

public class MotorPinsTests
{
    static readonly MotorPins OnePin = new(new Pin(0x40, 9));
    static readonly MotorPins TwoPin = new(new Pin(0x32, 0), 1);

    [TestCase("0x40:B1")]
    [TestCase("0x32:A0+A1")]
    [TestCase("0x31:B7+A0")]
    public void Parse_ThenToString_RoundTrips(string text) =>
        Assert.That(MotorPins.Parse(text).ToString(), Is.EqualTo(text));

    [TestCase("0x32:A0+A0")]
    [TestCase("0x32:A0+C1")]
    [TestCase("A0+A1")]
    public void Parse_NotAMotor_Throws(string text) =>
        Assert.Throws<FormatException>(() => MotorPins.Parse(text));

    [TestCase(0b01, ExpectedResult = true)]
    [TestCase(0b10, ExpectedResult = false)]
    [TestCase(0b00, ExpectedResult = null)]
    [TestCase(0b11, ExpectedResult = null)]
    public bool? Level_TwoPin_IsNullUntilDriven(int pins) => TwoPin.Level(0xFFE0 | pins);

    [TestCase(0x0200, ExpectedResult = true)]
    [TestCase(0xFDFF, ExpectedResult = false)]
    public bool? Level_OnePin_IsThePinLevel(int pins) => OnePin.Level(pins);

    [Test]
    public void Drive_TwoPin_WritesBothPinsOppositeInOneWrite()
    {
        var arduino = Substitute.For<IArduinoDevice>();
        arduino.PinsWrite(Arg.Any<byte>(), Arg.Any<ushort>(), Arg.Any<ushort>()).Returns(true);

        Assert.That(TwoPin.Drive(new PinIo(arduino), level: false), Is.True);
        arduino.Received(1).PinsWrite(0x32, 0x0003, 0x0002);
        arduino.ReceivedWithAnyArgs(1).PinsWrite(default, default, default);
    }

    [Test]
    public void Drive_OnePin_WritesOnlyThatPin()
    {
        var arduino = Substitute.For<IArduinoDevice>();
        arduino.PinsWrite(Arg.Any<byte>(), Arg.Any<ushort>(), Arg.Any<ushort>()).Returns(true);

        OnePin.Drive(new PinIo(arduino), level: true);

        arduino.Received(1).PinsWrite(0x40, 0x0200, 0x0200);
    }
}
