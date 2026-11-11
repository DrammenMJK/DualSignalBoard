using System.Text.Json;

namespace DrammenMJKConfig.Tests;

// Panel inputs ("P" lines) and panel LEDs ("Z"/"Q" lines) -- the SCU/SCD
// wire format and its round trip through SystemConfig.json. Fixture slot
// order: 1,3,5/6,7 (Hoyre) = 0-3, 101,2,4 (Venstre) = 4-6; dreieskive and
// askGreen have the fixed panel slots 30 and 31.
public class PanelConfigJsonTests
{
    [SetUp]
    public void Setup() => TestBoardsFixture.Apply();

    static SystemConfigFile PanelFile()
    {
        var file = new SystemConfigFile();
        file.SvbSwitches["5/6"] = new SvbSwitchEntry { Pin = new Pin(0x20, 2), Polarity = 0 };
        file.SvbSwitches["101"] = new SvbSwitchEntry { Pin = new Pin(0x20, 12), Polarity = 1 };
        file.SvbSwitches[SystemConfigJson.Dreieskive] = new SvbSwitchEntry { PinCw = new Pin(0x21, 6), PinCcw = new Pin(0x20, 7) };
        file.SvbSwitches[SystemConfigJson.AskGreen] = new SvbSwitchEntry { Pin = new Pin(0x20, 7) };
        file.PanelLeds =
        [
            new PanelLedEntry { Pin = new Pin(0x20, 11), Target = "5/6", Role = "rett" },
            new PanelLedEntry { Pin = new Pin(0x21, 0), Target = "5/6", Role = "rett" },
            new PanelLedEntry { Pin = new Pin(0x20, 12), Target = "5/6", Role = "avvik" },
            new PanelLedEntry { Pin = new Pin(0x21, 5), Target = "signal", Role = "green2" },
        ];
        return file;
    }

    [Test]
    public void SvbSwitchLines_EncodeSlotKindTargetPolarityAndPins()
    {
        var lines = SystemConfigJson.SvbSwitchLines(PanelFile().SvbSwitches);

        Assert.That(lines, Is.EqualTo(new[]
        {
            "P 2 00 02 00 2002 FFFF",   // 5/6: pens, target slot 2, Rett = Low, A2
            "P 4 00 04 01 200C FFFF",   // 101: target slot 4, Rett = High, B4
            "P 30 01 FF FF 2106 2007",  // dreieskive: fixed slot 30, CW and CCW on different chips
            "P 31 02 FF FF 2007 FFFF",  // green request: fixed slot 31
        }));
    }

    [Test]
    public void PanelLedLines_ClearFirstThenOneQPerLed()
    {
        var lines = SystemConfigJson.PanelLedLines(PanelFile().PanelLeds);

        Assert.That(lines, Is.EqualTo(new[]
        {
            "Z",
            "Q 0 200B 02 00",
            "Q 1 2100 02 00",
            "Q 2 200C 02 01",
            "Q 3 2105 FF 04", // signal lamp: target FF, role 4 = green2
        }));
    }

    [Test]
    public void PanelLedLines_NoLeds_SendsNothing_SoAnOlderFileDoesNotWipeTheBoard()
    {
        Assert.That(SystemConfigJson.PanelLedLines([]), Is.Empty);
    }

    [Test]
    public void UploadThenDownload_RoundTripsPanelInputsAndLeds()
    {
        var original = PanelFile();
        // SCD sends back exactly what SCU stored, minus the Z control line.
        var wire = SystemConfigJson.BuildUploadLines(original, out _, out int svbCount).Where(l => l != "Z");

        var restored = new SystemConfigFile();
        var unreadable = SystemConfigJson.ApplyDownloadLines(restored, wire);

        Assert.That(unreadable, Is.Empty);
        Assert.That(svbCount, Is.EqualTo(4));
        Assert.That(JsonSerializer.Serialize(restored.SvbSwitches.OrderBy(kv => kv.Key)),
            Is.EqualTo(JsonSerializer.Serialize(original.SvbSwitches.OrderBy(kv => kv.Key))));
        Assert.That(JsonSerializer.Serialize(restored.PanelLeds), Is.EqualTo(JsonSerializer.Serialize(original.PanelLeds)));
    }

    [Test]
    public void ApplyDownloadLines_QLines_ReplaceTheFilesLedsRatherThanAppend()
    {
        var file = PanelFile();

        SystemConfigJson.ApplyDownloadLines(file, ["Q 0 2009 00 01"]);

        Assert.That(file.PanelLeds, Has.Count.EqualTo(1));
        Assert.That((file.PanelLeds[0].Target, file.PanelLeds[0].Role, file.PanelLeds[0].Pin), Is.EqualTo(("1", "avvik", (Pin?)new Pin(0x20, 9))));
    }

    [Test]
    public void ApplyDownloadLines_SkippedQLine_LaterLedsKeepTheirBoardIndex()
    {
        var file = new SystemConfigFile();

        // Entry 1 targets slot 0x1F, which no pens has -- it's skipped.
        SystemConfigJson.ApplyDownloadLines(file, ["Q 0 2009 00 01", "Q 1 200A 1F 00", "Q 2 200B 01 00"]);

        Assert.That(file.PanelLeds.Select(l => l.Index), Is.EqualTo(new int?[] { 0, 2 }));
        Assert.That(SystemConfigJson.LedLine(file.PanelLeds[1].Index!.Value, file.PanelLeds[1]), Does.StartWith("Q 2 "));
    }

    [Test]
    public void ClearLines_MarkEntriesUnused()
    {
        Assert.That(SystemConfigJson.ClearSvbSwitchLine("5/6"), Is.EqualTo("P 2 FF FF FF FFFF FFFF"));
        Assert.That(SystemConfigJson.ClearLedLine(3), Is.EqualTo("Q 3 FFFF FF FF"));
    }
}
