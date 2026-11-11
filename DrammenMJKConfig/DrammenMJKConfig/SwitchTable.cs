namespace DrammenMJKConfig;

// Console-rendered, column-aligned view of every switch's current EEPROM
// config -- read fresh from the device in one SCD dump (EEPROM is
// authoritative), not from SystemConfig.json, which is only a mirror.
sealed class SwitchTable(PinIo io, SystemConfigStore store)
{
    public void Print()
    {
        if (store.Download() is not { } file) return;

        var rows = BoardConfig.AllSwitchSlots()
            .Select(s => (s.Switch.Label, Entry: file.Switches.GetValueOrDefault(s.Switch.Label)))
            .ToList();

        // Live presence check per chip -- a failed read means no ACK, i.e.
        // nothing there. Cached: each check is a serial round-trip.
        var presence = new Dictionary<byte, bool>();
        bool Present(byte vaddr) => presence.TryGetValue(vaddr, out bool there) ? there : presence[vaddr] = io.ReadChip(vaddr) >= 0;
        string Format(object? pin, byte vaddr) => Present(vaddr) ? $"{pin}" : $"{pin} [MISSING]";
        string FormatPin(Pin? pin) => pin is { } p ? Format(p, p.VAddr) : "-";

        string[] headers = ["Label", "Motor", "Pol", "Rett", "Avvik"];
        var cells = rows.Select(r => r.Entry is { Motor: { } m } e
            ? new[] { r.Label, Format(m, m.Pin1.VAddr), e.Polarity?.ToString() ?? "?", FormatPin(e.Rett), FormatPin(e.Avvik) }
            : [r.Label, "-", "-", "-", "-"])
            .ToList();

        int[] widths = headers
            .Select((h, i) => Math.Max(h.Length, cells.Count == 0 ? 0 : cells.Max(l => l[i].Length)))
            .ToArray();

        void PrintRow(string[] row) =>
            Console.WriteLine(string.Join("  ", row.Select((c, i) => c.PadRight(widths[i]))));

        Console.WriteLine();
        PrintRow(headers);
        PrintRow(widths.Select(w => new string('-', w)).ToArray());
        foreach (var row in cells) PrintRow(row);
        Console.WriteLine();

        PrintDuplicateWarnings(rows);
    }

    // Two switches scanned onto the same motor pin silently drive the same
    // physical motor. Surface it here instead of only finding out by watching
    // the wrong motor move.
    static void PrintDuplicateWarnings(List<(string Label, SwitchEntry? Entry)> rows)
    {
        var dupes = rows
            .Where(r => r.Entry?.Motor != null)
            .GroupBy(r => r.Entry!.Motor!.Value.Pin1)
            .Where(g => g.Count() > 1)
            .ToList();

        foreach (var g in dupes)
            Console.WriteLine($"  WARNING: {string.Join(", ", g.Select(r => r.Label))} all use motor pin {g.Key} -- driving any one of them moves the same physical motor. Re-run Motor scan (Overwrite) for this board.");
        if (dupes.Count > 0) Console.WriteLine();
    }
}
