using static DrammenMJKConfig.ConfigInputHelpers;

namespace DrammenMJKConfig;

// The Config-mode commands that talk to the board directly: motor, signal
// and track detection scans, Test/Prod mode, EEPROM layout check, erase and
// restart. Every pin comes from boards.json or is discovered here; none is
// assumed to be on a given port or chip (PLAN_Phase3.md, section 3).
sealed class ConfigSession(IArduinoDevice arduino, PinIo io, SystemConfigStore store)
{
    // Real switch motors take several seconds to travel end-to-end (~5s
    // observed) -- needs real margin above that.
    const int FeedbackTimeoutMs = 10000;

    // -------------------------------------------------------------------------
    // EEPROM layout version (PLAN_Phase3.md, 3.5.2). The firmware only
    // reports a mismatch; the user decides here.
    // -------------------------------------------------------------------------
    public void CheckLayout()
    {
        if (arduino.Layout() is not { } layout || layout.Stored == layout.Expected) return;

        Console.WriteLine($"EEPROM layout is {layout.Stored:X4}, the firmware expects {layout.Expected:X4}.");
        Console.WriteLine("The firmware uses nothing from EEPROM until this is fixed (no bring-up, no runtime loop).");
        Console.WriteLine("No conversion exists for this change: erase, then upload hardware.json and rescan everything.");
        Console.Write("E = erase EEPROM now   any other key = leave it for now: ");
        char c = char.ToUpper(ReadKey());
        Console.WriteLine(c);
        if (c == 'E') Erase();
        Console.WriteLine();
    }

    void Erase()
    {
        Console.Write("Erasing EEPROM...");
        Console.WriteLine(arduino.EepromErase()
            ? " Done. Next: Hardware config (upload hardware.json), then the scans."
            : " Failed -- no response from Arduino.");
    }

    // -------------------------------------------------------------------------
    // Command 1: Motor scan -- drives each declared motor and finds its two
    // feedback contacts, on any chip in the hardware table.
    // -------------------------------------------------------------------------
    public void MotorScan()
    {
        Console.WriteLine();
        Console.WriteLine("--- Command 1: Motor Scan ---");
        Console.WriteLine("Drives each switch motor in turn and finds its feedback contacts. Watch the layout.");
        Console.WriteLine("Esc = abort at any point.");
        Console.WriteLine();

        if (PickBoard(BoardConfig.MotorBoards, "No board in boards.json declares motors.") is not { } board) return;
        if (store.Download() is not { } onBoard) return;
        if (!DeclareBoardFacts(board, onBoard)) return;
        // Only the picked board's chips: it can be scanned with nothing else
        // connected, and a fault elsewhere on the bus can't affect it.
        if (InputWatch.ForBoard(arduino, io, board.VAddrs, out var missing) is not { } watch)
        {
            Console.WriteLine($"  {board.Name} doesn't answer (or isn't in the hardware table) -- check the cable and power, upload hardware.json.");
            Console.WriteLine();
            return;
        }
        if (missing.Count > 0)
            Console.WriteLine($"{board.Name}: not answering or not in the hardware table, not watched: {string.Join(", ", missing.Select(v => $"0x{v:X2}"))}.");
        if (ChooseScope(board, onBoard) is not { } todo) { Console.WriteLine("Motor scan aborted."); Console.WriteLine(); return; }

        bool aborted = false;
        foreach (var sw in todo)
            if (!ScanSwitch(sw, watch)) { aborted = true; break; }

        Console.WriteLine(aborted ? "Motor scan aborted." : "Motor scan complete.");
        Console.WriteLine();
    }

    // Declared, not scanned: dreieskive pins, status LED, inverter enable.
    // Stored up front so EEPROM describes the board from the first scan on.
    // A dreieskive keeps its found CW direction if its pins didn't change.
    bool DeclareBoardFacts(Board board, SystemConfigFile onBoard)
    {
        var lines = new List<string>();
        DreieskiveEntry? drei = null;
        if (board.Dreieskive is { } d)
        {
            bool samePins = onBoard.Dreieskive.PinA == d.A && onBoard.Dreieskive.PinB == d.B;
            drei = new DreieskiveEntry { PinA = d.A, PinB = d.B, CwPolarity = samePins ? onBoard.Dreieskive.CwPolarity : null };
            lines.Add(SystemConfigJson.DreieskiveLine(drei));
        }
        if (board.StatusLed is { } led) lines.Add(SystemConfigJson.StatusLedLine(board, led));
        if (board.InverterEnable is { } inv) lines.Add(SystemConfigJson.InverterEnableLine(board, inv));
        if (lines.Count == 0) return true;

        bool ok = store.Store(lines, file =>
        {
            if (drei != null) file.Dreieskive = drei;
            if (board.StatusLed is { } l) file.StatusLeds[board.Name] = new PinEntry { Pin = l };
            if (board.InverterEnable is { } i) file.InverterEnables[board.Name] = new PinEntry { Pin = i };
        });
        if (ok) Console.WriteLine($"Declared from boards.json: {string.Join(", ", lines.Select(l => l[..1] switch { "D" => "dreieskive", "L" => "status LED", _ => "inverter enable" }))}.");
        Console.WriteLine();
        return ok;
    }

    // The switches to scan, or null to abort. Switches already in EEPROM
    // are kept (K) or cleared and rescanned (O) -- asked, not silently
    // skipped. Switches without declared motor pins can't be scanned.
    List<(BoardSwitch Switch, int Slot)>? ChooseScope(Board board, SystemConfigFile onBoard)
    {
        var all = BoardConfig.AllSwitchSlots().Where(s => s.Board == board).Select(s => (s.Switch, s.Slot)).ToList();
        foreach (var (sw, _) in all.Where(s => s.Switch.Motor == null))
            Console.WriteLine($"  {sw.Label}: no motor pins in boards.json -- skipped.");
        var scannable = all.Where(s => s.Switch.Motor != null).ToList();
        var configured = scannable.Where(s => onBoard.Switches.GetValueOrDefault(s.Switch.Label)?.IsConfigured == true).ToList();
        if (configured.Count == 0) return scannable;

        Console.WriteLine($"{configured.Count} switch(es) on {board.Name} already have EEPROM config:");
        foreach (var (sw, _) in configured)
            Console.WriteLine($"  {sw.Label} (motor {sw.Motor})");
        Console.WriteLine();
        Console.Write("K = keep existing, only scan what's new   O = overwrite all, rescan everything   Esc = abort: ");
        char choice = char.ToUpper(ReadChar(ch => char.ToUpper(ch) is 'K' or 'O' || ch == EscKey));
        Console.WriteLine(choice == EscKey ? "[Esc]" : choice.ToString());
        Console.WriteLine();
        if (choice == EscKey) return null;
        if (choice == 'K') return scannable.Except(configured).ToList();

        // 'O': clear this board's slots up front, so a switch skipped below
        // can't keep stale data from an earlier scan.
        bool cleared = store.Store(configured.Select(s => SystemConfigJson.ClearSwitchLine(s.Slot)).ToList(),
            file => { foreach (var (sw, _) in configured) file.Switches.Remove(sw.Label); });
        return cleared ? scannable : null;
    }

    // Drives one motor and finds its feedback pins, asking the operator where
    // it ended. Stores the result in EEPROM, then mirrors it. False = abort.
    //
    // RULE (site owner): never assume where a switch is or that it works both
    // ways. It may have just been mounted, sit between its ends, or fail in
    // one direction. So a move counts when ONE feedback contact closes (the
    // contact of the position reached; the other may not have been closed),
    // a retry drives the other way, and a switch that only works one way can
    // still be stored with the one contact found.
    bool ScanSwitch((BoardSwitch Switch, int Slot) target, InputWatch watch)
    {
        var (sw, slot) = target;
        var motor = sw.Motor!.Value;
        while (true)
        {
            Console.WriteLine($"Driving {sw.Label} (motor {motor})...");
            var baseline = watch.Snapshot();
            int motorChip = io.ReadChip(motor.Pin1.VAddr);
            if (baseline == null || motorChip < 0) { Console.WriteLine("  I2C error reading the chips. Aborting scan."); return false; }

            // Toggle away from where the motor is driven now, so each retry
            // goes the other way. A two-pin motor never driven (00) counts as low.
            bool fireState = !(motor.Level(motorChip) ?? false);
            if (!motor.Drive(io, fireState)) { Console.WriteLine("  I2C error driving the motor. Aborting scan."); return false; }

            var moved = watch.WaitForContact(baseline, FeedbackTimeoutMs, out var movedTrace);
            if (moved is not { Closed: [var reached] })
            {
                char c = Ask(moved == null
                    ? "  No feedback contact closed (timed out). Nothing installed here yet, or the switch is stuck in this direction."
                    : $"  Anomaly: {string.Join(", ", moved.Value.Closed)} closed at once -- expected one contact.", canStore: false, watch.Describe(movedTrace));
                if (c == '1') continue;
                return c != EscKey;
            }

            Console.WriteLine($"  Contact closed: {reached}.");
            Console.Write($"  Is {sw.Label} now at:  R = Rett   A = Avvik   (W = a different pens moved -- skip, fix boards.json   Esc = abort): ");
            char pos = char.ToUpper(ReadChar(ch => char.ToUpper(ch) is 'R' or 'A' or 'W' || ch == EscKey));
            Console.WriteLine(pos == EscKey ? "[Esc]" : pos.ToString());
            if (pos == EscKey) return false;
            if (pos == 'W') return true;

            // The move back finds the other contact -- and confirms the motor
            // really reverses.
            Console.WriteLine("  Driving back to find the opposite position's contact...");
            motor.Drive(io, !fireState);
            var back = watch.WaitForContact(moved.Value.Now, FeedbackTimeoutMs, out var backTrace);
            Pin? other = null;
            if (back is { Closed: [var found] } && found != reached)
            {
                other = found;
                Console.WriteLine($"  Contact closed: {other}.");
            }
            else
            {
                char c = Ask(back == null
                    ? "  No contact closed on the way back (timed out) -- the switch may be stuck in that direction."
                    : $"  Anomaly on the way back: {string.Join(", ", back.Value.Closed)} closed -- expected one other contact.", canStore: true, watch.Describe(backTrace));
                if (c == '1') continue;
                if (c != 'S') return c != EscKey;
            }

            var (polarity, rett, avvik) = FeedbackMapping(fireState, pos == 'R', reached, other);
            var entry = new SwitchEntry { Motor = motor, Polarity = polarity, Rett = rett, Avvik = avvik };
            if (!store.Store([SystemConfigJson.SwitchLine(slot, entry)], file => file.Switches[sw.Label] = entry))
                return false;

            Console.WriteLine($"  Stored: {sw.Label} -> motor={motor} pol={polarity} Rett={rett?.ToString() ?? "unknown"} Avvik={avvik?.ToString() ?? "unknown"}");
            if (other == null) Console.WriteLine("  Its feedback isn't used until a later scan finds both contacts; the motor can be driven.");
            Console.WriteLine();
            return true;
        }
    }

    // Prints `problem` and the feedback inputs read during the move (to find
    // a wiring fault), then asks what to do: '1' = retry (drives the other
    // way), '0' = skip this switch, 'S' = store what is known (only when
    // `canStore`), Esc = abort the scan.
    static char Ask(string problem, bool canStore, List<string> trace)
    {
        Console.WriteLine(problem);
        foreach (var line in trace) Console.WriteLine("  " + line);
        Console.Write($"  1 = retry (drives the other way)   0 = skip this switch   {(canStore ? "S = store the one contact found   " : "")}Esc = abort: ");
        char c = char.ToUpper(ReadChar(ch => ch is '1' or '0' || ch == EscKey || (canStore && char.ToUpper(ch) == 'S')));
        Console.WriteLine(c == EscKey ? "[Esc]" : c.ToString());
        return c;
    }

    // Maps the moves to the switch's polarity and feedback pins. `fireState`
    // is the motor level of the first move, `atRett` whether it ended at Rett;
    // `reached` is the contact that closed on that move and `other` the one
    // that closed on the way back (null if none did). Polarity = the motor
    // level that drives to Rett.
    internal static (int Polarity, Pin? Rett, Pin? Avvik) FeedbackMapping(bool fireState, bool atRett, Pin reached, Pin? other)
    {
        int polarity = (atRett ? fireState : !fireState) ? 1 : 0;
        return atRett ? (polarity, reached, other) : (polarity, other, reached);
    }

    // -------------------------------------------------------------------------
    // Command 2: Signal scan -- which declared lamp pin is which color. Lights
    // one at a time and asks; the last one is inferred.
    // -------------------------------------------------------------------------
    public void SignalScan()
    {
        Console.WriteLine();
        Console.WriteLine("--- Command 2: Signal Scan ---");
        Console.WriteLine("Lights each signal lamp in turn. Watch the signal to see which lights.");
        Console.WriteLine("Esc = abort at any point.");
        Console.WriteLine();

        if (PickBoard(BoardConfig.Boards.Where(b => b.Signal != null), "No board in boards.json declares a signal.") is not { } board) return;
        var pins = board.Signal!;
        Console.WriteLine($"Signal lamp pins (boards.json): {string.Join(", ", pins)}.");

        // Lamp check first: all lamps on at once (bulbs/wiring alive?).
        while (true)
        {
            Console.Write("S = scan colors   L = all lamps on   Esc = abort: ");
            char mode = char.ToUpper(ReadChar(ch => char.ToUpper(ch) is 'S' or 'L' || ch == EscKey));
            Console.WriteLine(mode == EscKey ? "[Esc]" : mode.ToString());
            if (mode == EscKey) { Console.WriteLine(); return; }
            if (mode == 'S') break;

            io.Write(pins.Select(p => (p, true)).ToArray());
            Console.Write("  All lamps on. Any key to turn them off: ");
            ReadChar(_ => true);
            io.Write(pins.Select(p => (p, false)).ToArray());
            Console.WriteLine("off.");
        }

        var remaining = new List<string> { "Green", "Red", "Green2" };
        var assignment = new Dictionary<string, Pin>();
        foreach (var pin in pins)
        {
            if (remaining.Count == 1)
            {
                assignment[remaining[0]] = pin;
                Console.WriteLine($"  {pin} must be {remaining[0]} (only one left).");
                break;
            }

            io.Write((pin, true));
            Console.WriteLine($"  {pin} lit.");
            Console.Write($"  Which color?  {string.Join("   ", remaining.Select((c, i) => $"{i + 1}={c}"))}  (or Esc to abort): ");
            char choice = ReadChar(ch => ch == EscKey || (ch >= '1' && ch <= '9' && (ch - '1') < remaining.Count));
            Console.WriteLine(choice == EscKey ? "[Esc]" : choice.ToString());
            io.Write((pin, false));
            if (choice == EscKey) { Console.WriteLine("Signal scan aborted."); Console.WriteLine(); return; }

            string color = remaining[choice - '1'];
            assignment[color] = pin;
            remaining.Remove(color);
        }

        var signal = new SignalEntry { Red = assignment["Red"], Green1 = assignment["Green"], Green2 = assignment["Green2"] };
        if (store.Store([SystemConfigJson.SignalLine(board, signal)], file => file.Signals[board.Name] = signal))
            Console.WriteLine($"Stored: Red={signal.Red} Green1={signal.Green1} Green2={signal.Green2}. Signal scan complete.");
        Console.WriteLine();
    }

    // -------------------------------------------------------------------------
    // Command 3: Track detection -- which level of the declared pin means a
    // train is there. Only the polarity needs a live, confirmed observation.
    // -------------------------------------------------------------------------
    public void TrackDetectionScan()
    {
        Console.WriteLine();
        Console.WriteLine("--- Command 3: Track Detection ---");
        Console.WriteLine("Reads the live pin and asks you to confirm what it means.");
        Console.WriteLine();

        if (PickBoard(BoardConfig.Boards.Where(b => b.TrackDetect != null), "No board in boards.json declares track detection.") is not { } board) return;
        var pin = board.TrackDetect!.Value;

        if (io.Read(pin) is not bool high) { Console.WriteLine($"  No response reading {pin}."); Console.WriteLine(); return; }
        Console.WriteLine($"  {pin} currently reads {(high ? "HIGH" : "LOW")}.");

        Console.Write("  Is there a train on the track right now?  Y/N (or Esc to abort): ");
        char present = char.ToUpper(ReadChar(ch => char.ToUpper(ch) is 'Y' or 'N' || ch == EscKey));
        if (present == EscKey) { Console.WriteLine("[Esc]"); Console.WriteLine(); return; }
        Console.WriteLine(present);

        var entry = new TrackDetectionEntry { Pin = pin, ActiveHigh = high == (present == 'Y') };
        if (store.Store([SystemConfigJson.TrackDetectionLine(board, entry)], file => file.TrackDetections[board.Name] = entry))
            Console.WriteLine($"Stored: {pin}, {(entry.ActiveHigh == true ? "HIGH" : "LOW")} = train present. Track detection complete.");
        Console.WriteLine();
    }

    // -------------------------------------------------------------------------
    // Test/Prod mode. Test (the default -- also a blank/erased board) never
    // lets the firmware touch the TWI peripheral, so a new install's wiring
    // can be characterized (I2CD, hand-probing) before anything drives the
    // bus. Switch to Prod once satisfied -- takes a reset to apply.
    // -------------------------------------------------------------------------
    public void ModeConfig()
    {
        Console.WriteLine();
        Console.WriteLine("--- Command M: Test/Prod Mode ---");

        bool? current = arduino.IsProdMode();
        Console.WriteLine(current switch
        {
            true => "Current mode: PROD (I2C active at boot).",
            false => "Current mode: TEST (I2C off at boot -- SDA/SCL are plain pulled-up inputs).",
            null => "Current mode: unknown -- no response from Arduino.",
        });
        Console.WriteLine();
        Console.WriteLine("  T = Test  -- safe: verify wiring first (Bench test -> I2C bus diagnostic).");
        Console.WriteLine("  P = Prod  -- fires up I2C at boot, same as normal operation.");
        Console.Write("Choice (Esc to leave unchanged): ");

        char choice = ReadChar(ch => ch == EscKey || char.ToUpper(ch) is 'T' or 'P');
        Console.WriteLine(choice == EscKey ? "[Esc]" : char.ToUpper(choice).ToString());
        if (choice == EscKey) { Console.WriteLine(); return; }

        bool wantProd = char.ToUpper(choice) == 'P';
        if (!arduino.SetMode(wantProd))
        {
            Console.WriteLine("  Failed — no response from Arduino.");
            Console.WriteLine();
            return;
        }
        Console.WriteLine($"  Stored ({(wantProd ? "PROD" : "TEST")}).");

        Console.Write("Reset now to apply? Y = yes, any other key = later: ");
        char resetNow = char.ToUpper(Console.ReadKey(intercept: true).KeyChar);
        Console.WriteLine(resetNow);
        if (resetNow == 'Y')
            Restart();
        else
            Console.WriteLine("  Not applied yet -- reset later (Config -> 4 -> A) when ready.");
        Console.WriteLine();
    }

    public void Restart()
    {
        arduino.SoftReset();
        Console.WriteLine("  Reset sent -- waiting for the board to restart...");
        Console.WriteLine();
        Console.WriteLine();
        // The reboot banner streams in asynchronously ('!' lines); without
        // this pause the menu redraws first and the banner lands under it.
        Thread.Sleep(1500);
        arduino.SetRuntime(false); // the reboot started the runtime loop again
        Console.WriteLine();
    }

    // Read-only: dumps the hardware and system tables and lists every record
    // that points at a missing chip, a wrong-direction pin, or an output pin
    // another record already drives.
    public void VerifyEeprom()
    {
        Console.WriteLine();
        Console.WriteLine("--- Verify EEPROM (read-only) ---");
        var chips = arduino.HardwareConfigDownload();
        var lines = arduino.SystemConfigDownload();
        if (chips == null || lines == null) { Console.WriteLine("Timeout or unreadable reply reading EEPROM from the Arduino."); Console.WriteLine(); return; }

        var problems = EepromCheck.Problems(chips, lines);
        foreach (string p in problems) Console.WriteLine($"  {p}");
        Console.WriteLine(problems.Count == 0
            ? $"EEPROM OK: {chips.Count} chip(s), {lines.Count} config record(s)."
            : $"{problems.Count} problem(s) found.");
        Console.WriteLine();
    }

    public void ResetConfig()
    {
        Console.WriteLine();
        Console.WriteLine("--- Command R: Reset Configuration ---");
        Console.WriteLine("WARNING: This erases ALL stored configuration from EEPROM (the Test/Prod mode is kept).");
        Console.WriteLine("Hardware table, switches, panel inputs and LEDs, dreieskive, status LEDs, signals, track detection.");
        Console.WriteLine();
        Console.Write("Type Y to confirm reset, any other key to cancel: ");
        char confirm = char.ToUpper(Console.ReadKey(intercept: true).KeyChar);
        Console.WriteLine(confirm);

        if (confirm != 'Y') { Console.WriteLine("Reset cancelled."); Console.WriteLine(); return; }
        Erase();
        Console.WriteLine();
    }
}
