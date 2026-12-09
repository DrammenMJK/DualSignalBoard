using static DrammenMJKConfig.ConfigInputHelpers;

namespace DrammenMJKConfig;

// Operate a board: pick it first, then Motors, Signals, Status Light, Motor
// Pin Test, Input Test, Track Detection, or Dreieskive (each shown only when
// the board declares that hardware), then loop within that section. Motors
// drive the motor pin(s) and never wait for feedback -- feedback (SR) is only
// displayed, the same split as the runtime (see chatlogs/stillverk.chatlog.md,
// "Motor drive vs feedback"). Every pin comes from boards.json or the board's
// EEPROM config; none is assumed to be on a given port (PLAN_Phase3.md, 3).
sealed class CommandSession(IArduinoDevice arduino, PinIo io, SystemConfigStore store, DreieskiveSession dreieskive)
{
    public void Run()
    {
        Console.WriteLine();
        Console.WriteLine("=== Command Mode ===");
        Console.WriteLine($"Operate SVB {BoardConfig.SvbName}.");
        Console.WriteLine("Esc = back.");
        Console.WriteLine();

        while (PickBoard(BoardConfig.Boards, "No boards in boards.json.") is { } board)
            RunBoard(board);
    }

    void RunBoard(Board board)
    {
        var items = MenuItems(board);
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine($"{board.Name}:");
            foreach (var item in items) Console.WriteLine($"  {item.Key} = {item.Text}");
            Console.Write("Choice (Esc for board list): ");

            char input = ReadChar(ch => ch == EscKey || items.Any(i => i.Key == ch));
            Console.WriteLine(input == EscKey ? "[Esc]" : input.ToString());
            if (input == EscKey) { Console.WriteLine(); return; }

            items.Single(i => i.Key == input).Run();
        }
    }

    // Only the sections whose hardware the board declares in boards.json.
    // Keys stay fixed (gaps allowed) so a key always means the same section.
    internal (char Key, string Text, Action Run)[] MenuItems(Board board) =>
        new (char Key, string Text, bool Present, Action Run)[]
        {
            ('1', "Motors", board.HasMotors, () => RunMotors(board)),
            ('2', "Signals", board.Signal != null, () => RunSignals(board)),
            ('3', "Status Light", board.StatusLed != null, () => RunStatusLight(board)),
            ('4', "Motor Pin Test (raw on/off, for wiring checks)", board.HasMotors || board.InverterEnable != null, () => RunMotorPinTest(board)),
            ('5', "Input Test (live poll of feedback / input pins)", true, () => RunInputTest(board)),
            ('6', "Track Detection (live poll, train present/clear)", board.TrackDetect != null, () => RunTrackDetection(board)),
            ('7', "Dreieskive (run CW / CCW / stop)", board.Dreieskive != null, () => RunDreieskive(board)),
        }.Where(i => i.Present).Select(i => (i.Key, i.Text, i.Run)).ToArray();

    // Scanned switches with their slot and polarity (from the board's EEPROM
    // config), then the declared motors no scan has tied to a switch yet,
    // named by their pins.
    internal static List<(string Label, int? Slot, MotorPins Motor, int? Polarity)> ResolveMotors(Board board, SystemConfigFile onBoard)
    {
        var motors = new List<(string Label, int? Slot, MotorPins Motor, int? Polarity)>();
        foreach (var (b, sw, slot) in BoardConfig.AllSwitchSlots())
            if (b == board && onBoard.Switches.GetValueOrDefault(sw.Label) is { Motor: { } scanned } e)
                motors.Add((sw.Label, slot, scanned, e.Polarity));
        foreach (var m in board.DeclaredMotors.Where(m => motors.All(x => x.Motor != m)).ToList())
            motors.Add((m.ToString(), null, m, null));
        return motors.Take(9).ToList(); // single-key 1-9, no board has more yet
    }

    // One key per motor (1, 2, 3...), no Enter: each press flips that motor,
    // then the list redraws. Motor and feedback are shown independently -- a
    // motor must stay drivable with broken or missing feedback. "Motor" is
    // the driven level (Rett/Avvik via the scanned polarity); "Feedback" is
    // the live end-position contacts (SR).
    void RunMotors(Board board)
    {
        if (store.Download() is not { } onBoard) return;
        var motors = ResolveMotors(board, onBoard);

        // Null = I2C error; inner null = two-pin motor not driven yet.
        (bool? Level, bool Ok) MotorLevel(MotorPins m) =>
            io.ReadChip(m.Pin1.VAddr) is var chip and >= 0 ? (m.Level(chip), true) : (null, false);

        string MotorText(int i)
        {
            var (_, _, motor, polarity) = motors[i];
            var (level, ok) = MotorLevel(motor);
            return !ok ? "?" :
                level is not bool on ? "Not set" :
                polarity is int pol ? ((on ? 1 : 0) == pol ? "Rett" : "Avvik") :
                $"{motor.Name}={(on ? "H" : "L")}";
        }

        string[] Snapshot() => motors.Select((m, i) =>
        {
            string fb = m.Slot is int s ? arduino.ReadSwitch(s).ToString() : "-  (not scanned)";
            return $"  {i + 1} = {m.Label,-6} Motor: {MotorText(i),-7} Feedback: {fb}";
        }).ToArray();

        // Live table: polled every 200ms and reprinted whenever anything
        // changes, so flipping a feedback switch by hand shows up.
        Console.WriteLine();
        Console.WriteLine($"{board.Name} motors -- press a number to toggle the motor (Esc = board menu):");
        while (Console.KeyAvailable) Console.ReadKey(intercept: true); // drop stale keys
        string[]? shown = null;

        while (true)
        {
            var now = Snapshot();
            if (shown == null || !now.SequenceEqual(shown))
            {
                Console.WriteLine();
                foreach (var line in now) Console.WriteLine(line);
                shown = now;
            }

            if (!Console.KeyAvailable) { Thread.Sleep(200); continue; }
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Escape) { Console.WriteLine(); return; }

            int idx = key.KeyChar - '1';
            if (idx < 0 || idx >= motors.Count) continue;

            var motor = motors[idx].Motor;
            var (level, ok) = MotorLevel(motor);
            if (!ok || !motor.Drive(io, !(level ?? false)))
            {
                Console.WriteLine($"  I2C error driving motor {idx + 1}.");
                shown = null; // reprint the table under the message
            }
        }
    }

    // Wiring bring-up tool: holds a command for the inverter-enable pin (if
    // any) and every declared motor, rewrites them all on every change, then
    // shows commanded vs measured for each pin, so a pin that won't follow
    // its command -- wrong direction, wiring fault, dead inverter -- shows
    // at once. A two-pin motor's second pin always gets the opposite level.
    void RunMotorPinTest(Board board)
    {
        var motors = board.DeclaredMotors.Select((m, i) => (Label: $"Motor {i + 1}", Motor: m)).ToList();
        var motorCmd = new bool[motors.Count];
        bool enableCmd = false;
        var en = board.InverterEnable;

        bool WriteAll() =>
            (en is not { } e || io.Write((e, enableCmd))) &
            motors.Select((m, i) => m.Motor.Drive(io, motorCmd[i])).ToList().All(ok => ok);

        while (true)
        {
            var chips = board.VAddrs.ToDictionary(v => v, v => (Pins: io.ReadChip(v), Inputs: io.ReadInputMask(v)));
            string Measured(Pin p) => chips.TryGetValue(p.VAddr, out var c) && c.Pins >= 0 ? (p.IsHighIn(c.Pins) ? "H" : "L") : "?";
            string Dir(Pin p) => chips.TryGetValue(p.VAddr, out var c) && c.Inputs >= 0 ? (p.IsHighIn(c.Inputs) ? "in" : "out") : "?";

            Console.WriteLine();
            Console.WriteLine($"{board.Name} motor pin test");
            Console.WriteLine("  key  name              pin(s)        dir      cmd  measured");
            if (en is { } enable)
                Console.WriteLine($"   E   {"Inverter Enable",-16}  {enable,-12}  {Dir(enable),-7}  {(enableCmd ? "H" : "L")}    {Measured(enable)}");
            for (int i = 0; i < motors.Count; i++)
            {
                var pins = motors[i].Motor.Levels(true).Select(l => l.Pin).ToList();
                Console.WriteLine($"   {i + 1}   {motors[i].Label,-16}  {motors[i].Motor,-12}  {string.Join("/", pins.Select(Dir)),-7}  " +
                    $"{(motorCmd[i] ? "H" : "L")}    {string.Concat(pins.Select(Measured))}");
            }
            Console.Write("Select E/1-9, then H/L  (Esc = board menu): ");

            char choice = ReadChar(ch => ch == EscKey || (en != null && char.ToUpper(ch) == 'E') || (ch >= '1' && ch <= '9' && (ch - '0') <= motors.Count));
            Console.WriteLine(choice == EscKey ? "[Esc]" : char.ToUpper(choice).ToString());
            if (choice == EscKey) { Console.WriteLine(); return; }

            bool isEnable = char.ToUpper(choice) == 'E';
            string what = isEnable ? "Inverter Enable" : motors[choice - '1'].Label;
            Console.Write($"Set {what} to:  H = High   L = Low  (Esc to cancel): ");
            char hl = ReadChar(ch => char.ToUpper(ch) is 'H' or 'L' || ch == EscKey);
            Console.WriteLine(hl == EscKey ? "[Esc]" : char.ToUpper(hl).ToString());
            if (hl == EscKey) { Console.WriteLine(); continue; }

            bool high = char.ToUpper(hl) == 'H';
            if (isEnable) enableCmd = high;
            else motorCmd[choice - '1'] = high;
            Console.WriteLine(WriteAll() ? "  Wrote all pins." : "  WARNING: a write did not return OK -- I2C or board fault.");
        }
    }

    // Live poll of every input pin on the board's chips (from IODIR, not
    // assumed). in-pu pins idle High and read Low when shorted to GND. Any
    // key stops it.
    void RunInputTest(Board board)
    {
        var inputs = io.PinsOf(board.VAddrs, inputs: true, out var missing);
        if (missing.Count > 0) Console.WriteLine($"  Not answering, left out: {PinIo.Chips(missing)} -- check the cable and power.");
        if (missing.Count == board.VAddrs.Count) { Console.WriteLine(); return; }
        if (inputs.Count == 0)
        {
            Console.WriteLine("  No input pins on this board -- upload hardware.json first?");
            Console.WriteLine();
            return;
        }
        string Name(Pin p) => board.VAddrs.Count == 1 ? p.Name : p.ToString();

        Console.WriteLine();
        Console.WriteLine($"{board.Name} input test -- {inputs.Count} input pins.");
        Console.WriteLine("  in-pu pins idle High; short to GND to read Low.  Any key to stop.");
        Console.WriteLine();
        while (Console.KeyAvailable) Console.ReadKey(intercept: true); // drop stale keys

        while (!Console.KeyAvailable)
        {
            var chips = inputs.Select(p => p.VAddr).Distinct().ToDictionary(v => v, io.ReadChip);
            var sb = new System.Text.StringBuilder("\r  ");
            var low = new List<string>();
            foreach (var p in inputs)
            {
                int pins = chips[p.VAddr];
                bool high = pins >= 0 && p.IsHighIn(pins);
                sb.Append($"{Name(p)}:{(pins < 0 ? "?" : high ? "H" : "L")}  ");
                if (pins >= 0 && !high) low.Add(Name(p));
            }
            if (low.Count > 0) sb.Append($"  LOW: {string.Join(",", low)}");
            Console.Write(sb.ToString().PadRight(78));
            Thread.Sleep(300);
        }
        Console.ReadKey(intercept: true); // consume the stop key
        Console.WriteLine();
        Console.WriteLine();
    }

    // Run the dreieskive clockwise / counter-clockwise / stop. Pins from
    // boards.json; which one is clockwise from EEPROM (Config -> 2 -> D's result).
    // The motor has no feedback and never stops on its own, so it's always
    // stopped on the way out of this menu.
    void RunDreieskive(Board board)
    {
        if (board.Dreieskive is not { } pins || store.Download() is not { } onBoard) return;
        if (onBoard.Dreieskive.CwPolarity is not { } cwPolarity)
        {
            Console.WriteLine("  Dreieskive direction not set — run Config -> 2 -> D (Dreieskive test) first.");
            Console.WriteLine();
            return;
        }
        var cw = cwPolarity == 0 ? pins.A : pins.B;
        var ccw = cwPolarity == 0 ? pins.B : pins.A;

        try
        {
            while (true)
            {
                Console.WriteLine();
                Console.WriteLine($"{board.Name} dreieskive  (CW = {cw}, CCW = {ccw}):");
                Console.WriteLine("  1 = Run clockwise");
                Console.WriteLine("  2 = Run counter-clockwise");
                Console.WriteLine("  3 = Stop");
                Console.Write("Choice (Esc = stop and back to board menu): ");

                char input = ReadChar(ch => ch == EscKey || ch is '1' or '2' or '3');
                Console.WriteLine(input == EscKey ? "[Esc]" : input.ToString());
                if (input == EscKey) { Console.WriteLine(); return; }

                bool ok = input switch
                {
                    '1' => dreieskive.Drive(on: cw, off: ccw),
                    '2' => dreieskive.Drive(on: ccw, off: cw),
                    _ => dreieskive.Stop(pins),
                };
                string what = input switch { '1' => "Running clockwise", '2' => "Running counter-clockwise", _ => "Stopped" };
                Console.WriteLine(ok ? $"  {what}." : "  I2C error — no response from the board.");
            }
        }
        finally
        {
            dreieskive.Stop(pins);
        }
    }

    // Live poll of the board's track detection pin, reporting train
    // present/clear every 0.3s. Which level means a train comes from EEPROM
    // (Track Detection scan's result). Any key stops it.
    void RunTrackDetection(Board board)
    {
        if (store.Download() is not { } onBoard) return;
        if (!onBoard.TrackDetections.TryGetValue(board.Name, out var td) || td.Pin is not { } pin || td.ActiveHigh is not bool activeHigh)
        {
            Console.WriteLine($"  {board.Name} has no track detection configured — run Track detection scan first.");
            Console.WriteLine();
            return;
        }

        Console.WriteLine();
        Console.WriteLine($"{board.Name} track detection  ({pin}, active {(activeHigh ? "high" : "low")})");
        Console.WriteLine("Polling every 0.3s. Any key to stop.");
        Console.WriteLine();
        while (Console.KeyAvailable) Console.ReadKey(intercept: true); // drop stale keys

        while (!Console.KeyAvailable)
        {
            string state = io.Read(pin) is not bool high ? "? no response" : high == activeHigh ? "TRAIN DETECTED" : "clear";
            Console.Write($"\r  {state}".PadRight(40));
            Thread.Sleep(300);
        }
        Console.ReadKey(intercept: true); // consume the stop key
        Console.WriteLine();
        Console.WriteLine();
    }

    // Sets the board's signal to one of its states directly. Which pin is
    // which color comes from EEPROM (Signal scan's result).
    void RunSignals(Board board)
    {
        if (store.Download() is not { } onBoard) return;
        if (!onBoard.Signals.TryGetValue(board.Name, out var sig) || sig.Red is not { } red || sig.Green1 is not { } green1 || sig.Green2 is not { } green2)
        {
            Console.WriteLine($"  {board.Name} has no signal configured — run Signal scan first.");
            Console.WriteLine();
            return;
        }

        while (true)
        {
            Console.WriteLine();
            Console.WriteLine($"{board.Name} signal:");
            Console.WriteLine("  1 = Allowed to pass -- Rett   (Green)");
            Console.WriteLine("  2 = Allowed to pass -- Avvik  (Green + Green2)");
            Console.WriteLine("  3 = Not allowed to pass       (Red)");
            Console.WriteLine("  4 = All off");
            Console.Write("Choice (Esc for board menu): ");

            char input = ReadChar(ch => ch == EscKey || (ch >= '1' && ch <= '4'));
            Console.WriteLine(input == EscKey ? "[Esc]" : input.ToString());
            if (input == EscKey) { Console.WriteLine(); return; }

            io.Write((red, input == '3'), (green1, input is '1' or '2'), (green2, input == '2'));
            string label = input switch
            {
                '1' => "Allowed to pass (Rett) -- Green",
                '2' => "Allowed to pass (Avvik) -- Green + Green2",
                '3' => "Not allowed to pass -- Red",
                _ => "All off",
            };
            Console.WriteLine($"  Set: {label}");
        }
    }

    void RunStatusLight(Board board)
    {
        if (board.StatusLed is not { } led) return;
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine($"{board.Name} status light ({led}):");
            Console.WriteLine("  1 = On");
            Console.WriteLine("  2 = Off");
            Console.WriteLine("  3 = Flash test (6x, 0.5s period)");
            Console.Write("Choice (Esc for board menu): ");

            char input = ReadChar(ch => ch == EscKey || ch is '1' or '2' or '3');
            Console.WriteLine(input == EscKey ? "[Esc]" : input.ToString());
            if (input == EscKey) { Console.WriteLine(); return; }

            if (input == '3') { FlashStatusLight(board, led); continue; }
            io.Write((led, input == '1'));
            Console.WriteLine($"  Set: {(input == '1' ? "On" : "Off")}");
        }
    }

    // 6 on/off cycles at a 0.5s period. Enables the inverter first, if the
    // board has one: on some boards the status lamp shares the motor driver's
    // enable rail. Active-low (low = enabled). Left enabled afterward.
    void FlashStatusLight(Board board, Pin led)
    {
        if (board.InverterEnable is { } en) io.Write((en, false));
        Console.WriteLine("  Flashing 6x...");
        for (int i = 0; i < 6; i++)
        {
            io.Write((led, true));
            Thread.Sleep(250);
            io.Write((led, false));
            Thread.Sleep(250);
        }
        Console.WriteLine("  Done.");
    }
}
