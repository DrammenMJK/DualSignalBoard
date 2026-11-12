namespace DrammenMJKConfig;

// Runs the firmware's runtime loop (panel drives the pens and LEDs) while the
// tool stays connected, and shows what it does: each scanned switch's
// feedback position, live, plus the loop's error flags. The firmware's own
// '!' messages (e.g. "!ERR pens 19 feedback 00") appear as they arrive. Any
// key stops the loop again -- the rest of the tool needs the pins to itself.
sealed class RuntimeSession(IArduinoDevice arduino, SystemConfigStore store)
{
    const int PollMs = 500;

    public void Run()
    {
        Console.WriteLine();
        Console.WriteLine("=== Runtime: the panel drives the layout ===");
        if (store.Download() is not { } onBoard) return;

        var switches = BoardConfig.AllSwitchSlots()
            .Where(s => onBoard.Switches.GetValueOrDefault(s.Switch.Label) is { Rett: not null, Avvik: not null })
            .Select(s => (s.Switch.Label, s.Slot))
            .ToList();

        if (!arduino.SetRuntime(true))
        {
            Console.WriteLine("  The runtime didn't start -- TEST mode (Config -> 4 -> M), or the EEPROM layout differs.");
            Console.WriteLine();
            return;
        }
        Console.WriteLine($"Running. {(switches.Count == 0 ? "No switch has both feedback contacts scanned -- nothing to show, but panel inputs still act." : "Switch positions below, a new line on each change.")}");
        Console.WriteLine("Any key = stop the runtime and go back.");
        Console.WriteLine();
        while (Console.KeyAvailable) Console.ReadKey(intercept: true); // drop stale keys

        try
        {
            string? shown = null;
            while (!Console.KeyAvailable)
            {
                var parts = switches.Select(s => $"{s.Label}={arduino.ReadSwitch(s.Slot)}").ToList();
                if (arduino.GetRuntimeStatus() is { } rt)
                {
                    if (!rt.On) parts.Add("RUNTIME STOPPED");
                    if (rt.DreieskiveError) parts.Add("DREIESKIVE ERROR");
                    var labels = switches.ToDictionary(s => s.Slot, s => s.Label);
                    parts.AddRange(rt.PensErrorSlots.Select(slot => $"ERROR {labels.GetValueOrDefault(slot, $"slot {slot}")}"));
                }
                string line = string.Join("  ", parts);
                if (line != shown) { Console.WriteLine($"  {DateTime.Now:HH:mm:ss}  {line}"); shown = line; }
                Thread.Sleep(PollMs);
            }
            Console.ReadKey(intercept: true); // consume the stop key
        }
        finally
        {
            Console.WriteLine(arduino.SetRuntime(false)
                ? "Runtime paused -- the config tool has the pins again."
                : "WARNING: no answer to RT 0 -- the runtime may still be running.");
            Console.WriteLine();
        }
    }
}
