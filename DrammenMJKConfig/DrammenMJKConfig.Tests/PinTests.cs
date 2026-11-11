namespace DrammenMJKConfig.Tests;

public class PinTests
{
    [TestCase(0, 'A', 0, "A0")]
    [TestCase(7, 'A', 7, "A7")]
    [TestCase(8, 'B', 0, "B0")]
    [TestCase(15, 'B', 7, "B7")]
    public void PortBitAndName_ComeFromTheIndex(int index, char port, int bit, string name)
    {
        var pin = new Pin(0x32, index);

        Assert.That((pin.Port, pin.Bit, pin.Name), Is.EqualTo((port, bit, name)));
    }

    [TestCase("A0", ExpectedResult = 0)]
    [TestCase("a5", ExpectedResult = 5)]
    [TestCase("B0", ExpectedResult = 8)]
    [TestCase("B7", ExpectedResult = 15)]
    [TestCase("B8", ExpectedResult = null)]
    [TestCase("C1", ExpectedResult = null)]
    [TestCase("A", ExpectedResult = null)]
    [TestCase("A10", ExpectedResult = null)]
    public int? IndexOf_ParsesSchematicNames(string name) => Pin.IndexOf(name);

    [Test]
    public void IsHighIn_ReadsItsOwnBitOfTheChip()
    {
        var b3 = new Pin(0x41, 11);

        Assert.That(b3.IsHighIn(0b0000_1000_0000_0000), Is.True);
        Assert.That(b3.IsHighIn(0b1111_0111_1111_1111), Is.False);
    }

    [TestCase("0x32:A5", 0x32, 5)]
    [TestCase("0x40:b7", 0x40, 15)]
    public void Parse_ReadsToStringsForm(string text, int vaddr, int index) =>
        Assert.That(Pin.Parse(text), Is.EqualTo(new Pin((byte)vaddr, index)));

    [TestCase("A5")]
    [TestCase("32:A5")]
    [TestCase("0x32:C5")]
    public void Parse_NotAPin_Throws(string text) =>
        Assert.Throws<FormatException>(() => Pin.Parse(text));

    [Test]
    public void Token_IsVAddrAndIndexInHex_FFFFIsNoPin()
    {
        Assert.That(new Pin(0x32, 13).Token, Is.EqualTo("320D"));
        Assert.That(Pin.FromToken("320D"), Is.EqualTo(new Pin(0x32, 13)));
        Assert.That(Pin.FromToken("FFFF"), Is.Null);
        Assert.Throws<FormatException>(() => Pin.FromToken("3210"));
    }
}
