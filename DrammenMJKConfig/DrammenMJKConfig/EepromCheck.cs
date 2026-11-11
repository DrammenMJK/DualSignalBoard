namespace DrammenMJKConfig;

// Read-only soundness check of the config in EEPROM, from one HWD and one
// SCD dump: every record must point at a chip in the hardware table, use pins
// that exist and have the direction the record needs (driven pins are
// outputs, read pins are inputs), and no output pin may be driven by two
// records. Any device may use any pin (PLAN_Phase3.md, 3.1). One line per
// problem; empty list = sound.
sealed class EepromCheck
{
    readonly Dictionary<byte, HardwareConfig.ResolvedChip> _chips = new();
    readonly Dictionary<int, string> _slotLabels = BoardConfig.AllSwitchSlots().ToDictionary(s => s.Slot, s => s.Switch.Label);
    readonly Dictionary<Pin, string> _outputs = new();
    readonly List<string> _problems = [];

    EepromCheck() { }

    public static List<string> Problems(IEnumerable<HardwareConfig.ResolvedChip> chips, IEnumerable<string> scdLines)
    {
        var check = new EepromCheck();
        check.CheckBoards(chips);
        foreach (string line in scdLines) check.CheckLine(line);
        return check._problems;
    }

    void CheckBoards(IEnumerable<HardwareConfig.ResolvedChip> chips)
    {
        var declared = BoardConfig.Boards.SelectMany(b => b.VAddrs).ToHashSet();
        foreach (var c in chips)
        {
            if (!_chips.TryAdd(c.VAddr, c)) _problems.Add($"Hardware table lists 0x{c.VAddr:X2} twice.");
            else if (!declared.Contains(c.VAddr)) _problems.Add($"Hardware table has 0x{c.VAddr:X2}, which no board in boards.json uses.");
        }
    }

    void CheckLine(string line)
    {
        string[] p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            switch (p)
            {
                case ["S", _, _, _, _, _, _]: CheckSwitch(p); break;
                case ["P", _, _, _, _, _, _]: CheckPanelInput(p); break;
                case ["Q", _, _, _, _]: CheckPanelLed(p); break;
                case ["D", var a, var b, var cw]:
                    Output(a, "Dreieskive pin A");
                    Output(b, "Dreieskive pin B");
                    if (cw is not ("00" or "01" or "FF")) _problems.Add($"Dreieskive: CW polarity {cw} must be 00 or 01.");
                    break;
                case ["L", var idx, var pin]: Output(pin, $"Status LED of {Board(idx)}"); break;
                case ["V", var idx, var pin]: Output(pin, $"Inverter enable of {Board(idx)}"); break;
                case ["G", var idx, var red, var g1, var g2]:
                    Output(red, $"Signal red of {Board(idx)}");
                    Output(g1, $"Signal green1 of {Board(idx)}");
                    Output(g2, $"Signal green2 of {Board(idx)}");
                    break;
                case ["T", var idx, var pin, var activeHigh]:
                    Input(pin, $"Track detection of {Board(idx)}");
                    if (activeHigh is not ("00" or "01")) _problems.Add($"Track detection of {Board(idx)}: active level {activeHigh} must be 00 or 01.");
                    break;
                default: _problems.Add($"Unreadable SCD line '{line}'."); break;
            }
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            _problems.Add($"Unreadable SCD line '{line}'.");
        }
    }

    string Board(string index)
    {
        int i = int.Parse(index);
        if (i < BoardConfig.Boards.Count) return BoardConfig.Boards[i].Name;
        _problems.Add($"Board number {i} has device data but boards.json has only {BoardConfig.Boards.Count} boards.");
        return $"board {i}";
    }

    // S <slot> <motor> <motor pin 2|FF> <pol> <rett> <avvik>
    void CheckSwitch(string[] p)
    {
        int slot = int.Parse(p[1]);
        if (!_slotLabels.TryGetValue(slot, out string? label)) { _problems.Add($"Switch slot {slot} has data but no switch in boards.json."); return; }
        string what = $"Switch {label}";
        if (Pin.FromToken(p[2]) is not { } motor) { _problems.Add($"{what}: motor pin {p[2]} is not set."); return; }
        CheckPin(motor, true, $"{what} motor");
        int pin2 = Convert.ToInt32(p[3], 16);
        if (pin2 != 0xFF) CheckPin(motor with { Index = pin2 }, true, $"{what} motor pin 2");
        if (p[4] is not ("00" or "01")) _problems.Add($"{what}: polarity {p[4]} must be 00 or 01.");
        Input(p[5], $"{what} Rett feedback");
        Input(p[6], $"{what} Avvik feedback");
        if (p[5] == p[6] && p[5] != Pin.NoToken) _problems.Add($"{what}: Rett and Avvik feedback use the same pin {p[5]}.");
    }

    // P <slot> <kind> <target> <pol> <primary> <secondary>
    void CheckPanelInput(string[] p)
    {
        int slot = int.Parse(p[1]);
        switch (p[2])
        {
            case "00":
                if (slot >= SystemConfigJson.DreieskiveSlot || !_slotLabels.TryGetValue(slot, out string? label)) { _problems.Add($"Panel input slot {slot} is a pens, but no switch in boards.json has that slot."); return; }
                if (Convert.ToInt32(p[3], 16) != slot) _problems.Add($"Panel input {label}: target slot {p[3]} must be its own slot {slot:X2}.");
                if (p[4] is not ("00" or "01")) _problems.Add($"Panel input {label}: polarity {p[4]} must be 00 or 01.");
                Input(p[5], $"Panel input {label}");
                break;
            case "01":
                if (slot != SystemConfigJson.DreieskiveSlot) _problems.Add($"Panel input slot {slot}: dreieskive belongs in slot {SystemConfigJson.DreieskiveSlot}.");
                Input(p[5], "Panel input dreieskive CW");
                Input(p[6], "Panel input dreieskive CCW");
                if (p[5] == p[6] && p[5] != Pin.NoToken) _problems.Add($"Panel input dreieskive: CW and CCW use the same pin {p[5]}.");
                break;
            case "02":
                if (slot != SystemConfigJson.AskGreenSlot) _problems.Add($"Panel input slot {slot}: green request belongs in slot {SystemConfigJson.AskGreenSlot}.");
                Input(p[5], "Panel input green request");
                break;
            default:
                _problems.Add($"Panel input slot {slot}: unknown kind {p[2]}.");
                break;
        }
    }

    // Q <idx> <pin> <target> <role>; role 0-1 = pens, 2-4 = signal.
    void CheckPanelLed(string[] p)
    {
        string what = $"Panel LED #{p[1]}";
        int role = Convert.ToInt32(p[4], 16);
        if (role >= SystemConfigJson.LedRoles.Length) { _problems.Add($"{what}: unknown role {p[4]}."); return; }
        bool forSignal = role >= 2;
        if (forSignal != (p[3] == "FF") || (!forSignal && !_slotLabels.ContainsKey(Convert.ToInt32(p[3], 16))))
            _problems.Add($"{what}: target {p[3]} does not fit role {SystemConfigJson.LedRoles[role]}.");
        Output(p[2], what);
    }

    void Output(string token, string what)
    {
        if (Pin.FromToken(token) is { } pin) CheckPin(pin, true, what);
    }

    void Input(string token, string what)
    {
        if (Pin.FromToken(token) is { } pin) CheckPin(pin, false, what);
    }

    // The pin must be on a known chip, in range, with the direction the
    // record needs. Each output pin may be claimed only once.
    void CheckPin(Pin pin, bool output, string what)
    {
        if (!_chips.TryGetValue(pin.VAddr, out var chip)) { _problems.Add($"{what}: chip 0x{pin.VAddr:X2} is not in the hardware table."); return; }
        if (pin.Index is < 0 or > 15) { _problems.Add($"{what}: pin {pin.Index} does not exist."); return; }

        int iodir = chip.IodirA | (chip.IodirB << 8);
        bool isInput = pin.IsHighIn(iodir);
        if (isInput == output) _problems.Add($"{what}: {pin} is an {(isInput ? "input" : "output")} in the hardware table.");
        if (output && !_outputs.TryAdd(pin, what)) _problems.Add($"{what}: {pin} is already driven by {_outputs[pin]}.");
    }
}
