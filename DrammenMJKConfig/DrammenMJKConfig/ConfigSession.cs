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
    // Command 1: Motor scan -- drives each declared motor, asks which switch
    // moved, and finds its two feedback contacts, on any chip in the hardware
    // table.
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
        if (ChooseScope(board, onBoard) is not { } scope) { Console.WriteLine("Motor scan aborted."); Console.WriteLine(); return; }
        var (motors, free) = scope;

        bool aborted = false;
        foreach (var motor in motors)
        {
            if (free.Count == 0) { Console.WriteLine($"Every switch on {board.Name} has a motor; not driving the rest."); break; }
            if (!ScanMotor(motor, free, watch)) { aborted = true; break; }
        }
        if (!aborted && free.Count > 0)
            Console.WriteLine($"No motor found for: {string.Join(", ", free.Select(s => s.Switch.Label))}.");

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

    // What to scan, or null to abort: the declared motors no switch uses yet,
    // and the switches still without a motor. Switches already in EEPROM are
    // kept (K) or cleared and rescanned (O) -- asked, not silently skipped.
    (List<MotorPins> Motors, List<(BoardSwitch Switch, int Slot)> Free)? ChooseScope(Board board, SystemConfigFile onBoard)
    {
        var all = BoardConfig.AllSwitchSlots().Where(s => s.Board == board).Select(s => (s.Switch, s.Slot)).ToList();
        var configured = all.Where(s => onBoard.Switches.GetValueOrDefault(s.Switch.Label)?.IsConfigured == true).ToList();
        if (configured.Count == 0) return (board.DeclaredMotors.ToList(), all);

        Console.WriteLine($"{configured.Count} switch(es) on {board.Name} already have EEPROM config:");
        foreach (var (sw, _) in configured)
            Console.WriteLine($"  {sw.Label} (motor {onBoard.Switches[sw.Label].Motor})");
        Console.WriteLine();
        Console.Write("K = keep existing, only scan what's new   O = overwrite all, rescan everything   Esc = abort: ");
        char choice = char.ToUpper(ReadChar(ch => char.ToUpper(ch) is 'K' or 'O' || ch == EscKey));
        Console.WriteLine(choice == EscKey ? "[Esc]" : choice.ToString());
        Console.WriteLine();
        if (choice == EscKey) return null;
        if (choice == 'K')
        {
            var used = configured.Select(s => onBoard.Switches[s.Switch.Label].Motor).ToHashSet();
            return (board.DeclaredMotors.Where(m => !used.Contains(m)).ToList(), all.Except(configured).ToList());
        }

        // 'O': clear this board's slots up front, so a switch no motor is
        // found for below can't keep stale data from an earlier scan.
        bool cleared = store.Store(configured.Select(s => SystemConfigJson.ClearSwitchLine(s.Slot)).ToList(),
            file => { foreach (var (sw, _) in configured) file.Switches.Remove(sw.Label); });
        return cleared ? (board.DeclaredMotors.ToList(), all) : null;
    }

    // Drives one motor and asks the operator which pens moved, by its label:
    // boards.json lists the board's motor pins, not which pens each drives.
    // Then checks the feedback. With a contact: asks Rett/Avvik and drives
    // back for the other contact. Without one: a wiring fault, most likely,
    // but the motor pins are still known and stored for that pens. Stores in
    // EEPROM, mirrors it, and takes the pens out of `free`. False = abort.
    //
    // RULE (site owner): never assume where a switch is or that it works both
    // ways. It may have just been mounted, sit between its ends, or fail in
    // one direction. So a move counts when ONE feedback contact closes (the
    // contact of the position reached; the other may not have been closed),
    // a retry drives the other way, and a switch that only works one way can
    // still be stored with the one contact found.
    bool ScanMotor(MotorPins motor, List<(BoardSwitch Switch, int Slot)> free, InputWatch watch)
    {
        while (true)
        {
            Console.WriteLine($"Driving motor {motor}...");
            var baseline = watch.Snapshot();
            int motorChip = io.ReadChip(motor.Pin1.VAddr);
            if (baseline == null || motorChip < 0) { Console.WriteLine("  I2C error reading the chips. Aborting scan."); return false; }

            // Toggle away from where the motor is driven now, so each retry
            // goes the other way. A two-pin motor never driven (00) counts as low.
            bool fireState = !(motor.Level(motorChip) ?? false);
            if (!motor.Drive(io, fireState)) { Console.WriteLine("  I2C error driving the motor. Aborting scan."); return false; }

            char pick = AskWhichPensMoved(free, out var target);
            if (pick == EscKey) return false;
            if (pick == '0') return true;
            if (pick == 'R') continue; // drives the other way, to watch it move again
            var (sw, slot) = target;

            // Returns at once if the contact closed while the operator answered.
            var moved = watch.WaitForContact(baseline, FeedbackTimeoutMs, out var movedTrace);
            if (moved is not { Closed: [var reached] })
            {
                char c = Ask(moved == null
                    ? $"  No feedback contact closed (timed out) -- wiring fault on {sw.Label}'s feedback, most likely."
                    : $"  Anomaly: {string.Join(", ", moved.Value.Closed)} closed at once -- expected one contact.",
                    $"S = store {sw.Label} with motor {motor}, no feedback", watch.Describe(movedTrace));
                if (c == '1') continue;
                if (c != 'S') return c != EscKey;
                // The operator sees where it ended: polarity makes the motor
                // drivable while the feedback wiring is fixed.
                if (AskPosition(sw) is not bool rettNoFeedback) return false;
                return Store(sw, slot, new SwitchEntry { Motor = motor, Polarity = PolarityOf(fireState, rettNoFeedback) });
            }

            Console.WriteLine($"  Contact closed: {reached}.");
            if (AskPosition(sw) is not bool atRett) return false;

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
                    : $"  Anomaly on the way back: {string.Join(", ", back.Value.Closed)} closed -- expected one other contact.",
                    "S = store the one contact found", watch.Describe(backTrace));
                if (c == '1') continue;
                if (c != 'S') return c != EscKey;
            }

            var (polarity, rett, avvik) = FeedbackMapping(fireState, atRett, reached, other);
            return Store(sw, slot, new SwitchEntry { Motor = motor, Polarity = polarity, Rett = rett, Avvik = avvik });
        }

        bool Store(BoardSwitch sw, int slot, SwitchEntry entry)
        {
            if (!store.Store([SystemConfigJson.SwitchLine(slot, entry)], file => file.Switches[sw.Label] = entry))
                return false;
            free.Remove((sw, slot));
            Console.WriteLine($"  Stored: {sw.Label} -> motor={entry.Motor} pol={entry.Polarity?.ToString() ?? "unknown"} Rett={entry.Rett?.ToString() ?? "unknown"} Avvik={entry.Avvik?.ToString() ?? "unknown"}");
            if (entry.Rett == null || entry.Avvik == null)
                Console.WriteLine("  Its feedback isn't used until a later scan finds both contacts.");
            Console.WriteLine();
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // Feedback scan -- for a switch whose motor is already stored: moves it
    // both ways and stores only its feedback contacts. Motor and polarity stay
    // as they are, so nothing is asked about which switch moved or where to.
    // -------------------------------------------------------------------------
    public void FeedbackScan()
    {
        Console.WriteLine();
        Console.WriteLine("--- Feedback scan (motor already known) ---");
        Console.WriteLine("Moves one switch both ways and finds its feedback contacts. Motor and direction are kept.");
        if (store.Download() is not { } onBoard) return;

        bool Drivable(string l) => onBoard.Switches.GetValueOrDefault(l) is { Motor: not null, Polarity: not null };
        bool Complete(string l) => onBoard.Switches[l] is { Rett: not null, Avvik: not null };
        Console.WriteLine("* = feedback missing or incomplete.");
        if (PanelScanSession.PickPens(Drivable, l => Complete(l) ? l : l + "*") is not { } label) { Console.WriteLine(); return; }

        var (board, sw, slot) = BoardConfig.AllSwitchSlots().First(s => s.Switch.Label == label);
        var entry = onBoard.Switches[label];
        if (InputWatch.ForBoard(arduino, io, board.VAddrs, out var missing) is not { } watch)
        {
            Console.WriteLine($"  {board.Name} doesn't answer (or isn't in the hardware table) -- check the cable and power, upload hardware.json.");
            Console.WriteLine();
            return;
        }
        if (missing.Count > 0)
            Console.WriteLine($"{board.Name}: not answering or not in the hardware table, not watched: {string.Join(", ", missing.Select(v => $"0x{v:X2}"))}.");

        if (FindFeedback(sw, entry, watch) is not { } found)
        {
            Console.WriteLine($"  Nothing stored: {label} keeps Rett={entry.Rett?.ToString() ?? "-"} Avvik={entry.Avvik?.ToString() ?? "-"}.");
            Console.WriteLine();
            return;
        }

        foreach (var (other, e) in onBoard.Switches.Where(kv => kv.Key != label))
            foreach (var pin in new[] { found.Rett, found.Avvik }.OfType<Pin>().Where(p => p == e.Rett || p == e.Avvik))
                Console.WriteLine($"  WARNING: {pin} is also {other}'s feedback -- one of the two is wrong.");

        if (store.Store([SystemConfigJson.SwitchLine(slot, found)], file => file.Switches[label] = found))
        {
            Console.WriteLine($"  Stored: {label} -> Rett={found.Rett?.ToString() ?? "unknown"} Avvik={found.Avvik?.ToString() ?? "unknown"} (motor {found.Motor} unchanged).");
            if (found.Rett == null || found.Avvik == null)
                Console.WriteLine("  Its feedback isn't used until a later scan finds both contacts.");
        }
        Console.WriteLine();
    }

    // The entry with the contacts found, or null to store nothing. Same rule
    // as ScanMotor: start position unknown, one closing contact is a move, a
    // retry drives the other way, one contact alone can be stored.
    internal SwitchEntry? FindFeedback(BoardSwitch sw, SwitchEntry entry, InputWatch watch)
    {
        var motor = entry.Motor!.Value;
        bool rettLevel = entry.Polarity == 1;
        string Side(bool level) => level == rettLevel ? "Rett" : "Avvik";
        while (true)
        {
            var baseline = watch.Snapshot();
            int motorChip = io.ReadChip(motor.Pin1.VAddr);
            if (baseline == null || motorChip < 0) { Console.WriteLine("  I2C error reading the chips."); return null; }

            bool level = !(motor.Level(motorChip) ?? false);
            Console.WriteLine($"  Driving {sw.Label} ({motor}) to {Side(level)}...");
            if (!motor.Drive(io, level)) { Console.WriteLine("  I2C error driving the motor."); return null; }
            var moved = watch.WaitForContact(baseline, FeedbackTimeoutMs, out var movedTrace);
            if (moved is not { Closed: [var reached] })
            {
                if (AskRetry(moved == null
                    ? $"  No feedback contact closed at {Side(level)} (timed out)."
                    : $"  Anomaly: {string.Join(", ", moved.Value.Closed)} closed at once -- expected one contact.",
                    null, watch.Describe(movedTrace)) == '1') continue;
                return null;
            }
            Console.WriteLine($"  {Side(level)} contact: {reached}.");

            Console.WriteLine($"  Driving {sw.Label} to {Side(!level)}...");
            if (!motor.Drive(io, !level)) { Console.WriteLine("  I2C error driving the motor."); return null; }
            var back = watch.WaitForContact(moved.Value.Now, FeedbackTimeoutMs, out var backTrace);
            Pin? other = null;
            if (back is { Closed: [var found] } && found != reached)
            {
                other = found;
                Console.WriteLine($"  {Side(!level)} contact: {other}.");
            }
            else
            {
                char c = AskRetry(back == null
                    ? $"  No contact closed at {Side(!level)} (timed out)."
                    : $"  Anomaly on the way to {Side(!level)}: {string.Join(", ", back.Value.Closed)} closed -- expected one other contact.",
                    $"S = store only the {Side(level)} contact", watch.Describe(backTrace));
                if (c == '1') continue;
                if (c != 'S') return null;
            }

            var (polarity, rett, avvik) = FeedbackMapping(level, level == rettLevel, reached, other);
            return new SwitchEntry { Motor = motor, Polarity = polarity, Rett = rett, Avvik = avvik };
        }
    }

    // Prints `problem` and the inputs read during the move, then asks:
    // '1' = retry, 'S' = `storeText` (if there is something to store), Esc = stop.
    static char AskRetry(string problem, string? storeText, List<string> trace)
    {
        Console.WriteLine(problem);
        foreach (var line in trace) Console.WriteLine("  " + line);
        Console.Write($"  1 = retry (drives the other way)   {(storeText == null ? "" : storeText + "   ")}Esc = stop, store nothing: ");
        char c = char.ToUpper(ReadChar(ch => ch == '1' || ch == EscKey || (storeText != null && char.ToUpper(ch) == 'S')));
        Console.WriteLine(c == EscKey ? "[Esc]" : c.ToString());
        return c;
    }

    // True = Rett, false = Avvik, null = Esc (abort).
    static bool? AskPosition(BoardSwitch sw)
    {
        Console.Write($"  Is {sw.Label} now at:  R = Rett   A = Avvik   (Esc = abort): ");
        char pos = char.ToUpper(ReadChar(ch => char.ToUpper(ch) is 'R' or 'A' || ch == EscKey));
        Console.WriteLine(pos == EscKey ? "[Esc]" : pos.ToString());
        return pos == EscKey ? null : pos == 'R';
    }

    // Lists the pens still without a motor and returns the key pressed:
    // '1'-'9' (`target` set), '0' = none of them / skip this motor,
    // 'R' = repeat, Esc = abort.
    static char AskWhichPensMoved(List<(BoardSwitch Switch, int Slot)> free, out (BoardSwitch Switch, int Slot) target)
    {
        var choices = free.Take(9).ToList(); // single-key 1-9
        Console.WriteLine("  Which pens moved?");
        for (int i = 0; i < choices.Count; i++)
            Console.WriteLine($"    {i + 1}) {choices[i].Switch.Label}");
        Console.Write("  Choice (0 = none / skip this motor, R = repeat, Esc = abort): ");
        char pick = char.ToUpper(ReadChar(ch => ch == '0' || ch == EscKey || char.ToUpper(ch) == 'R' || (ch >= '1' && ch - '1' < choices.Count)));
        Console.WriteLine(pick == EscKey ? "[Esc]" : pick.ToString());
        target = pick is >= '1' and <= '9' ? choices[pick - '1'] : default;
        return pick;
    }

    // Prints `problem` and the feedback inputs read during the move (to find
    // a wiring fault), then asks what to do: '1' = retry (drives the other
    // way), '0' = skip this motor, 'S' = `storeText`, Esc = abort the scan.
    static char Ask(string problem, string storeText, List<string> trace)
    {
        Console.WriteLine(problem);
        foreach (var line in trace) Console.WriteLine("  " + line);
        Console.Write($"  1 = retry (drives the other way)   0 = skip this motor   {storeText}   Esc = abort: ");
        char c = char.ToUpper(ReadChar(ch => ch is '1' or '0' || ch == EscKey || char.ToUpper(ch) == 'S'));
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
        int polarity = PolarityOf(fireState, atRett);
        return atRett ? (polarity, reached, other) : (polarity, other, reached);
    }

    // The motor level that drives to Rett, from the level of the first move
    // and whether that move ended at Rett.
    static int PolarityOf(bool fireState, bool atRett) => (atRett ? fireState : !fireState) ? 1 : 0;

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
