namespace DrammenMJKConfig;

// Bench test for a panel board on its own (no motor boards needed): all LEDs
// on/off, one LED at a time, and a live view of every switch input. Output
// and input pins come from the chips' IODIR, like the panel scans, so
// hardware.json must be uploaded first. Nothing is stored.
sealed class PanelBenchSession(PinIo io, PanelScanSession scan)
{
    public void Run()
    {
        Console.WriteLine();
        Console.WriteLine("--- Panel bench test ---");
        if (PanelScanSession.PickPanelBoard() is not { } board) return;

        new Menu(
            [
                ('A', "All LEDs on, then off",                 () => AllLeds(board)),
                ('L', "One LED at a time (step through)",      () => StepLeds(board)),
                ('N', "Snake -- each LED 1s in turn, any key = stop", () => Snake(board)),
                ('S', "Switches -- live view, flip to see changes", () => LiveSwitches(board)),
            ],
            quitOption: ('Q', "Back")
        ).Run();
    }

    void AllLeds(Board board)
    {
        if (Outputs(board) is not { } leds) return;
        SetAll(leds, true);
        Console.WriteLine($"  {leds.Count} LED output(s) on. Any key = all off.");
        Console.ReadKey(intercept: true);
        SetAll(leds, false);
        Console.WriteLine("  All off.");
    }

    void StepLeds(Board board)
    {
        if (Outputs(board) is not { } leds) return;
        SetAll(leds, false);
        Console.WriteLine("  Space/Right = next   Left = previous   Esc = done");

        int i = 0;
        while (true)
        {
            bool ok = Light(leds[i], true);
            Console.WriteLine($"  [{i + 1}/{leds.Count}] {leds[i]} {(ok ? "lit" : "-- no response")}");

            var key = Console.ReadKey(intercept: true).Key;
            Light(leds[i], false);
            if (key == ConsoleKey.Escape) break;
            i = key == ConsoleKey.LeftArrow ? (i + leds.Count - 1) % leds.Count : (i + 1) % leds.Count;
        }
        Console.WriteLine();
    }

    // Lights the next LED before turning off the current one, so the run never goes dark.
    void Snake(Board board)
    {
        if (Outputs(board) is not { } leds) return;
        SetAll(leds, false);
        Console.WriteLine("  Any key = stop.");

        int i = 0;
        Light(leds[0], true);
        while (true)
        {
            Console.WriteLine($"  [{i + 1}/{leds.Count}] {leds[i]}");
            for (int ms = 0; ms < 1000 && !Console.KeyAvailable; ms += 50) Thread.Sleep(50);
            if (Console.KeyAvailable) break;

            Light(leds[(i + 1) % leds.Count], true);
            Light(leds[i], false);
            i = (i + 1) % leds.Count;
        }
        Console.ReadKey(intercept: true);
        SetAll(leds, false);
        Console.WriteLine();
    }

    void LiveSwitches(Board board)
    {
        if (scan.Pins(board, inputs: true) is not { } inputs) return;
        if (inputs.Count == 0) { Console.WriteLine("  No input pins -- upload hardware.json first?"); return; }

        var inputMasks = InputMasks(inputs);
        Console.WriteLine("  New line on each change, * = changed. 1 = High, 0 = Low (pull-up: closed switch = 0). Any key = stop.");
        foreach (string line in FormatHeader(inputs)) Console.WriteLine("  " + line);

        Dictionary<byte, int>? last = null;
        while (!Console.KeyAvailable)
        {
            var now = inputMasks.Keys.ToDictionary(v => v, io.ReadChip);
            if (now.Values.Any(v => v < 0)) { Console.WriteLine("  No response from the panel."); Thread.Sleep(50); continue; }

            if (last == null || now.Any(kv => ((kv.Value ^ last[kv.Key]) & inputMasks[kv.Key]) != 0))
                Console.WriteLine("  " + FormatInputs(inputs, now, last));
            if (last != null && ChangedNonInputPins(inputMasks, now, last) is { Count: > 0 } odd)
                Console.WriteLine($"  Changed on a pin set as OUTPUT: {string.Join(", ", odd)} -- switch wired to an LED pin, or hardware.json wrong?");
            last = now;
            Thread.Sleep(50);
        }
        Console.ReadKey(intercept: true);
        Console.WriteLine();
    }

    // Input pins as a 16-bit mask per chip.
    static Dictionary<byte, int> InputMasks(IEnumerable<Pin> inputs) =>
        inputs.GroupBy(p => p.VAddr).ToDictionary(g => g.Key, g => g.Aggregate(0, (m, p) => m | p.Mask));

    // Pins outside the input masks whose level changed between two reads --
    // an output pin that something external pulls, e.g. a miswired switch.
    internal static List<string> ChangedNonInputPins(IReadOnlyDictionary<byte, int> inputMasks,
        IReadOnlyDictionary<byte, int> now, IReadOnlyDictionary<byte, int> previous) =>
        now.SelectMany(kv => Enumerable.Range(0, 16)
                .Select(i => new Pin(kv.Key, i))
                .Where(p => p.IsHighIn((kv.Value ^ previous[kv.Key]) & ~inputMasks[kv.Key]))
                .Select(p => p.ToString()))
            .ToList();

    const int ColumnWidth = 5;

    // Two header lines over the level rows: the chip's address over its
    // first column, then the pin name of every column.
    internal static string[] FormatHeader(IEnumerable<Pin> inputs) =>
    [
        Columns(inputs, (p, first) => first ? $"0x{p.VAddr:X2}" : ""),
        Columns(inputs, (p, _) => p.Name),
    ];

    // One row with every input's level under its header column. A pin whose
    // level differs from `previous` gets a *.
    internal static string FormatInputs(IEnumerable<Pin> inputs,
        IReadOnlyDictionary<byte, int> now, IReadOnlyDictionary<byte, int>? previous) =>
        Columns(inputs, (p, _) =>
        {
            bool level = p.IsHighIn(now[p.VAddr]);
            bool changed = previous != null && p.IsHighIn(previous[p.VAddr]) != level;
            return $"{(level ? 1 : 0)}{(changed ? "*" : "")}";
        });

    // One left-aligned cell per input, chips separated by "| ". `cell` gets
    // the pin and whether it is the chip's first column.
    static string Columns(IEnumerable<Pin> inputs, Func<Pin, bool, string> cell) =>
        string.Join("| ", inputs.GroupBy(p => p.VAddr).Select(chip =>
            string.Concat(chip.Select((p, i) => cell(p, i == 0).PadRight(ColumnWidth))))).TrimEnd();

    List<Pin>? Outputs(Board board)
    {
        var leds = scan.Pins(board, inputs: false);
        if (leds is { Count: 0 }) Console.WriteLine("  No output pins -- upload hardware.json first?");
        return leds is { Count: > 0 } ? leds : null;
    }

    bool Light(Pin led, bool lit) => io.Write((led, PanelScanSession.LedLevel(lit)));

    void SetAll(List<Pin> leds, bool lit) => io.Write(leds.Select(p => (p, PanelScanSession.LedLevel(lit))).ToArray());
}
