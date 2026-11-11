namespace DrammenMJKConfig.Tests;

public class EepromCheckTests
{
    // 0x20: A = inputs, B = outputs. 0x21: A0-A3 outputs, A4-A7 inputs, B = outputs.
    static readonly HardwareConfig.ResolvedChip[] Chips =
    [
        new(0x20, 0xFF, 0x00, 0xFF, 0x00),
        new(0x21, 0xF0, 0x00, 0xF0, 0x00),
    ];

    [SetUp]
    public void SetUp() => TestBoardsFixture.Apply();

    [Test]
    public void Problems_SoundConfig_IsEmpty()
    {
        string[] lines =
        [
            "S 0 2008 FF 00 2000 2001",  // one-pin motor B0, feedback A0/A1
            "S 1 2100 01 01 2104 2005",  // two-pin motor A0+A1 on 0x21, feedback on two chips
            "D 200C 200D 00",
            "L 0 200F",
            "G 1 2108 2109 210A",
            "T 0 2007 01",
            "Q 0 2102 00 01",
            "P 0 00 00 01 2006 FFFF",
        ];

        Assert.That(EepromCheck.Problems(Chips, lines), Is.Empty);
    }

    [TestCase("not in the hardware table", "S 0 2208 FF 00 2000 2001")]
    [TestCase("pin 16 does not exist", "S 0 2008 10 00 2000 2001")]
    [TestCase("polarity 02", "S 0 2008 FF 02 2000 2001")]
    [TestCase("same pin", "S 0 2008 FF 00 2001 2001")]
    [TestCase("not set", "S 0 FFFF FF 00 2000 2001")]
    [TestCase("no switch in boards.json", "S 31 2008 FF 00 2000 2001")]
    [TestCase("already driven by Switch 1 motor", "S 0 2008 FF 00 2000 2001", "S 1 2008 FF 00 2002 2003")]
    [TestCase("already driven by Switch 1 motor pin 2", "S 0 2100 01 00 2000 2001", "S 1 2101 FF 00 2002 2003")]
    [TestCase("already driven by Dreieskive pin A", "D 200C 200D 00", "L 0 200C")]
    [TestCase("is an input", "S 0 2000 FF 00 2001 2002")]
    [TestCase("is an output", "T 0 2008 01")]
    [TestCase("has only 2 boards", "L 5 200F")]
    [TestCase("does not fit role", "Q 0 2102 FF 00")]
    [TestCase("unknown kind", "P 0 05 00 00 2000 FFFF")]
    [TestCase("must be its own slot", "P 0 00 01 00 2000 FFFF")]
    [TestCase("CW and CCW use the same pin", "P 30 01 FF FF 2000 2000")]
    [TestCase("Unreadable", "S 0 ZZ08 FF 00 2000 2001")]
    [TestCase("Unreadable", "S 0 2010 FF 00 2000 2001")] // pin 0x10 > 15
    [TestCase("Unreadable", "X 1 2")]
    public void Problems_BrokenRecord_IsReported(string expected, params string[] lines)
    {
        var problems = EepromCheck.Problems(Chips, lines);

        Assert.That(problems, Has.Count.EqualTo(1), string.Join(" | ", problems));
        Assert.That(problems[0], Does.Contain(expected));
    }

    [Test]
    public void Problems_HardwareTableHasUnknownChip_IsReported()
    {
        var problems = EepromCheck.Problems([.. Chips, new(0x30, 0xFF, 0x00, 0xFF, 0x00)], []);

        Assert.That(problems, Is.EqualTo(new[] { "Hardware table has 0x30, which no board in boards.json uses." }));
    }
}
