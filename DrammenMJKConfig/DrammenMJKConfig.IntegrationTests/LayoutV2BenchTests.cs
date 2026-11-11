namespace DrammenMJKConfig.IntegrationTests;

// EEPROM layout v2 (PLAN_Phase3.md, section 3) on the bench with Vallekilen
// Motors (0x32 = real 0x22). Run in order: the first test ERASES the
// Arduino's EEPROM when its layout version doesn't match the firmware.
// A0-A1 drive the motor (LEDs on the bench); each step holds 1 s.
[Explicit("Erases EEPROM. Requires the Arduino running Firmware.ino v2 with Vallekilen Motors on the bus.")]
public class LayoutV2BenchTests
{
    static readonly string ConfigDir = ConfigFolder.Find(AppContext.BaseDirectory)!;
    const int WatchMs = 1000;

    ArduinoConnection _conn = null!;
    ArduinoDevice _device = null!;

    [SetUp]
    public void Setup()
    {
        (_conn, _device) = ArduinoTestHelper.Connect();
        if (_device.IsProdMode() != true) Assert.Inconclusive("Board is in TEST mode -- I2C is off.");
        _device.SetRuntime(false);
    }

    [TearDown]
    public void TearDown() => _conn.Dispose();

    [Test, Order(1)]
    public void Layout_MismatchIsReported_EraseWritesTheFirmwaresVersion()
    {
        var before = _device.Layout();
        Assert.That(before, Is.Not.Null, "SI has no LAYOUT field -- is firmware v2 flashed?");
        TestContext.Out.WriteLine($"Layout before: stored {before!.Value.Stored:X4}, expected {before.Value.Expected:X4}");

        if (before.Value.Stored != before.Value.Expected)
        {
            Assert.That(_device.HardwareConfigDownload(), Is.Null.Or.Empty, "HWD must refuse while the layout differs");
            Assert.That(_device.EepromErase(), Is.True);
        }

        var after = _device.Layout()!.Value;
        Assert.That(after.Stored, Is.EqualTo(after.Expected));
        Assert.That(_device.IsProdMode(), Is.True, "EC must keep the Test/Prod mode byte");
    }

    [Test, Order(2)]
    public void HardwareJson_UploadsAndReadsBack()
    {
        var file = HardwareConfig.Load(Path.Combine(ConfigDir, "hardware.json"));
        var chips = HardwareConfig.Flatten(file, out string? error);
        Assert.That(error, Is.Null);

        Assert.That(_device.HardwareConfigSend(chips!), Is.Null);
        var back = _device.HardwareConfigDownload();
        Assert.That(back, Is.EquivalentTo(chips!));
        Assert.That(back!.Single(c => c.VAddr == 0x32), Is.EqualTo(new HardwareConfig.ResolvedChip(0x32, 0xE0, 0xFF, 0xE0, 0xFF)));
    }

    [Test, Order(3)]
    public void SwitchRecord_RoundTripsAndVerifies_ThenIsCleared()
    {
        Assert.That(BoardConfig.TryFindSlotByLabel("V1/4", out int slot), Is.True);
        // A test record only: Motor Scan finds the real feedback pins.
        var entry = new SwitchEntry { Motor = MotorPins.Parse("0x32:A0+A1"), Polarity = 1, Rett = Pin.Parse("0x32:A5"), Avvik = Pin.Parse("0x32:A7") };

        Assert.That(_device.SystemConfigSend([SystemConfigJson.SwitchLine(slot, entry)]), Is.Null);
        var lines = _device.SystemConfigDownload()!;
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, lines));

        var file = new SystemConfigFile();
        Assert.That(SystemConfigJson.ApplyDownloadLines(file, lines), Is.Empty);
        var back = file.Switches["V1/4"];
        Assert.That((back.Motor, back.Polarity, back.Rett, back.Avvik), Is.EqualTo((entry.Motor, entry.Polarity, entry.Rett, entry.Avvik)));
        Assert.That(EepromCheck.Problems(_device.HardwareConfigDownload()!, lines), Is.Empty);

        Assert.That(_device.SystemConfigSend([SystemConfigJson.ClearSwitchLine(slot)]), Is.Null);
        Assert.That(_device.SystemConfigDownload(), Is.Empty);
    }

    [Test, Order(4)]
    public void Operate_DrivesTheTwoPinMotor()
    {
        var io = new PinIo(_device);
        var motor = BoardConfig.BoardNamed("Vallekilen Motors")!.Switches[0].Motor!.Value;

        foreach (bool level in new[] { true, false, true, false })
        {
            Assert.That(motor.Drive(io, level), Is.True);
            int chip = io.ReadChip(motor.Pin1.VAddr);
            Assert.That(motor.Level(chip), Is.EqualTo(level), $"A0+A1 = {chip & 3:B2} after driving {(level ? "high" : "low")}");
            Thread.Sleep(WatchMs);
        }
    }
}
