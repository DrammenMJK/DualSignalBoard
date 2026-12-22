using NSubstitute;

namespace DrammenMJKConfig.Tests;

// Feedback scan on a simulated switch: motor 0x24:B4+B5, feedback on A4/A5.
// Contacts close to ground at the position the motor is driven to.
public class FeedbackScanTests
{
    static readonly MotorPins Motor = MotorPins.Parse("0x24:B4+B5");
    static readonly Pin Rett = new(0x24, 4), Avvik = new(0x24, 5);

    [Test]
    public void FindFeedback_FindsBothContacts_KeepsMotorAndPolarity(
        [Values(0, 1)] int polarity,
        [Values(0x0000, 0x1000, 0x2000)] int latchAtStart) // never driven, driven high, driven low
    {
        int latch = latchAtStart;
        var arduino = Substitute.For<IArduinoDevice>();
        arduino.PinsWrite(0x24, Arg.Any<ushort>(), Arg.Any<ushort>()).Returns(call =>
        {
            latch = (latch & ~call.ArgAt<ushort>(1)) | call.ArgAt<ushort>(2);
            return true;
        });
        arduino.PinsRead(0x24).Returns(_ =>
        {
            int inputs = 0x00FF;
            if (Motor.Level(latch) is bool level) inputs &= ~(level == (polarity == 1) ? Rett : Avvik).Mask;
            return latch | inputs;
        });
        var io = new PinIo(arduino);
        var session = new ConfigSession(arduino, io, new SystemConfigStore(arduino));
        var watch = new InputWatch(io, new Dictionary<byte, ushort> { [0x24] = 0x00FF });

        var found = session.FindFeedback(new BoardSwitch("H106"), new SwitchEntry { Motor = Motor, Polarity = polarity }, watch);

        Assert.That((found?.Motor, found?.Polarity, found?.Rett, found?.Avvik),
            Is.EqualTo(((MotorPins?)Motor, (int?)polarity, (Pin?)Rett, (Pin?)Avvik)));
    }
}
