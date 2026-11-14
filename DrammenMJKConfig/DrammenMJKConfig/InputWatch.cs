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
    public (Dictionary<byte, int> Now, List<Pin> Closed)? WaitForContact(IReadOnlyDictionary<byte, int> baseline, int timeoutMs) =>
        WaitForContact(baseline, timeoutMs, out _);

    // Same, plus what the inputs did during the wait -- for reporting a move
    // that found no contact (or too many), so the wiring can be checked.
    public (Dictionary<byte, int> Now, List<Pin> Closed)? WaitForContact(IReadOnlyDictionary<byte, int> baseline, int timeoutMs, out WaitTrace trace)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var everChanged = baseline.Keys.ToDictionary(v => v, _ => 0);
        Dictionary<byte, int>? last = null, lastGood = null;
        while (DateTime.UtcNow < deadline)
        {
            var now = Snapshot();
            if (now != null)
            {
                lastGood = now;
                foreach (var (v, pins) in now) everChanged[v] |= (pins ^ baseline[v]) & inputMasks[v];
            }
            if (now != null && last != null && now.All(kv => last[kv.Key] == kv.Value))
            {
                var closed = Changes(baseline, now).Where(c => !c.High).Select(c => c.Pin).ToList();
                if (closed.Count > 0)
                {
                    trace = new WaitTrace(baseline, now, everChanged);
                    return (now, closed);
                }
            }
            last = now;
            Thread.Sleep(PollMs);
        }
        trace = new WaitTrace(baseline, lastGood, everChanged);
        return null;
    }

    // Start = the baseline; End = the last good read (null if none);
    // EverChanged = per chip, input bits that differed from Start at any read.
    public sealed record WaitTrace(IReadOnlyDictionary<byte, int> Start, IReadOnlyDictionary<byte, int>? End, IReadOnlyDictionary<byte, int> EverChanged);

    // Human-readable report of a trace: each chip's inputs at the start and
    // end (L = closed to ground, H = open, - = output, A0..A7 then B0..B7 as
    // printed on the board), which inputs read closed, and every input that
    // changed during the wait -- the clues for a wiring fault.
    public List<string> Describe(WaitTrace t)
    {
        var lines = new List<string> { "Feedback inputs read (L = closed to ground, H = open, - = output; A0..A7 B0..B7):" };
        foreach (var (v, mask) in inputMasks)
        {
            int start = t.Start[v];
            int? end = t.End?[v];
            string Levels(int pins, int from) => new(Enumerable.Range(from, 8)
                .Select(i => (mask >> i & 1) == 0 ? '-' : (pins >> i & 1) != 0 ? 'H' : 'L').ToArray());
            string Row(int pins) => $"A {Levels(pins, 0)}  B {Levels(pins, 8)}";
            string Closed(int pins)
            {
                var low = Pins(v, mask & ~pins & 0xFFFF);
                return low.Count == 0 ? "none closed" : $"closed: {string.Join(" ", low.Select(p => p.Name))}";
            }

            if (end == null || end == start)
                lines.Add($"  0x{v:X2}  {Row(start)}   {Closed(start)}{(end == null ? "  (no read during the wait)" : "  (unchanged)")}");
            else
            {
                lines.Add($"  0x{v:X2}  before: {Row(start)}   {Closed(start)}");
                lines.Add($"        after:  {Row(end.Value)}   {Closed(end.Value)}");
            }
        }

        var changed = inputMasks.Keys.SelectMany(v => Pins(v, t.EverChanged[v]).Select(p =>
        {
            bool wasHigh = p.IsHighIn(t.Start[v]), isHigh = t.End is { } e ? p.IsHighIn(e[v]) : wasHigh;
            string what = wasHigh == isHigh
                ? $"flickered ({(wasHigh ? "H, briefly L" : "L, briefly H")}) -- loose wire or bouncing contact?"
                : isHigh ? "opened (L->H) -- left its contact, but nothing closed after it"
                         : "closed (H->L)";
            return $"  {p}: {what}";
        })).ToList();
        if (changed.Count == 0)
            lines.Add("  No input changed during the wait -- the motor didn't move, or its contacts aren't wired to these inputs.");
        else
        {
            lines.Add("  Changed during the wait:");
            lines.AddRange(changed.Select(c => "  " + c));
        }
        return lines;
    }

    static List<Pin> Pins(byte vaddr, int bits) =>
        Enumerable.Range(0, 16).Where(i => (bits >> i & 1) != 0).Select(i => new Pin(vaddr, i)).ToList();
}
