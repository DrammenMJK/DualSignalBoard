namespace DrammenMJKConfig.Tests;

// Switch and per-board device records (S, D, L, G, V, T) on the wire and in
// SystemConfig.json. Fixture: Hoyre = board 0 on 0x20, Venstre = board 1 on 0x21.
public class SystemConfigJsonTests
{
    [SetUp]
    public void Setup() => TestBoardsFixture.Apply();

    static SwitchEntry Switch(int motorPin, int polarity, int rett, int avvik, int? motorPin2 = null) => new()
    {
        Motor = new MotorPins(new Pin(0x20, motorPin), motorPin2),
        Polarity = polarity,
        Rett = new Pin(0x20, rett),
        Avvik = new Pin(0x20, avvik),
    };

    static SystemConfigFile BuildFullyConfiguredFile()
    {
        var file = new SystemConfigFile { Site = "Fossli", Svb = "Fossli" };
        file.Switches["1"] = Switch(8, 0, 0, 1);
        file.Switches["3"] = Switch(9, 1, 3, 2);
        file.Switches["5/6"] = Switch(10, 0, 4, 5);
        file.Switches["7"] = Switch(11, 0, 6, 7);
        file.Dreieskive = new DreieskiveEntry { PinA = new Pin(0x20, 12), PinB = new Pin(0x20, 13) };
        file.StatusLeds["Fossli Motors Hoyre"] = new PinEntry { Pin = new Pin(0x20, 15) };
        return file;
    }

    [Test]
    public void BuildUploadLines_OneSLinePerConfiguredSwitch_InSlotOrder()
    {
        var lines = SystemConfigJson.BuildUploadLines(BuildFullyConfiguredFile(), out int switchCount, out int svbSwitchCount);

        Assert.That((switchCount, svbSwitchCount), Is.EqualTo((4, 0)));
        Assert.That(lines.Where(l => l.StartsWith("S ")), Is.EqualTo(new[]
        {
            "S 0 2008 FF 00 2000 2001",
            "S 1 2009 FF 01 2003 2002",
            "S 2 200A FF 00 2004 2005",
            "S 3 200B FF 00 2006 2007",
        }));
    }

    [Test]
    public void SwitchLine_TwoPinMotor_SendsTheSecondPin()
    {
        Assert.That(SystemConfigJson.SwitchLine(4, Switch(0, 1, 5, 7, motorPin2: 1)), Is.EqualTo("S 4 2000 01 01 2005 2007"));
    }

    [Test]
    public void ClearSwitchLine_UnsetsEverything()
    {
        Assert.That(SystemConfigJson.ClearSwitchLine(2), Is.EqualTo("S 2 FFFF FF FF FFFF FFFF"));
    }

    [Test]
    public void BuildUploadLines_UnconfiguredSwitch_IsSkipped()
    {
        var file = BuildFullyConfiguredFile();
        file.Switches.Remove("7");

        var lines = SystemConfigJson.BuildUploadLines(file, out int switchCount, out _);

        Assert.That(switchCount, Is.EqualTo(3));
        Assert.That(lines.Any(l => l.StartsWith("S 3 ")), Is.False);
    }

    [Test]
    public void BuildUploadLines_DeviceLines_UseTheBoardIndex()
    {
        var file = BuildFullyConfiguredFile();
        file.Signals["Fossli Motors Venstre"] = new SignalEntry { Red = new Pin(0x21, 8), Green1 = new Pin(0x21, 10), Green2 = new Pin(0x21, 12) };
        file.InverterEnables["Fossli Motors Venstre"] = new PinEntry { Pin = new Pin(0x21, 7) };
        file.TrackDetections["Fossli Motors Venstre"] = new TrackDetectionEntry { Pin = new Pin(0x21, 6), ActiveHigh = true };

        var lines = SystemConfigJson.BuildUploadLines(file, out _, out _);

        Assert.That(lines, Has.Some.EqualTo("D 200C 200D FF"));
        Assert.That(lines, Has.Some.EqualTo("L 0 200F"));
        Assert.That(lines, Has.Some.EqualTo("G 1 2108 210A 210C"));
        Assert.That(lines, Has.Some.EqualTo("V 1 2107"));
        Assert.That(lines, Has.Some.EqualTo("T 1 2106 01"));
    }

    [Test]
    public void BuildUploadLines_EntryForABoardNoLongerInBoardsJson_IsSkipped()
    {
        var file = new SystemConfigFile();
        file.StatusLeds["Gone Board"] = new PinEntry { Pin = new Pin(0x20, 15) };

        Assert.That(SystemConfigJson.BuildUploadLines(file, out _, out _), Is.Empty);
    }

    [Test]
    public void UploadThenDownload_RoundTripsEverything()
    {
        var original = BuildFullyConfiguredFile();
        original.Switches["101"] = new SwitchEntry { Motor = new MotorPins(new Pin(0x21, 0), 1), Polarity = 1, Rett = new Pin(0x20, 5), Avvik = new Pin(0x21, 7) };
        original.Dreieskive.CwPolarity = 1;
        original.Signals["Fossli Motors Venstre"] = new SignalEntry { Red = new Pin(0x21, 8), Green1 = new Pin(0x21, 10), Green2 = new Pin(0x21, 12) };
        original.TrackDetections["Fossli Motors Venstre"] = new TrackDetectionEntry { Pin = new Pin(0x21, 6), ActiveHigh = false };

        var reloaded = new SystemConfigFile { Site = "Fossli", Svb = "Fossli" };
        var unreadable = SystemConfigJson.ApplyDownloadLines(reloaded, SystemConfigJson.BuildUploadLines(original, out _, out _));

        Assert.That(unreadable, Is.Empty);
        string Json(SystemConfigFile f) => System.Text.Json.JsonSerializer.Serialize(f);
        Assert.That(Json(reloaded), Is.EqualTo(Json(original)));
    }

    [TestCase("00", false)]
    [TestCase("01", true)]
    public void ApplyDownloadLines_TLine_KeysByBoardIndexAndParsesActiveHigh(string wireValue, bool expectedActiveHigh)
    {
        var file = new SystemConfigFile();

        SystemConfigJson.ApplyDownloadLines(file, [$"T 1 2106 {wireValue}"]);

        var track = file.TrackDetections["Fossli Motors Venstre"];
        Assert.That((track.Pin, track.ActiveHigh), Is.EqualTo(((Pin?)new Pin(0x21, 6), (bool?)expectedActiveHigh)));
    }

    [Test]
    public void ApplyDownloadLines_DLine_UnknownCwIsNull()
    {
        var file = new SystemConfigFile();

        SystemConfigJson.ApplyDownloadLines(file, ["D 200C 200D FF"]);

        Assert.That((file.Dreieskive.PinA, file.Dreieskive.PinB, file.Dreieskive.CwPolarity),
            Is.EqualTo(((Pin?)new Pin(0x20, 12), (Pin?)new Pin(0x20, 13), (int?)null)));
    }

    [Test]
    public void LoadSave_RoundTripsThroughFile_WithPinsAsText()
    {
        string path = Path.GetTempFileName();
        try
        {
            SystemConfigJson.Save(BuildFullyConfiguredFile(), path);
            string text = File.ReadAllText(path);
            var reloaded = SystemConfigJson.Load(path);

            Assert.That(text, Does.Contain("\"motor\": \"0x20:B0\""));
            Assert.That(text, Does.Contain("\"rett\": \"0x20:A3\""));
            Assert.That(reloaded.Switches["3"].Rett, Is.EqualTo(new Pin(0x20, 3)));
        }
        finally { File.Delete(path); }
    }

    // A file that predates newer fields must still load, with empty dictionaries.
    [Test]
    public void Load_FileMissingNewerFields_LoadsWithEmptyDictionariesNotThrowing()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{ "site": "Fossli", "svb": "Fossli", "switches": {} }""");

            SystemConfigFile? file = null;
            Assert.DoesNotThrow(() => file = SystemConfigJson.Load(path));
            Assert.That(file!.StatusLeds, Is.Empty);
            Assert.That(file.Signals, Is.Empty);
            Assert.That(file.TrackDetections, Is.Empty);
            Assert.That(file.InverterEnables, Is.Empty);
        }
        finally { File.Delete(path); }
    }

    [TestCase("S 2 200A FF 00 2004")]
    [TestCase("S 2 ZZ0A FF 00 2004 2005")]
    [TestCase("S 2 2010 FF 00 2004 2005")]
    [TestCase("L x 200F")]
    [TestCase("X 1 2")]
    [TestCase("Q 0 2009 00 FF")]
    [TestCase("P 2 07 02 00 2002 FFFF")]
    public void ApplyDownloadLines_MalformedLine_IsReturnedAsUnreadable(string line)
    {
        var unreadable = SystemConfigJson.ApplyDownloadLines(new SystemConfigFile(), ["S 2 200A FF 00 2004 2005", line]);

        Assert.That(unreadable, Is.EqualTo(new[] { line }));
    }

    [Test]
    public void ApplyDownloadLines_RecordForUnknownSlotOrBoard_IsIgnoredNotUnreadable()
    {
        var file = new SystemConfigFile();

        var unreadable = SystemConfigJson.ApplyDownloadLines(file, ["S 31 200A FF 00 2004 2005", "L 9 200F"]);

        Assert.That(unreadable, Is.Empty);
        Assert.That(file.Switches, Is.Empty);
        Assert.That(file.StatusLeds, Is.Empty);
    }
}
