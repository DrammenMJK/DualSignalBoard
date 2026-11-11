namespace DrammenMJKConfig;

// Pin layer on the PC (PLAN_Phase3.md, 3.3): reads and writes pins by
// address. One PR or PW per chip; the firmware turns that into one I2C
// transaction over both ports. Device code goes through this, never ports.
sealed class PinIo(IArduinoDevice arduino)
{
    // All 16 levels of one chip (bit 0 = A0), -1 on I2C error.
    public int ReadChip(byte vaddr) => arduino.PinsRead(vaddr);

    // Which of a chip's 16 pins are inputs (IODIR, 1 = input), -1 on I2C error.
    public int ReadInputMask(byte vaddr)
    {
        int a = arduino.McpReadRegister(vaddr, 0x00), b = arduino.McpReadRegister(vaddr, 0x01);
        return a < 0 || b < 0 ? -1 : a | (b << 8);
    }

    // Pins of these chips whose direction matches, from the chips that answer
    // only. A chip that doesn't (not connected, cable fault) goes to `missing`.
    public List<Pin> PinsOf(IEnumerable<byte> vaddrs, bool inputs, out List<byte> missing)
    {
        var pins = new List<Pin>();
        missing = [];
        foreach (byte v in vaddrs)
        {
            int mask = ReadInputMask(v);
            if (mask < 0) { missing.Add(v); continue; }
            pins.AddRange(Enumerable.Range(0, 16).Select(i => new Pin(v, i)).Where(p => p.IsHighIn(mask) == inputs));
        }
        return pins;
    }

    public static string Chips(IEnumerable<byte> vaddrs) => string.Join(", ", vaddrs.Select(v => $"0x{v:X2}"));

    // Null on I2C error.
    public bool? Read(Pin pin) => ReadChip(pin.VAddr) is var pins and >= 0 ? pin.IsHighIn(pins) : null;

    // Pins on the same chip change together in one write. False if any
    // chip's write failed.
    public bool Write(params (Pin Pin, bool High)[] levels)
    {
        bool ok = true;
        foreach (var chip in levels.GroupBy(l => l.Pin.VAddr))
        {
            ushort mask = 0, value = 0;
            foreach (var (pin, high) in chip)
            {
                mask |= pin.Mask;
                if (high) value |= pin.Mask;
            }
            ok &= arduino.PinsWrite(chip.Key, mask, value);
        }
        return ok;
    }
}
