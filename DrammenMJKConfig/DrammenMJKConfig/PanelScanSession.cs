using static DrammenMJKConfig.ConfigInputHelpers;

namespace DrammenMJKConfig;

// Panel scans -- the panel side of a stillverk, on any board with
// "panel": true in boards.json:
//   LED scan:    lights every output pin of the board in turn; the operator
//                says which pens it belongs to (Rett/Avvik), or that it's a
//                signal lamp (Red/Green1/Green2), or unused. Pins the board
//                declares for a device (motors, signal, status LED, inverter
//                enable) are never lit -- one could be a motor.
//   Switch scan: the operator flips a panel switch / presses the button; the
//                changed input pin is detected and the operator says what it
//                controls (a pens, dreieskive CW/CCW, or the green request).
// Which pins are outputs/inputs is read live from the chips' IODIR, so
// hardware.json must have been uploaded first. Results go to EEPROM and
// SystemConfig.json (panelLeds / svbSwitches).
sealed class PanelScanSession(PinIo io, SystemConfigStore store)
{
    // Picks a pens in two steps -- board, then a pens on it -- so any number
    // of boards/pens fits, and a panel can drive LEDs for pens on another
    // SVB's boards. The board step is skipped when only one board has a pens
    // to offer. `mark` decorates a label (e.g. * = already configured). Null on Esc.
    internal static string? PickPens(Func<string, bool>? allowed = null, Func<string, string>? mark = null)
    {
        var boards = BoardConfig.Boards
            .Select(b => (b.Name, Labels: b.Switches.Select(w => w.Label).Where(allowed ?? (_ => true)).ToList()))
            .Where(g => g.Labels.Count > 0)
            .ToList();
        if (boards.Count == 0) { Console.WriteLine("  No pens to pick."); return null; }

        var board = boards[0];
        if (boards.Count > 1)
        {
            Console.Write("  Board:  " + string.Join("  ", boards.Select((g, i) => $"{ZeroBasedKeys[i]}={g.Name}")) + "  (Esc = cancel): ");
            int i = ReadKeyIndex(boards.Count);
            if (i < 0) return null;
            board = boards[i];
        }
        Console.Write($"  Pens on {board.Name}:  " + string.Join("  ", board.Labels.Select((l, i) => $"{ZeroBasedKeys[i]}={(mark ?? (x => x))(l)}")) + "  (Esc = cancel): ");
        int p = ReadKeyIndex(board.Labels.Count);
        return p < 0 ? null : board.Labels[p];
    }

    // Panel tables as the Arduino holds them (EEPROM is the source of truth).
    internal SystemConfigFile? ReadPanel() => store.Download();

    // Sends `lines` to the Arduino and mirrors the panel tables into SystemConfig.json.
    internal void Store(SystemConfigFile panel, List<string> lines)
    {
        if (store.Store(lines, file => { file.SvbSwitches = panel.SvbSwitches; file.PanelLeds = panel.PanelLeds; }))
            Console.WriteLine("  Stored (Arduino + SystemConfig.json).");
    }

    // Asks what an LED is. False on Esc; target null = unused/nothing lit.
    internal static bool AskLedTarget(out string? target, out string? role)
    {
        target = role = null;
        while (true)
        {
            Console.Write("  Which?  (P = pens, S = signal lamp, 0 = nothing lit/unused, Esc = abort): ");
            char c = char.ToUpper(ReadChar(ch => ch == EscKey || ch == '0' || char.ToUpper(ch) is 'P' or 'S'));
            Console.WriteLine(c == EscKey ? "[Esc]" : c.ToString());
            if (c == EscKey) return false;
            if (c == '0') return true;
            if (c == 'S')
            {
                Console.Write("  Signal lamp:  R = Red   1 = Green1   2 = Green2: ");
                char s = char.ToUpper(ReadChar(ch => char.ToUpper(ch) is 'R' || ch is '1' or '2'));
                Console.WriteLine(s);
                target = SystemConfigJson.SignalTarget;
                role = s switch { 'R' => "red", '1' => "green1", _ => "green2" };
                return true;
            }
            if (PickPens() is not { } label) continue; // Esc in the picker = ask again
            Console.Write($"  {label}:  R = Rett   A = Avvik: ");
            char r = char.ToUpper(ReadChar(ch => char.ToUpper(ch) is 'R' or 'A'));
            Console.WriteLine(r);
            target = label;
            role = r == 'R' ? "rett" : "avvik";
            return true;
        }
    }

    internal static Board? PickPanelBoard() =>
        PickBoard(BoardConfig.PanelBoards, "No board in boards.json has \"panel\": true.");

    // The board's input pins, or its output pins minus the ones its declared
    // devices drive -- from the chips that answer. Chips that don't are
    // reported and left out. Null (with a message) if none answers.
    internal List<Pin>? Pins(Board board, bool inputs)
    {
        var pins = io.PinsOf(board.VAddrs, inputs, out var missing);
        if (missing.Count == board.VAddrs.Count) { Console.WriteLine($"  {board.Name} doesn't answer -- check the cable and power."); return null; }
        if (missing.Count > 0) Console.WriteLine($"  Not answering, left out: {PinIo.Chips(missing)}.");
        return inputs ? pins : pins.Except(board.DeclaredOutputs).ToList();
    }

    // Pin level that lights (or darkens) a panel LED. Panel LEDs are active-low: on = low.
    internal static bool LedLevel(bool lit) => !lit;

    // One panel input as a table row: key, pin(s), and Rett level.
    internal static string FormatInput(string key, SvbSwitchEntry e) => key == SystemConfigJson.Dreieskive
        ? $"{key,-10} CW={e.PinCw?.ToString() ?? "?"}  CCW={e.PinCcw?.ToString() ?? "?"}"
        : $"{key,-10} {e.Pin}" + (e.Polarity is int p ? $"  Rett = {(p == 1 ? "High" : "Low")}" : "");

    // -------------------------------------------------------------------------
    // Step 1: panel LED scan
    // -------------------------------------------------------------------------
    public void LedScan()
    {
        Console.WriteLine();
        Console.WriteLine("--- Panel LED scan ---");
        Console.WriteLine("Lights each output pin of the panel in turn -- say what the lit LED is.");
        Console.WriteLine();

        if (PickPanelBoard() is not { } board) return;
        if (Pins(board, inputs: false) is not { } outputs) return;
        if (outputs.Count == 0) { Console.WriteLine("  No output pins (other than declared devices) -- upload hardware.json first?"); return; }

        if (ReadPanel() is not { } panel) return;
        bool OnThisBoard(PanelLedEntry l) => l.Pin is { } p && board.VAddrs.Contains(p.VAddr);

        // Resume: LEDs this board already has can be kept and their pins skipped.
        var leds = new List<PanelLedEntry>();
        int existing = panel.PanelLeds.Count(OnThisBoard);
        if (existing > 0)
        {
            Console.Write($"{existing} LED(s) on this board are already configured.  K = keep them, scan only the rest   O = start over   Esc = cancel: ");
            char k = char.ToUpper(ReadChar(ch => ch == EscKey || char.ToUpper(ch) is 'K' or 'O'));
            Console.WriteLine(k == EscKey ? "[Esc]" : k.ToString());
            if (k == EscKey) { Console.WriteLine(); return; }
            if (k == 'K') leds.AddRange(panel.PanelLeds.Where(OnThisBoard));
        }
        var done = leds.Select(l => l.Pin).ToHashSet();
        var todo = outputs.Where(p => !done.Contains(p)).ToList();
        Console.WriteLine($"{todo.Count} output pin(s) to go. Pins answered 0 (unused) aren't stored, so a resumed scan asks them again.");

        // Boot leaves the outputs at 0, which lights every active-low LED -- start dark.
        io.Write(outputs.Select(p => (p, LedLevel(lit: false))).ToArray());

        bool stopped = false;
        foreach (var pin in todo)
        {
            io.Write((pin, LedLevel(lit: true)));
            Console.WriteLine();
            Console.WriteLine($"  {pin} lit.");
            bool answered = AskLedTarget(out string? target, out string? role);
            io.Write((pin, LedLevel(lit: false)));

            if (!answered) { stopped = true; break; }
            if (target != null) leds.Add(new PanelLedEntry { Pin = pin, Target = target, Role = role });
        }

        if (stopped)
        {
            Console.Write($"Stopped. Store the {leds.Count} LED(s) so far, to continue later with K?  Y/N: ");
            char y = char.ToUpper(ReadChar(ch => char.ToUpper(ch) is 'Y' or 'N'));
            Console.WriteLine(y);
            if (y == 'N') { Console.WriteLine("Nothing stored."); Console.WriteLine(); return; }
        }

        Console.WriteLine();
        Console.WriteLine($"{leds.Count} LED(s) on this board:");
        foreach (var g in leds.GroupBy(l => l.Target))
            Console.WriteLine($"  {g.Key,-7} " + string.Join("  ", g.Select(l => $"{l.Role}={l.Pin}")));

        // Only this board's LEDs are replaced -- other panel boards' stay.
        panel.PanelLeds = panel.PanelLeds.Where(l => !OnThisBoard(l)).Concat(leds).ToList();
        Store(panel, SystemConfigJson.PanelLedLines(panel.PanelLeds));
        Console.WriteLine();
    }

    // -------------------------------------------------------------------------
    // Step 2: panel switch scan
    // -------------------------------------------------------------------------
    public void SwitchScan()
    {
        Console.WriteLine();
        Console.WriteLine("--- Panel switch scan ---");
        Console.WriteLine("Flip one panel switch (or press the button) at a time -- the changed input is detected.");
        Console.WriteLine("Dreieskive: move it from the middle to CW, back to the middle, then to CCW.");
        Console.WriteLine();

        if (PickPanelBoard() is not { } board) return;
        if (Pins(board, inputs: true) is not { } inputs) return;
        if (inputs.Count == 0) { Console.WriteLine("  No input pins -- upload hardware.json first?"); return; }

        // Only input pins count as a change (LEDs on the same chip never do).
        var watch = new InputWatch(io, inputs.GroupBy(p => p.VAddr)
            .ToDictionary(g => g.Key, g => (ushort)g.Aggregate(0, (m, p) => m | p.Mask)));

        if (ReadPanel() is not { } panel) return;
        // The table holds every panel's inputs: list only the ones on this board.
        var onBoard = panel.SvbSwitches.Where(kv => kv.Value.Pins.Any(p => board.VAddrs.Contains(p.VAddr))).Select(kv => kv.Key).ToList();
        Console.WriteLine(onBoard.Count > 0
            ? $"Already configured on {board.Name} (kept unless reassigned): {string.Join(", ", onBoard)}"
            : $"No switches configured on {board.Name} yet.");

        // Which key (if any) already uses this input pin.
        string? Owner(Pin pin) => panel.SvbSwitches.FirstOrDefault(kv => kv.Value.Pins.Contains(pin)).Key;

        var found = new Dictionary<string, SvbSwitchEntry>();
        var cleared = new List<string>();

        while (true)
        {
            var baseline = watch.Snapshot();
            if (baseline == null) { Console.WriteLine("  I2C error reading inputs."); return; }

            Console.Write("Waiting for a panel input to change (Esc = done)... ");
            while (Console.KeyAvailable) Console.ReadKey(intercept: true);
            Dictionary<byte, int>? now = null, last = null;
            bool done = false;
            while (true)
            {
                if (Console.KeyAvailable && Console.ReadKey(intercept: true).Key == ConsoleKey.Escape) { done = true; break; }
                now = watch.Snapshot();
                // Changed AND the same on two reads in a row -- rides out contact bounce.
                if (now != null && last != null && watch.Changes(baseline, now).Count > 0 && watch.Changes(last, now).Count == 0) break;
                last = now;
                Thread.Sleep(50);
            }
            if (done) { Console.WriteLine("[Esc]"); break; }

            var changed = watch.Changes(baseline, now!);
            Console.WriteLine();
            if (changed.Count != 1)
            {
                Console.WriteLine($"  {changed.Count} inputs changed at once ({string.Join(", ", changed.Select(c => c.Pin))}) -- one at a time, please.");
                Thread.Sleep(300);
                continue;
            }

            var (pin, high) = changed[0];
            int level = high ? 1 : 0;
            string? owner = Owner(pin);
            Console.WriteLine($"  {pin} changed to {(high ? "High" : "Low")}{(owner != null ? $"  (currently: {owner})" : "")}.");
            Console.Write("  What is it?  (P = pens, C = dreieskive CW, W = dreieskive CCW, G = green request, 0 = ignore): ");
            char c = char.ToUpper(ReadChar(ch => ch == '0' || char.ToUpper(ch) is 'P' or 'C' or 'W' or 'G'));
            Console.WriteLine(c);

            // Pens already assigned get a * in the picker. Esc there = ignore this input.
            string? label = c == 'P' ? PickPens(mark: l => panel.SvbSwitches.ContainsKey(l) ? l + "*" : l) : null;
            if (c == 'P' && label == null) c = '0';

            // Reassigning a pin moves it: the key that had it loses it.
            if (c != '0' && owner != null && owner != SystemConfigJson.Dreieskive)
            {
                panel.SvbSwitches.Remove(owner);
                found.Remove(owner);
                cleared.Add(owner);
            }

            if (label != null)
            {
                Console.Write($"  Is the {label} panel switch now at Rett or Avvik?  R/A: ");
                char r = char.ToUpper(ReadChar(ch => char.ToUpper(ch) is 'R' or 'A'));
                Console.WriteLine(r);
                // Polarity = the input level that means Rett.
                found[label] = new SvbSwitchEntry { Pin = pin, Polarity = r == 'R' ? level : 1 - level };
            }
            else if (c is 'C' or 'W')
            {
                // Builds on a stored half (e.g. CW done before a restart). CW and
                // CCW may be on different chips.
                var d = panel.SvbSwitches.TryGetValue(SystemConfigJson.Dreieskive, out var e) ? e : new SvbSwitchEntry();
                if (c == 'C') d.PinCw = pin; else d.PinCcw = pin;
                found[SystemConfigJson.Dreieskive] = d;
            }
            else if (c == 'G')
            {
                found[SystemConfigJson.AskGreen] = new SvbSwitchEntry { Pin = pin };
            }
            foreach (var (key, entry) in found) { panel.SvbSwitches[key] = entry; cleared.Remove(key); }
            // Let a released button / the operator's hand settle before the next baseline.
            Thread.Sleep(300);
        }

        if (found.Count == 0) { Console.WriteLine("Nothing assigned -- nothing stored."); Console.WriteLine(); return; }

        Console.WriteLine();
        Console.WriteLine($"Assigned {found.Count} input(s):");
        foreach (var (key, e) in found)
            Console.WriteLine("  " + FormatInput(key, e));

        // Only what changed this run is sent; everything else stays as stored.
        var lines = SystemConfigJson.SvbSwitchLines(found);
        lines.AddRange(cleared.Distinct().Select(SystemConfigJson.ClearSvbSwitchLine));
        Store(panel, lines);
        Console.WriteLine();
    }
}
