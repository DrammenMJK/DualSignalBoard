using System.Globalization;
using System.Text.Json;

namespace DrammenMJKConfig;

// Converts between SystemConfig.json (label/board-name keyed, human-facing)
// and the SCU/SCD wire lines (slot/board-index keyed, firmware-facing). C#
// owns this translation so the file never needs EEPROM slot numbers. A pin
// on the wire is "VVPP" (Pin.Token), FFFF = not set. Record formats:
//   S <slot> <motor> <motor pin 2|FF> <pol> <rett> <avvik>
//   P <slot> <kind|FF> <target> <pol> <primary> <secondary>
//   Z, Q <idx> <pin> <target> <role>
//   D <pinA> <pinB> <cwpol>
//   L|V <board> <pin>,  G <board> <red> <green1> <green2>,  T <board> <pin> <activeHigh>
static class SystemConfigJson
{
    static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static SystemConfigFile Load(string path) =>
        JsonSerializer.Deserialize<SystemConfigFile>(File.ReadAllText(path), ReadOptions)
        ?? new SystemConfigFile();

    public static void Save(SystemConfigFile file, string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(file, WriteOptions));

    public const string Dreieskive = "dreieskive";
    public const string AskGreen = "askGreen";
    public const string SignalTarget = "signal";

    // Panel input table slot -> key: a pens sits at its switch-table slot;
    // dreieskive and askGreen have FIXED slots at the end of the 32-entry
    // table, so adding pens to boards.json never moves them. Null = no key.
    public const int SvbSlotCount = 32, DreieskiveSlot = 30, AskGreenSlot = 31;

    public static IReadOnlyList<string?> SvbSwitchLabelOrder()
    {
        var keys = new string?[SvbSlotCount];
        foreach (var (_, sw, slot) in BoardConfig.AllSwitchSlots())
        {
            if (slot >= DreieskiveSlot)
                throw new InvalidOperationException($"Too many pens for the panel table: '{sw.Label}' would need slot {slot} (max {DreieskiveSlot - 1}).");
            keys[slot] = sw.Label;
        }
        keys[DreieskiveSlot] = Dreieskive;
        keys[AskGreenSlot] = AskGreen;
        return keys;
    }

    // Panel LED role byte on the wire/in EEPROM <-> name in SystemConfig.json.
    public static readonly string[] LedRoles = ["rett", "avvik", "red", "green1", "green2"];

    static string Tok(Pin? pin) => pin?.Token ?? Pin.NoToken;
    static string Hex(int? value) => value is int v ? $"{v:X2}" : "FF";
    static int? Byte(string token) => token == "FF" ? null : Convert.ToInt32(token, 16);

    // ---- Lines, one per record -------------------------------------------------

    public static string SwitchLine(int slot, SwitchEntry sw) =>
        $"S {slot} {Tok(sw.Motor?.Pin1)} {Hex(sw.Motor?.Pin2Index)} {Hex(sw.Polarity)} {Tok(sw.Rett)} {Tok(sw.Avvik)}";

    public static string ClearSwitchLine(int slot) => SwitchLine(slot, new SwitchEntry());

    public static string DreieskiveLine(DreieskiveEntry d) => $"D {Tok(d.PinA)} {Tok(d.PinB)} {Hex(d.CwPolarity)}";

    public static string StatusLedLine(Board board, Pin? pin) => $"L {board.Index} {Tok(pin)}";
    public static string InverterEnableLine(Board board, Pin? pin) => $"V {board.Index} {Tok(pin)}";
    public static string SignalLine(Board board, SignalEntry s) => $"G {board.Index} {Tok(s.Red)} {Tok(s.Green1)} {Tok(s.Green2)}";
    public static string TrackDetectionLine(Board board, TrackDetectionEntry t) =>
        $"T {board.Index} {Tok(t.Pin)} {(t.ActiveHigh == true ? 1 : 0):X2}";

    public static List<string> BuildUploadLines(SystemConfigFile file, out int switchCount, out int svbSwitchCount)
    {
        var lines = new List<string>();
        foreach (var (_, sw, slot) in BoardConfig.AllSwitchSlots())
            if (file.Switches.TryGetValue(sw.Label, out var entry) && entry.IsConfigured)
                lines.Add(SwitchLine(slot, entry));
        switchCount = lines.Count;

        var svbLines = SvbSwitchLines(file.SvbSwitches);
        svbSwitchCount = svbLines.Count;
        lines.AddRange(svbLines);
        lines.AddRange(PanelLedLines(file.PanelLeds));

        if (file.Dreieskive.PinA != null) lines.Add(DreieskiveLine(file.Dreieskive));

        // Board-keyed entries for boards boards.json no longer has are skipped.
        foreach (var (name, e) in file.StatusLeds)
            if (BoardConfig.BoardNamed(name) is { } b) lines.Add(StatusLedLine(b, e.Pin));
        foreach (var (name, e) in file.Signals)
            if (BoardConfig.BoardNamed(name) is { } b) lines.Add(SignalLine(b, e));
        foreach (var (name, e) in file.InverterEnables)
            if (BoardConfig.BoardNamed(name) is { } b) lines.Add(InverterEnableLine(b, e.Pin));
        foreach (var (name, e) in file.TrackDetections)
            if (BoardConfig.BoardNamed(name) is { } b) lines.Add(TrackDetectionLine(b, e));

        return lines;
    }

    // One "P" line per configured panel input. Kind 0 = pens, 1 = dreieskive
    // (primary CW, secondary CCW), 2 = green request.
    public static List<string> SvbSwitchLines(IReadOnlyDictionary<string, SvbSwitchEntry> svbSwitches)
    {
        var lines = new List<string>();
        var svbLabels = SvbSwitchLabelOrder();
        for (int i = 0; i < svbLabels.Count; i++)
        {
            if (svbLabels[i] is not { } label || !svbSwitches.TryGetValue(label, out var sv)) continue;
            if (label == Dreieskive)
                lines.Add($"P {i} 01 FF FF {Tok(sv.PinCw)} {Tok(sv.PinCcw)}");
            else if (label == AskGreen)
                lines.Add($"P {i} 02 FF FF {Tok(sv.Pin)} {Pin.NoToken}");
            else
                lines.Add($"P {i} 00 {i:X2} {Hex(sv.Polarity)} {Tok(sv.Pin)} {Pin.NoToken}");
        }
        return lines;
    }

    // Marks one panel input slot unused on the board (kind FF).
    public static string ClearSvbSwitchLine(string label) =>
        $"P {SvbSwitchLabelOrder().ToList().IndexOf(label)} FF FF FF {Pin.NoToken} {Pin.NoToken}";

    // "Z" (clear the board's LED table) then one "Q" per LED, so a restore
    // leaves exactly the file's LEDs. Nothing when the file has none, so a
    // file without panelLeds doesn't wipe the board's table.
    public static List<string> PanelLedLines(IReadOnlyList<PanelLedEntry> leds)
    {
        var lines = new List<string>();
        if (leds.Count == 0) return lines;
        lines.Add("Z");
        for (int i = 0; i < leds.Count; i++) lines.Add(LedLine(i, leds[i]));
        return lines;
    }

    // One LED table entry -- also used on its own for single-LED edits
    // (pass led.Index there, so the edit hits the board's own entry).
    public static string LedLine(int index, PanelLedEntry led)
    {
        int? target = led.Target != SignalTarget && BoardConfig.TryFindSlotByLabel(led.Target ?? "", out int s) ? s : null;
        int role = Array.IndexOf(LedRoles, led.Role);
        return $"Q {index} {Tok(led.Pin)} {Hex(target)} {Hex(role < 0 ? null : role)}";
    }

    // Marks one LED table entry unused on the board.
    public static string ClearLedLine(int index) => $"Q {index} {Pin.NoToken} FF FF";

    // Returns the lines that couldn't be parsed. Records for slots/boards
    // boards.json doesn't know are ignored on purpose and not counted.
    public static List<string> ApplyDownloadLines(SystemConfigFile file, IEnumerable<string> lines)
    {
        var unreadable = new List<string>();
        var slotToLabel = BoardConfig.AllSwitchSlots().ToDictionary(s => s.Slot, s => s.Switch.Label);
        var svbLabels = SvbSwitchLabelOrder();
        bool clearedLeds = false; // the board's LED table replaces the file's, not appends to it

        string? BoardName(string index) => int.Parse(index, CultureInfo.InvariantCulture) is int i && i < BoardConfig.Boards.Count
            ? BoardConfig.Boards[i].Name : null;

        foreach (string line in lines)
        {
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;

            try
            {
                switch (p)
                {
                    case ["S", var slot, var motor, var pin2, var pol, var rett, var avvik]:
                    {
                        if (!slotToLabel.TryGetValue(int.Parse(slot, CultureInfo.InvariantCulture), out string? label)) break;
                        file.Switches[label] = new SwitchEntry
                        {
                            Motor = Pin.FromToken(motor) is { } m ? new MotorPins(m, Byte(pin2)) : null,
                            Polarity = Byte(pol),
                            Rett = Pin.FromToken(rett),
                            Avvik = Pin.FromToken(avvik),
                        };
                        break;
                    }
                    case ["P", var slot, var kind, _, var pol, var pri, var sec]:
                    {
                        int i = int.Parse(slot, CultureInfo.InvariantCulture);
                        if (i < 0 || i >= svbLabels.Count || svbLabels[i] is not { } label) break;
                        if (Byte(kind) is not (0 or 1 or 2)) { unreadable.Add(line); break; }
                        file.SvbSwitches[label] = label == Dreieskive
                            ? new SvbSwitchEntry { PinCw = Pin.FromToken(pri), PinCcw = Pin.FromToken(sec) }
                            : new SvbSwitchEntry { Pin = Pin.FromToken(pri), Polarity = label == AskGreen ? null : Byte(pol) };
                        break;
                    }
                    case ["Q", var idx, var pin, var target, var roleTok]:
                    {
                        int role = Convert.ToInt32(roleTok, 16);
                        if (role < 0 || role >= LedRoles.Length) { unreadable.Add(line); break; }
                        string? t = target == "FF" ? SignalTarget : slotToLabel.GetValueOrDefault(Convert.ToInt32(target, 16));
                        if (t == null) break;
                        if (!clearedLeds) { file.PanelLeds.Clear(); clearedLeds = true; }
                        file.PanelLeds.Add(new PanelLedEntry { Index = int.Parse(idx, CultureInfo.InvariantCulture), Pin = Pin.FromToken(pin), Target = t, Role = LedRoles[role] });
                        break;
                    }
                    case ["D", var a, var b, var cw]:
                        file.Dreieskive = new DreieskiveEntry { PinA = Pin.FromToken(a), PinB = Pin.FromToken(b), CwPolarity = Byte(cw) };
                        break;
                    case ["L", var idx, var pin]:
                        if (BoardName(idx) is { } ln) file.StatusLeds[ln] = new PinEntry { Pin = Pin.FromToken(pin) };
                        break;
                    case ["V", var idx, var pin]:
                        if (BoardName(idx) is { } vn) file.InverterEnables[vn] = new PinEntry { Pin = Pin.FromToken(pin) };
                        break;
                    case ["G", var idx, var red, var g1, var g2]:
                        if (BoardName(idx) is { } gn)
                            file.Signals[gn] = new SignalEntry { Red = Pin.FromToken(red), Green1 = Pin.FromToken(g1), Green2 = Pin.FromToken(g2) };
                        break;
                    case ["T", var idx, var pin, var activeHigh]:
                        if (BoardName(idx) is { } tn)
                            file.TrackDetections[tn] = new TrackDetectionEntry { Pin = Pin.FromToken(pin), ActiveHigh = activeHigh != "00" };
                        break;
                    default:
                        unreadable.Add(line);
                        break;
                }
            }
            catch (Exception e) when (e is FormatException or OverflowException) { unreadable.Add(line); }
        }
        return unreadable;
    }
}
