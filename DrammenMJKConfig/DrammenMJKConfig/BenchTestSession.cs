namespace DrammenMJKConfig;

// Raw MCP23017 bring-up/bench tools -- probe a chip, read/set a port direction,
// toggle a single output bit. Talks straight to the MDIR/MW/MR/MRR/MBIT commands
// via ArduinoDevice's Mcp* wrappers (the same primitives Motor Scan uses
// internally); nothing here touches EEPROM or hardware.json. Useful for
// checking new wiring before it's declared anywhere.
sealed class BenchTestSession(IArduinoDevice arduino)
{
    public void Run()
    {
        Console.WriteLine();
        Console.WriteLine("--- Bench test (raw MCP23017 access) ---");
        Console.WriteLine("For new/undeclared wiring. Direction is NOT set automatically --");
        Console.WriteLine("an output bit does nothing electrically until its port's IODIR bit is cleared.");

        new Menu(
            [
                ('P', "Probe a chip (is it on the bus?)",   Probe),
                ('W', "Sweep all buses (vaddr 0x20-0x57, every MCP23017 addr)", SweepAddresses),
                ('M', "Check the I2C mux (is it at 0x70?)",   CheckMux),
                ('X', "Check each bus through the mux (lines + chips, ~10s)", CheckBusesThroughMux),
                ('R', "Read a port (continuous, prints on change)", ReadPort),
                ('D', "Read/set a port's direction (IODIR)", SetDirection),
                ('U', "Read/set a port's pull-ups (GPPU)",   SetPullup),
                ('S', "Toggle a single output bit",         ToggleBit),
                ('F', "Flip all bits on a port",            FlipPort),
                ('T', "Generate traffic (for scope/logic analyzer)", GenerateTraffic),
                ('I', "I2C bus diagnostic (SDA/SCL stuck/floating check)", I2CDiag),
            ],
            quitOption: ('Q', "Back")
        ).Run();

        Console.WriteLine();
    }

    // vaddr = 0x20 + bus*0x10 + (chip - 0x20): first hex digit 2-5 = bus 0-3,
    // second digit 0-7 = chip 0x20-0x27 (the firmware's resolve_vaddr).
    static bool IsVaddr(int v) => v is >= 0x20 and <= 0x57 && (v & 0x0F) <= 7;
    static string DescribeVaddr(int v) => $"bus {(v >> 4) - 2}, chip 0x{0x20 | (v & 0x0F):X2}";

    static bool TryPromptVaddr(out byte vaddr)
    {
        Console.Write("Virtual address (hex: 1st digit 2-5 = bus 0-3, 2nd digit = chip 0-7; e.g. 32 = bus 1, chip 0x22): ");
        string? input = Console.ReadLine()?.Trim();
        if (!byte.TryParse(input, System.Globalization.NumberStyles.HexNumber, null, out vaddr) || !IsVaddr(vaddr))
        {
            Console.WriteLine("  Not a virtual address -- must be 20-27, 30-37, 40-47 or 50-57.");
            return false;
        }
        Console.WriteLine($"  = {DescribeVaddr(vaddr)}");
        return true;
    }

    static bool TryPromptPort(out char port)
    {
        Console.Write("Port (A/B): ");
        string? input = Console.ReadLine()?.Trim().ToUpperInvariant();
        if (input is "A" or "B") { port = input[0]; return true; }
        Console.WriteLine("  Must be A or B.");
        port = 'A';
        return false;
    }

    void Probe()
    {
        Console.WriteLine();
        if (!TryPromptVaddr(out byte vaddr)) return;

        int a = arduino.McpReadPort(vaddr, 'A');
        if (a < 0)
        {
            Console.WriteLine($"  0x{vaddr:X2}: no response (not on the bus, or bus/vaddr wrong).");
            return;
        }
        int b = arduino.McpReadPort(vaddr, 'B');
        Console.WriteLine($"  0x{vaddr:X2}: found. GPIOA=0x{a:X2}" + (b >= 0 ? $" GPIOB=0x{b:X2}" : " GPIOB=?"));
        Console.WriteLine();
    }

    // Every vaddr on every bus. Without a mux the bus digit is ignored and
    // each chip answers on all four buses -- the note below says so.
    void SweepAddresses()
    {
        Console.WriteLine();
        Console.WriteLine($"Sweeping chips 0x20-0x27 on buses 0-{BusCount - 1} (vaddr 0x20-0x{0x27 + (BusCount - 1) * 0x10:X2})...");

        var found = new List<string>();
        for (int bus = 0; bus < BusCount; bus++)
        {
            var onBus = new List<string>();
            for (int addr = 0x20; addr <= 0x27; addr++)
            {
                int vaddr = addr + bus * 0x10;
                int v = arduino.McpReadPort((byte)vaddr, 'A');
                if (v < 0) continue;
                onBus.Add($"0x{addr:X2} (vaddr 0x{vaddr:X2}, GPIOA=0x{v:X2})");
                found.Add($"0x{vaddr:X2}");
            }
            Console.WriteLine(onBus.Count == 0 ? $"  Bus {bus}: none" : $"  Bus {bus}: {string.Join(", ", onBus)}");
        }

        Console.WriteLine();
        Console.WriteLine(found.Count == 0
            ? "  Nothing responded on any bus."
            : $"  Found vaddrs: {string.Join(", ", found)}");
        if (arduino.MuxCheck()?.StartsWith("ACK") != true)
            Console.WriteLine("  Note: no mux answers at 0x70, so every bus is the same wire -- a chip shows up on all four.");
        Console.WriteLine();
    }

    void CheckMux()
    {
        Console.WriteLine();
        string? resp = arduino.MuxCheck();
        string[] p = resp?.Split(' ') ?? [];
        if (p is ["ACK", var ctrl])
        {
            string chans = byte.TryParse(ctrl, System.Globalization.NumberStyles.HexNumber, null, out byte c)
                ? (c == 0 ? "none" : string.Join(", ", Enumerable.Range(0, 8).Where(i => (c >> i & 1) != 0)))
                : "?";
            Console.WriteLine($"  Mux at 0x70: FOUND (control byte 0x{ctrl}, channel(s) selected: {chans})");
        }
        else if (p is ["NACK", "5"])
            Console.WriteLine("  Mux at 0x70: bus timeout -- SDA/SCL problem, not just a missing mux (try I).");
        else if (p is ["NACK", _])
            Console.WriteLine("  Mux at 0x70: no response -- no mux fitted, or not wired/powered.");
        else
            Console.WriteLine($"  No usable reply: {resp ?? "(none)"}");
        Console.WriteLine();
    }

    // Diagnoses "worked on the bench, not once installed" -- almost always a
    // cabling problem, not the board. SDA/SCL are checked as plain GPIO
    // (firmware briefly detaches the TWI peripheral), each line sampled over
    // ~1s with the AVR's own internal pull-up on, then off -- long enough to
    // catch mains-hum-driven noise on a floating wire, which a quick
    // snapshot would miss. See ArduinoDevice.I2CDiagnostic for the detail.
    // Takes ~2s to run (firmware-side).
    void I2CDiag()
    {
        Console.WriteLine();
        Console.WriteLine("Checks SDA/SCL as plain GPIO (TWI briefly detached) -- for a bus that worked");
        Console.WriteLine("on the bench (short cable) but not once installed (long cable run).");
        Console.WriteLine("Each line sampled for ~1s with the AVR's internal pull-up on, then off...");

        var r = arduino.I2CDiagnostic();
        if (r == null) { Console.WriteLine("  No response."); return; }

        Console.WriteLine();
        ReportLines(r);
        Console.WriteLine();
    }

    // The mux only has a channel-select register -- no status -- but it can
    // isolate bus segments: with no channel selected I2CD sees only the
    // Arduino->mux cable; with channel n selected it sees that plus bus n,
    // so a fault that appears only then belongs to bus n. Each bus is then
    // swept for chips (0x20-0x27 there). Reads only, nothing is driven.
    void CheckBusesThroughMux()
    {
        Console.WriteLine();
        string? resp = arduino.MuxCheck();
        if (resp?.StartsWith("ACK") != true)
        {
            Console.WriteLine($"  Mux at 0x70 doesn't answer ({resp ?? "no reply"}) -- can't isolate buses.");
            Console.WriteLine("  Use M for details, I for the lines, W for the chips.");
            Console.WriteLine();
            return;
        }

        Console.WriteLine("Mux found. Checking SDA/SCL per segment (~2s each), then chips per bus...");
        var summary = new List<string>();

        Console.WriteLine();
        Console.WriteLine("Main bus (Arduino -> mux, no channel selected):");
        bool mainOk = CheckSegment(0x00);
        summary.Add($"  Main bus:  lines {(mainOk ? "OK" : "FAULT")}");

        for (int bus = 0; bus < BusCount; bus++)
        {
            Console.WriteLine();
            Console.WriteLine($"Bus {bus} (mux channel {bus}, vaddr 0x{0x20 + bus * 0x10:X2}-0x{0x27 + bus * 0x10:X2}):");
            bool linesOk = CheckSegment((byte)(1 << bus));

            // MR selects this bus itself via the vaddr.
            var found = new List<string>();
            for (int addr = 0x20; addr <= 0x27; addr++)
                if (arduino.McpReadPort((byte)(addr + bus * 0x10), 'A') >= 0) found.Add($"0x{addr:X2}");
            Console.WriteLine(found.Count == 0 ? "  Chips: none answered" : $"  Chips: {string.Join(", ", found)}");

            string lines = linesOk ? "OK" : mainOk ? "FAULT (on this bus)" : "FAULT (main bus already bad)";
            summary.Add($"  Bus {bus}:     lines {lines}, chips {(found.Count == 0 ? "none" : string.Join(" ", found))}");
        }

        // Leave no channel selected; a failure here means a bus is holding
        // the lines and the mux needs its RESET pin or a power cycle.
        bool released = arduino.MuxSelect(0x00);

        Console.WriteLine();
        Console.WriteLine("Summary:");
        foreach (var s in summary) Console.WriteLine(s);
        if (!released)
            Console.WriteLine("  WARNING: couldn't deselect the mux afterwards -- a bus may be holding SDA/SCL. Reset/power-cycle the mux.");
        Console.WriteLine();
    }

    // The address scheme (vaddr = 0x20 + bus*0x10 + chip) covers buses 0-3.
    const int BusCount = 4;

    // Selects one mux setting and runs I2CD on it. True if both lines are OK.
    bool CheckSegment(byte ctrl)
    {
        if (!arduino.MuxSelect(ctrl))
        {
            Console.WriteLine($"  Couldn't select (MUX {ctrl:X2} not acknowledged) -- the bus may be stuck.");
            return false;
        }
        var r = arduino.I2CDiagnostic();
        if (r == null) { Console.WriteLine("  I2CD: no response."); return false; }
        return ReportLines(r);
    }

    // Prints the SDA/SCL verdicts; true if both lines are OK.
    static bool ReportLines(ArduinoDevice.I2cDiagResult r)
    {
        bool sda = Report("SDA", r.SdaHighWithPullup, r.SdaHighNoPullup, r.Samples, r.SdaMvPuMin, r.SdaMvPuMax, r.SdaMvNpMin, r.SdaMvNpMax,
            r.SdaNpTransitions, r.SdaNpGapMinMs, r.SdaNpGapMaxMs);
        bool scl = Report("SCL", r.SclHighWithPullup, r.SclHighNoPullup, r.Samples, r.SclMvPuMin, r.SclMvPuMax, r.SclMvNpMin, r.SclMvNpMax,
            r.SclNpTransitions, r.SclNpGapMinMs, r.SclNpGapMaxMs);
        return sda && scl;
    }

    static string Classify(int hi, int n) => hi == n ? "high" : hi == 0 ? "low" : "floating";

    // Only meaningful once the digital reads actually flip (np ==
    // "floating"): a real 50Hz pickup crosses the logic threshold
    // roughly every ~10ms fairly consistently, so narrow/clustered gaps
    // near that spacing say "mains hum"; wide, scattered gaps say
    // "intermittent mechanical contact" instead -- a different fault to
    // chase (a loose connector making/breaking) than steady EMI pickup.
    static string PeriodNote(int transitions, int gapMin, int gapMax, int n)
    {
        if (transitions <= 1) return "";
        double avgMs = (double)n / transitions;
        bool consistent = gapMax <= gapMin * 3 || gapMax - gapMin <= 5;
        bool mainsRange = avgMs is >= 5 and <= 15;
        string kind = consistent && mainsRange
            ? "PERIODIC, consistent with 50Hz mains hum on an open/floating wire"
            : consistent
                ? "periodic but not at mains frequency -- check for a different noise source nearby"
                : "IRREGULAR -- more consistent with an intermittent/flaky mechanical connection than steady noise pickup";
        return $"    -> {transitions} transitions, gaps {gapMin}-{gapMax}ms (avg ~{avgMs:F1}ms): {kind}.";
    }

    // Supplemental to the digital high/low counts. A digital "high" only
    // means above the ~0.6*Vcc threshold, so: a weak/resistive
    // connection reads a narrow band well below the ~4700-5100mV a
    // healthy line shows; a wide min-max swing is the signature of a
    // genuinely open/floating wire picking up mains hum, even across
    // samples that all happened to read digitally high.
    const int WeakMvThreshold = 4000;
    const int NoisySpreadThreshold = 500;

    // Prints one line's verdict; true if it is OK.
    static bool Report(string name, int hiPu, int hiNp, int n, int mvPuMin, int mvPuMax, int mvNpMin, int mvNpMax,
        int npTransitions, int npGapMin, int npGapMax)
    {
        string pu = Classify(hiPu, n), np = Classify(hiNp, n);
        int spreadNp = mvNpMax - mvNpMin;
        bool ok = pu == "high" && np == "high" && spreadNp < NoisySpreadThreshold && mvNpMin >= WeakMvThreshold;
        string verdict = (pu, np) switch
        {
            ("high", "high") when spreadNp >= NoisySpreadThreshold =>
                $"NOISY/FLOATING -- reads digitally high throughout, but swings {mvNpMin}-{mvNpMax}mV without the internal pull-up (mains-hum signature of an open/disconnected wire, not a real connection).",
            ("high", "high") when mvNpMin < WeakMvThreshold =>
                $"WEAK -- steady but only {mvNpMin}-{mvNpMax}mV without the internal pull-up (expect ~4700-5100mV). Check the pull-up resistor / connector on this line.",
            ("high", "high") => "OK -- an external pull-up is reaching this line.",
            ("high", "low")  => "External pull-up MISSING -- only the AVR's internal pull-up held it high. Check the pull-up / connector on this line.",
            ("high", "floating") => "Floating once the internal pull-up is removed -- no solid connection to a pull-up or ground. Likely a broken/loose wire.",
            ("low", "low")   => "STUCK LOW -- shorted to GND (strong enough to beat even the internal pull-up).",
            ("floating", _)  => "Unstable even WITH the internal pull-up on -- check for an intermittent short or marginal connection.",
            _ => $"Inconsistent result (pu={pu}, no-pu={np}) -- re-run.",
        };
        Console.WriteLine($"  {name}: pull-up {hiPu}/{n} high ({mvPuMin}-{mvPuMax}mV), no pull-up {hiNp}/{n} high ({mvNpMin}-{mvNpMax}mV) -- {verdict}");
        string period = PeriodNote(npTransitions, npGapMin, npGapMax, n);
        if (period.Length > 0) Console.WriteLine(period);
        return ok;
    }

    void GenerateTraffic()
    {
        Console.WriteLine();
        Console.WriteLine("Every attempt clocks out address+R/W on SCL/SDA regardless of whether");
        Console.WriteLine("anything ACKs -- point a scope/logic analyzer at the bus before starting.");
        if (!TryPromptVaddr(out byte vaddr)) return;
        Console.Write("Duration in seconds [5]: ");
        string? input = Console.ReadLine()?.Trim();
        int seconds = int.TryParse(input, out int s) && s > 0 ? s : 5;

        Console.WriteLine($"Hammering 0x{vaddr:X2} for {seconds}s. Press any key to stop early.");

        int attempts = 0, successes = 0;
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline && !Console.KeyAvailable)
        {
            attempts++;
            if (arduino.McpReadPort(vaddr, 'A') >= 0) successes++;
        }
        if (Console.KeyAvailable) Console.ReadKey(intercept: true);

        Console.WriteLine($"  {attempts} attempt(s), {successes} succeeded.");
        Console.WriteLine();
    }

    void FlipPort()
    {
        Console.WriteLine();
        Console.WriteLine("Inverts the whole port's output latch once (0xFF<->0x00 per bit) --");
        Console.WriteLine("only bits actually configured as outputs will visibly change.");
        Console.WriteLine("Stays flipped until you run this again.");
        if (!TryPromptVaddr(out byte vaddr)) return;
        if (!TryPromptPort(out char port)) return;

        int current = arduino.McpReadPort(vaddr, port);
        if (current < 0) { Console.WriteLine("  No response."); return; }

        byte next = (byte)~current;
        Console.WriteLine(arduino.McpWritePort(vaddr, port, next)
            ? $"  0x{vaddr:X2} port {port}: 0x{current:X2} -> 0x{next:X2}."
            : "  Write failed -- no response.");
        Console.WriteLine();
    }

    // MCP23017 register addresses (BANK=0, the power-on default).
    static byte IodirReg(char port) => port == 'A' ? (byte)0x00 : (byte)0x01;
    static byte OlatReg(char port) => port == 'A' ? (byte)0x14 : (byte)0x15;

    // Hex plus one column per bit, bit 7 first (matches the hex digit order).
    // `labels` optionally renders each bit as text (e.g. in/out) instead of 0/1.
    static void PrintBits(string name, int v, Func<bool, string>? labels = null)
    {
        labels ??= b => b ? "1" : "0";
        var cols = Enumerable.Range(0, 8).Reverse().Select(i => labels((v & (1 << i)) != 0).PadLeft(4));
        Console.WriteLine($"  {name,-6} 0x{v:X2}  {string.Join("", cols)}");
    }

    static void PrintBitHeader() =>
        Console.WriteLine($"  {"",-6}       {string.Join("", Enumerable.Range(0, 8).Reverse().Select(i => $"b{i}".PadLeft(4)))}");

    void ReadPort()
    {
        Console.WriteLine();
        if (!TryPromptVaddr(out byte vaddr)) return;
        if (!TryPromptPort(out char port)) return;

        Console.Write("Poll interval in ms [200]: ");
        string? input = Console.ReadLine()?.Trim();
        int intervalMs = int.TryParse(input, out int ms) && ms > 0 ? ms : 200;

        Console.WriteLine($"  0x{vaddr:X2} port {port}, every {intervalMs}ms -- new line on each change. Any key to stop.");
        PrintBitHeader();

        int last = -2; // never equals a real read (-1) or any byte value, forces first print
        while (!Console.KeyAvailable)
        {
            int v = arduino.McpReadPort(vaddr, port);
            if (v != last)
            {
                if (v >= 0) PrintBits("GPIO", v);
                else Console.WriteLine("  No response.");
                last = v;
            }
            Thread.Sleep(intervalMs);
        }
        Console.ReadKey(intercept: true);
        Console.WriteLine();
    }

    void SetDirection() =>
        ReadSetMask("IODIR", "bit 1 = input, 0 = output", IodirReg, b => b ? "in" : "out", arduino.McpSetDirection);

    // Only has an effect on bits configured as inputs (~100k internal pull-up).
    void SetPullup() =>
        ReadSetMask("GPPU", "bit 1 = pull-up on, 0 = off; inputs only", port => port == 'A' ? (byte)0x0C : (byte)0x0D,
            b => b ? "on" : "-", arduino.McpSetPullup);

    // Shared read-show-then-optionally-write flow for a per-port mask register.
    void ReadSetMask(string reg, string legend, Func<char, byte> regAddr,
        Func<bool, string> labels, Func<byte, char, byte, bool> write)
    {
        Console.WriteLine();
        if (!TryPromptVaddr(out byte vaddr)) return;
        if (!TryPromptPort(out char port)) return;

        int current = arduino.McpReadRegister(vaddr, regAddr(port));
        if (current < 0) { Console.WriteLine("  No response."); return; }
        Console.WriteLine($"  0x{vaddr:X2} port {port} {reg} ({legend}):");
        PrintBitHeader();
        PrintBits(reg, current, labels);

        Console.Write($"New {reg} mask (hex, Enter = keep): ");
        string? input = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(input)) { Console.WriteLine("  Unchanged."); Console.WriteLine(); return; }
        if (!byte.TryParse(input, System.Globalization.NumberStyles.HexNumber, null, out byte mask))
        {
            Console.WriteLine("  Not a valid hex byte.");
            return;
        }

        if (!write(vaddr, port, mask)) { Console.WriteLine("  Failed -- no response."); return; }
        int readBack = arduino.McpReadRegister(vaddr, regAddr(port));
        if (readBack < 0) { Console.WriteLine("  Written, but read-back failed."); return; }
        PrintBits(reg, readBack, labels);
        Console.WriteLine();
    }

    // Toggles against OLAT (the output latch), not GPIO: GPIO is the live pin
    // level, which for an output driving a load can read back differently from
    // what was written. MBIT also forces the bit to output, so this works on
    // a bit that's currently configured as input.
    void ToggleBit()
    {
        Console.WriteLine();
        if (!TryPromptVaddr(out byte vaddr)) return;
        if (!TryPromptPort(out char port)) return;

        Console.WriteLine($"  0x{vaddr:X2} port {port}:");
        PrintBitHeader();
        int olat = arduino.McpReadRegister(vaddr, OlatReg(port));
        if (olat < 0) { Console.WriteLine("  No response."); return; }
        PrintBits("OLAT", olat);
        PrintGpio();

        // GPIO = actual pin level; OLAT = what was commanded. A mismatch on
        // an output bit means something external is overriding the pin.
        void PrintGpio()
        {
            int gpio = arduino.McpReadPort(vaddr, port);
            if (gpio < 0) Console.WriteLine("  GPIO   read failed.");
            else PrintBits("GPIO", gpio);
        }

        while (true)
        {
            Console.Write("Bit to toggle (0-7, Enter = done): ");
            string? input = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(input)) break;
            if (!int.TryParse(input, out int bit) || bit is < 0 or > 7) { Console.WriteLine("  Must be 0-7."); continue; }

            bool on = (olat & (1 << bit)) == 0;
            if (!arduino.McpSetBit(vaddr, port, bit, on)) { Console.WriteLine("  Failed -- no response."); continue; }

            int after = arduino.McpReadRegister(vaddr, OlatReg(port));
            if (after < 0) { Console.WriteLine($"  Bit {bit} -> {(on ? 1 : 0)}, but read-back failed."); continue; }
            olat = after;
            PrintBits("OLAT", olat);
            PrintGpio();
        }
        Console.WriteLine();
    }
}
