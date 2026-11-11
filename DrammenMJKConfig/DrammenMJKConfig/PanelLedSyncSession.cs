namespace DrammenMJKConfig;

// Live preview of the PC-less panel behaviour, using only the panel board:
// reads each pens' panel switch (Panel switch scan's result -- one input pin
// + polarity, no motor/feedback involved) and drives its panel Rett/Avvik
// LED(s) to match. Signal-lamp LEDs aren't touched -- their aspect depends on
// more than one switch.
sealed class PanelLedSyncSession(PinIo io, PanelScanSession scan)
{
    public void Run()
    {
        Console.WriteLine();
        Console.WriteLine("--- Panel LED sync (drive LEDs from panel switches) ---");
        Console.WriteLine("No motor/feedback needed -- reads each pens' panel switch, lights its Rett/Avvik LED.");
        Console.WriteLine();

        if (scan.ReadPanel() is not { } panel) return;

        var pensSwitches = panel.SvbSwitches
            .Where(kv => kv.Key != SystemConfigJson.Dreieskive && kv.Key != SystemConfigJson.AskGreen)
            .Where(kv => kv.Value.Pin != null && kv.Value.Polarity != null)
            .ToDictionary(kv => kv.Key, kv => (Pin: kv.Value.Pin!.Value, Polarity: kv.Value.Polarity!.Value));

        var ledsByPens = panel.PanelLeds
            .Where(l => l.Target != null && l.Target != SystemConfigJson.SignalTarget && l.Pin != null)
            .GroupBy(l => l.Target!)
            .ToDictionary(g => g.Key, g => g.ToList());

        var pens = ledsByPens.Keys.ToList();
        foreach (string label in pens.Where(p => !pensSwitches.ContainsKey(p)))
            Console.WriteLine($"  {label}: has panel LED(s) but no panel switch configured -- run the Panel switch scan, skipping.");
        pens = pens.Where(pensSwitches.ContainsKey).ToList();
        if (pens.Count == 0) { Console.WriteLine("  Nothing to sync."); Console.WriteLine(); return; }

        Console.WriteLine($"  Syncing {pens.Count} pens from their panel switches. Any key = stop.");
        Console.WriteLine();
        while (Console.KeyAvailable) Console.ReadKey(intercept: true); // drop stale keys

        // Only the chips that answer: pens whose panel switch is on a chip that
        // doesn't (cable fault) are left out.
        var chips = pens.Select(p => pensSwitches[p].Pin.VAddr).Distinct().ToList();
        var missing = chips.Where(v => io.ReadChip(v) < 0).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine($"  Not answering, left out: {PinIo.Chips(missing)} ({string.Join(", ", pens.Where(p => missing.Contains(pensSwitches[p].Pin.VAddr)))}).");
            chips = chips.Except(missing).ToList();
            pens = pens.Where(p => chips.Contains(pensSwitches[p].Pin.VAddr)).ToList();
            if (pens.Count == 0) { Console.WriteLine(); return; }
        }
        string? shown = null;
        while (!Console.KeyAvailable)
        {
            // One read per chip -- several pens' switches often share one.
            var reads = chips.ToDictionary(v => v, io.ReadChip);
            if (reads.Values.Any(v => v < 0))
            {
                Console.Write("\r  No response from the panel.".PadRight(60));
                Thread.Sleep(200);
                continue;
            }

            var parts = new List<string>();
            foreach (string label in pens)
            {
                var (pin, polarity) = pensSwitches[label];
                bool rett = (pin.IsHighIn(reads[pin.VAddr]) ? 1 : 0) == polarity;
                io.Write(ledsByPens[label]
                    .Select(led => (led.Pin!.Value, PanelScanSession.LedLevel(led.Role == "rett" ? rett : led.Role == "avvik" && !rett)))
                    .ToArray());
                parts.Add($"{label}={(rett ? "Rett" : "Avvik")}");
            }

            string line = string.Join("  ", parts);
            if (line != shown) { Console.WriteLine("  " + line); shown = line; }
            Thread.Sleep(150);
        }
        Console.ReadKey(intercept: true); // consume the stop key
        Console.WriteLine();
        Console.WriteLine("Stopped -- LEDs left showing the last switch read.");
        Console.WriteLine();
    }
}
