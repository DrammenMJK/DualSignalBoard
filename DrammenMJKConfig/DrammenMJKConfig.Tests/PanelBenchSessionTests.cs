namespace DrammenMJKConfig.Tests;

public class PanelBenchSessionTests
{
    static readonly Pin[] Inputs = [new(0x20, 0), new(0x20, 1), new(0x21, 6), new(0x21, 15)];

    [Test]
    public void FormatHeader_ShowsChipAddressOverFirstColumnAndPinOverEach()
    {
        Assert.That(PanelBenchSession.FormatHeader(Inputs), Is.EqualTo(new[]
        {
            "0x20      | 0x21",
            "A0   A1   | A6   B7",
        }));
    }

    [Test]
    public void FormatInputs_FirstRead_ShowsLevelsWithoutMarks()
    {
        var now = new Dictionary<byte, int> { [0x20] = 0b10, [0x21] = 0b0100_0000 };

        Assert.That(PanelBenchSession.FormatInputs(Inputs, now, previous: null), Is.EqualTo("0    1    | 1    0"));
    }

    [Test]
    public void FormatInputs_MarksOnlyChangedPins()
    {
        var before = new Dictionary<byte, int> { [0x20] = 0b10, [0x21] = 0b0100_0000 };
        var now = new Dictionary<byte, int> { [0x20] = 0b11, [0x21] = 0x8000 };

        Assert.That(PanelBenchSession.FormatInputs(Inputs, now, before), Is.EqualTo("1*   1    | 0*   1*"));
    }

    [Test]
    public void ChangedNonInputPins_ReportsOnlyOutputPinsThatChanged()
    {
        var masks = new Dictionary<byte, int> { [0x21] = 0b1100_0000 };
        var before = new Dictionary<byte, int> { [0x21] = 0 };
        var now = new Dictionary<byte, int> { [0x21] = 0b0000_0001_0100_1000 };

        Assert.That(PanelBenchSession.ChangedNonInputPins(masks, now, before), Is.EqualTo(new[] { "0x21:A3", "0x21:B0" }));
    }
}
