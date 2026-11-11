using NSubstitute;

namespace DrammenMJKConfig.Tests;

public class InputWatchTests
{
    IArduinoDevice _arduino = null!;
    InputWatch _watch = null!;

    // 0x32: A5-A7 inputs, A0-A4 outputs (Vallekilen Motors). 0x20: all A inputs.
    [SetUp]
    public void Setup()
    {
        _arduino = Substitute.For<IArduinoDevice>();
        _watch = new InputWatch(new PinIo(_arduino), new Dictionary<byte, ushort> { [0x32] = 0x00E0, [0x20] = 0x00FF });
    }

    [Test]
    public void Changes_ListsInputPinsThatChanged_AcrossChips_IgnoringOutputs()
    {
        var from = new Dictionary<byte, int> { [0x32] = 0x00E1, [0x20] = 0x00FF };
        var to = new Dictionary<byte, int> { [0x32] = 0x00C2, [0x20] = 0x00FE }; // A0/A1 (outputs), A5 and 0x20:A0 changed

        Assert.That(_watch.Changes(from, to), Is.EqualTo(new[] { (new Pin(0x32, 5), false), (new Pin(0x20, 0), false) }));
    }

    [Test]
    public void WaitForContact_MotorTravels_ReturnsTheContactThatClosed_NotTheOneThatOpenedFirst()
    {
        var baseline = new Dictionary<byte, int> { [0x32] = 0x00A0, [0x20] = 0x00FF }; // A6 closed
        _arduino.PinsRead(0x20).Returns(0x00FF);
        // Travel: A6 opens first (00E0, stable for a while), then A7 closes (0060).
        _arduino.PinsRead(0x32).Returns(0x00A0, 0x00E0, 0x00E0, 0x00E0, 0x0060, 0x0060);

        var result = _watch.WaitForContact(baseline, timeoutMs: 2000);

        Assert.That(result?.Closed, Is.EqualTo(new[] { new Pin(0x32, 7) }));
    }

    [Test]
    public void WaitForContact_MotorStartsBetweenItsEnds_OneContactClosingIsEnough()
    {
        var baseline = new Dictionary<byte, int> { [0x32] = 0x00E0, [0x20] = 0x00FF }; // all open
        _arduino.PinsRead(0x20).Returns(0x00FF);
        _arduino.PinsRead(0x32).Returns(0x00C0); // A5 closed

        Assert.That(_watch.WaitForContact(baseline, timeoutMs: 2000)?.Closed, Is.EqualTo(new[] { new Pin(0x32, 5) }));
    }

    [Test]
    public void WaitForContact_ContactOnlyOpens_TimesOut()
    {
        var baseline = new Dictionary<byte, int> { [0x32] = 0x00A0, [0x20] = 0x00FF };
        _arduino.PinsRead(0x20).Returns(0x00FF);
        _arduino.PinsRead(0x32).Returns(0x00E0);

        Assert.That(_watch.WaitForContact(baseline, timeoutMs: 200), Is.Null);
    }

    [Test]
    public void ForBoard_ReadsOnlyTheBoardsChips_AndListsTheMissingOnes()
    {
        _arduino.HardwareConfigDownload().Returns([new(0x32, 0xE0, 0xFF, 0xE0, 0xFF), new(0x33, 0xFF, 0x00, 0xFF, 0x00), new(0x44, 0xFF, 0x00, 0xFF, 0x00)]);
        _arduino.PinsRead(0x32).Returns(0x00E0);
        _arduino.PinsRead(0x33).Returns(-1); // cable fault

        var watch = InputWatch.ForBoard(_arduino, new PinIo(_arduino), [0x32, 0x33, 0x34], out var missing);

        Assert.That(missing, Is.EquivalentTo(new byte[] { 0x33, 0x34 })); // 0x34: not in the hardware table
        Assert.That(watch!.Snapshot()!.Keys, Is.EqualTo(new byte[] { 0x32 }));
        _arduino.DidNotReceive().PinsRead(0x44);
    }

    [Test]
    public void ForBoard_NoChipAnswers_IsNull()
    {
        _arduino.HardwareConfigDownload().Returns([new(0x32, 0xE0, 0xFF, 0xE0, 0xFF)]);
        _arduino.PinsRead(0x32).Returns(-1);

        Assert.That(InputWatch.ForBoard(_arduino, new PinIo(_arduino), [0x32], out _), Is.Null);
    }
}
