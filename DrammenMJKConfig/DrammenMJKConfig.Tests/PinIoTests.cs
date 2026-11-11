using NSubstitute;

namespace DrammenMJKConfig.Tests;

public class PinIoTests
{
    IArduinoDevice _arduino = null!;
    PinIo _io = null!;

    [SetUp]
    public void Setup()
    {
        _arduino = Substitute.For<IArduinoDevice>();
        _arduino.PinsWrite(Arg.Any<byte>(), Arg.Any<ushort>(), Arg.Any<ushort>()).Returns(true);
        _io = new PinIo(_arduino);
    }

    [Test]
    public void Write_PinsOnOneChipAcrossBothPorts_IsOneWrite()
    {
        bool ok = _io.Write((new Pin(0x32, 0), true), (new Pin(0x32, 9), false));

        Assert.That(ok, Is.True);
        _arduino.Received(1).PinsWrite(0x32, 0b0000_0010_0000_0001, 0b0000_0000_0000_0001);
        _arduino.ReceivedWithAnyArgs(1).PinsWrite(default, default, default);
    }

    [Test]
    public void Write_PinsOnTwoChips_IsOneWritePerChip()
    {
        _io.Write((new Pin(0x32, 0), true), (new Pin(0x40, 15), true));

        _arduino.Received(1).PinsWrite(0x32, 0x0001, 0x0001);
        _arduino.Received(1).PinsWrite(0x40, 0x8000, 0x8000);
    }

    [Test]
    public void Write_OneChipFails_ReportsFailure()
    {
        _arduino.PinsWrite(0x40, Arg.Any<ushort>(), Arg.Any<ushort>()).Returns(false);

        Assert.That(_io.Write((new Pin(0x32, 0), true), (new Pin(0x40, 1), true)), Is.False);
    }

    [TestCase(0x0020, ExpectedResult = true)]
    [TestCase(0xFFDF, ExpectedResult = false)]
    [TestCase(-1, ExpectedResult = null)]
    public bool? Read_ReturnsThePinLevelOrNullOnError(int chip)
    {
        _arduino.PinsRead(0x32).Returns(chip);

        return _io.Read(new Pin(0x32, 5));
    }
}
