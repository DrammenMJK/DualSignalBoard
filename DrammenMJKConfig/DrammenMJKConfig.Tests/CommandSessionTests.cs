using NSubstitute;

namespace DrammenMJKConfig.Tests;

// Operate: which motor each key drives, and which sections a board shows.
public class CommandSessionTests
{
    CommandSession _session = null!;
    Board _venstre = null!;

    [SetUp]
    public void Setup()
    {
        TestBoardsFixture.Apply();
        var arduino = Substitute.For<IArduinoDevice>();
        var io = new PinIo(arduino);
        var store = new SystemConfigStore(arduino);
        _session = new CommandSession(arduino, io, store, new DreieskiveSession(io, store));
        _venstre = BoardConfig.BoardNamed("Fossli Motors Venstre")!;
    }

    [Test]
    public void ResolveMotors_NothingScanned_ListsDeclaredMotorsByPin()
    {
        var motors = CommandSession.ResolveMotors(_venstre, new SystemConfigFile());

        Assert.That(motors.Select(m => (m.Label, m.Slot, m.Motor.ToString())),
            Is.EqualTo(new[] { ("0x21:B0", (int?)null, "0x21:B0"), ("0x21:B1", null, "0x21:B1"), ("0x21:B2", null, "0x21:B2") }));
    }

    [Test]
    public void ResolveMotors_ScannedMotor_IsListedOnceUnderItsSwitch()
    {
        var onBoard = new SystemConfigFile();
        onBoard.Switches["4"] = new SwitchEntry { Motor = new MotorPins(new Pin(0x21, 8)), Polarity = 1 };

        var motors = CommandSession.ResolveMotors(_venstre, onBoard);

        Assert.That(motors.Select(m => (m.Label, m.Slot)),
            Is.EqualTo(new[] { ("4", (int?)6), ("0x21:B1", null), ("0x21:B2", null) }));
    }

    [Test]
    public void ResolveMotors_ScannedSwitch_UsesStoredPinsAndPolarity()
    {
        var onBoard = new SystemConfigFile();
        onBoard.Switches["101"] = new SwitchEntry { Motor = new MotorPins(new Pin(0x21, 11)), Polarity = 0 };

        var m = CommandSession.ResolveMotors(_venstre, onBoard)[0];

        Assert.That((m.Slot, m.Motor.ToString(), m.Polarity), Is.EqualTo(((int?)4, "0x21:B3", (int?)0)));
    }

    [Test]
    public void MenuItems_BareBoard_ShowsOnlyInputTest()
    {
        var bare = new Board("Bare", 0, [0x20], []);

        Assert.That(_session.MenuItems(bare).Select(i => i.Key), Is.EqualTo(new[] { '5' }));
    }

    [Test]
    public void MenuItems_FullBoard_ShowsEverySection()
    {
        var full = new Board("Full", 0, [0x20], [new BoardSwitch("X1")], [new MotorPins(new Pin(0x20, 8))],
            Dreieskive: (new Pin(0x20, 12), new Pin(0x20, 13)), StatusLed: new Pin(0x20, 15),
            Signal: [new Pin(0x20, 0), new Pin(0x20, 1), new Pin(0x20, 2)], InverterEnable: new Pin(0x20, 7), TrackDetect: new Pin(0x20, 6));

        Assert.That(_session.MenuItems(full).Select(i => i.Key), Is.EqualTo("1234567".ToCharArray()));
    }
}
