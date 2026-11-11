namespace DrammenMJKConfig;

// Watches the input pins of a set of chips -- Motor Scan's feedback finder.
// A motor's feedback can be on any chip (PLAN_Phase3.md, 3.4.2), so Motor
// Scan watches every chip in the hardware table. Output pins never count:
// they change with the motor itself.
sealed class InputWatch(PinIo io, IReadOnlyDictionary<byte, ushort> inputMasks)
{
    const int PollMs = 20;

    // One board's chips that are in the hardware table (HWD) and answer now.
    // Nothing else on the bus is read. A chip that doesn't answer (cable
    // fault) or isn't in the table goes to `missing`. Null if none is left.
    public static InputWatch? ForBoard(IArduinoDevice arduino, PinIo io, IReadOnlyCollection<byte> boardChips, out List<byte> missing)
    {
        missing = [];
        if (arduino.HardwareConfigDownload() is not { } table) return null;
        var chips = table.Where(c => boardChips.Contains(c.VAddr)).ToList();
        missing.AddRange(boardChips.Where(v => chips.All(c => c.VAddr != v)));
        var present = new Dictionary<byte, ushort>();
        foreach (var c in chips)
        {
            if (io.ReadChip(c.VAddr) >= 0) present[c.VAddr] = (ushort)(c.IodirA | (c.IodirB << 8));
            else missing.Add(c.VAddr);
        }
        return present.Count > 0 ? new InputWatch(io, present) : null;
    }

    // Levels of every watched chip. Null if one doesn't answer.
    public Dictionary<byte, int>? Snapshot()
    {
        var levels = new Dictionary<byte, int>();
        foreach (byte vaddr in inputMasks.Keys)
        {
            int pins = io.ReadChip(vaddr);
            if (pins < 0) return null;
            levels[vaddr] = pins;
        }
        return levels;
    }

    // Input pins whose level differs between two snapshots, with the new level.
    public List<(Pin Pin, bool High)> Changes(IReadOnlyDictionary<byte, int> from, IReadOnlyDictionary<byte, int> to) =>
        inputMasks.SelectMany(chip => Enumerable.Range(0, 16)
                .Select(i => new Pin(chip.Key, i))
                .Where(p => p.IsHighIn(chip.Value) && p.IsHighIn(from[chip.Key] ^ to[chip.Key]))
                .Select(p => (p, p.IsHighIn(to[chip.Key]))))
            .ToList();

    // Waits until a feedback contact closes: an input that differs from
    // `baseline` now reads low (contacts are pulled up and close to ground),
    // and two reads in a row agree. A contact opening alone doesn't count --
    // a motor leaving its start position opens one contact seconds before it
    // closes the other, and a motor that starts between its ends opens none.
    // `Closed` = every changed input now low. Null on timeout.
    public (Dictionary<byte, int> Now, List<Pin> Closed)? WaitForContact(IReadOnlyDictionary<byte, int> baseline, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        Dictionary<byte, int>? last = null;
        while (DateTime.UtcNow < deadline)
        {
            var now = Snapshot();
            if (now != null && last != null && now.All(kv => last[kv.Key] == kv.Value))
            {
                var closed = Changes(baseline, now).Where(c => !c.High).Select(c => c.Pin).ToList();
                if (closed.Count > 0) return (now, closed);
            }
            last = now;
            Thread.Sleep(PollMs);
        }
        return null;
    }
}
