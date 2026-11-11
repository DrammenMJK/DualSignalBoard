namespace DrammenMJKConfig.IntegrationTests;

// PR/PW against Vallekilen Motors (vaddr 0x32, real 0x22, no mux needed).
// A0-A1 are the two motor pins; with LEDs on them the steps can be watched
// (each step holds 1 s). PROD mode only: TEST mode never touches I2C.
[Explicit("Requires the Arduino running Firmware.ino with Vallekilen Motors (0x22) on the bus.")]
public class PinsIntegrationTests
{
    const byte Vallekilen = 0x32;
    const ushort MotorPins = 0x0003, SignalPins = 0x001C;
    const int WatchMs = 1000;

    ArduinoConnection _conn = null!;
    ArduinoDevice _device = null!;

    [SetUp]
    public void Setup()
    {
        (_conn, _device) = ArduinoTestHelper.Connect();
        if (_device.IsProdMode() != true) Assert.Inconclusive("Board is in TEST mode -- I2C is off.");
        _device.SetRuntime(false);
        // Live register only (EEPROM untouched): A0-A4 outputs, A5-A7 inputs, as in hardware.json.
        Assert.That(_device.McpSetDirection(Vallekilen, 'A', 0xE0), Is.True, "0x22 did not answer");
    }

    [TearDown]
    public void TearDown()
    {
        _device.PinsWrite(Vallekilen, MotorPins | SignalPins, 0);
        _conn.Dispose();
    }

    [Test]
    public void PinsWrite_MotorPair_SwitchesBothPinsTogether_AndLeavesOtherPinsAlone()
    {
        Assert.That(_device.PinsWrite(Vallekilen, SignalPins, 0x0004), Is.True); // A2 on, A3-A4 off

        foreach (ushort pair in new ushort[] { 0b01, 0b10, 0b01, 0b10 })
        {
            Assert.That(_device.PinsWrite(Vallekilen, MotorPins, pair), Is.True);
            int pins = _device.PinsRead(Vallekilen);
            Assert.That(pins & MotorPins, Is.EqualTo(pair), $"motor pins after writing {pair:B2}");
            Assert.That(pins & SignalPins, Is.EqualTo(0x0004), "signal pins changed by a motor write");
            Thread.Sleep(WatchMs);
        }
    }

    [Test]
    public void PinsRead_ReturnsSixteenBits()
    {
        int pins = _device.PinsRead(Vallekilen);

        Assert.That(pins, Is.InRange(0, 0xFFFF));
        TestContext.Out.WriteLine($"0x32 pins = {pins:X4}");
    }
}
