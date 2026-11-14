using System.Globalization;

namespace DrammenMJKConfig;

// Typed wrapper around ArduinoConnection: one method per serial command. The
// EEPROM layout is known only to the firmware; the PC reads and writes it as
// SCU/SCD record lines (SystemConfigJson). See PLAN_Phase3.md, section 3.
sealed class ArduinoDevice : IArduinoDevice
{
    readonly ArduinoConnection _conn;

    public const byte Unset = 0xFF;

    public ArduinoDevice(ArduinoConnection conn) => _conn = conn;

    // Send a line command and capture one response line.
    string? Ask(string cmd, int timeoutMs = 500)
    {
        _conn.StartCapture();
        try
        {
            _conn.SendLine(cmd);
            return _conn.GetCapturedLine(timeoutMs)?.Trim();
        }
        finally { _conn.StopCapture(); }
    }

    // -------------------------------------------------------------------------
    // Connection
    // -------------------------------------------------------------------------

    public bool Ping() => Ask("PING", 1000) == "PONG";

    // Minimal sanity check -- Phase 1 firmware has no site-specific fields to
    // report (no compiled-in board topology), so this just confirms a sane reply.
    public bool Init()
    {
        string? resp = Ask("SI", 1000);
        return resp != null && resp.StartsWith("SITE", StringComparison.Ordinal);
    }

    // Test/Prod mode (see Firmware.ino's ADDR_MODE). Test (the default,
    // including a blank/erased EEPROM byte) never touches the TWI peripheral
    // -- SDA/SCL stay plain pulled-up inputs -- so bench diagnostics (I2CD
    // etc.) can safely characterize a new install's wiring before anything
    // is allowed to actually drive the bus. Prod fires up I2C immediately at
    // boot, same as before this gate existed. Returns null on no response.
    public bool? IsProdMode() => SiField("MODE") switch { "P" => true, "T" => false, _ => null };

    // EEPROM layout version stored on the board and the one the firmware
    // expects (SI). Null on no response or an old firmware.
    public (int Stored, int Expected)? Layout()
    {
        string[]? p = SiFields();
        int i = p == null ? -1 : Array.IndexOf(p, "LAYOUT");
        return i >= 0 && i + 2 < p!.Length
            && int.TryParse(p[i + 1], NumberStyles.HexNumber, null, out int stored)
            && int.TryParse(p[i + 2], NumberStyles.HexNumber, null, out int expected)
            ? (stored, expected) : null;
    }

    // "SITE 1 MODE P LAYOUT 0002 0002"
    string[]? SiFields() => Ask("SI", 1000)?.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    string? SiField(string key)
    {
        string[]? p = SiFields();
        int i = p == null ? -1 : Array.IndexOf(p, key);
        return i >= 0 && i + 1 < p!.Length ? p[i + 1] : null;
    }

    // Only writes the stored EEPROM byte -- takes effect on the next reset
    // (RST), never live, so a mode change can't interrupt a bring-up
    // sequence or a switch mid-throw. Caller is responsible for telling the
    // user to reset/power-cycle.
    public bool SetMode(bool prod) => Ask($"SETMODE {(prod ? 'P' : 'T')}") == "OK";

    // -------------------------------------------------------------------------
    // Virtual addressing — vaddr = bus*0x10 + real_i2c_address
    // -------------------------------------------------------------------------
    public static byte VirtualAddress(int bus, byte realAddr) => (byte)(bus * 0x10 + realAddr);

    // -------------------------------------------------------------------------
    // EEPROM
    // -------------------------------------------------------------------------

    // Erases the whole EEPROM except the Test/Prod mode byte and writes the
    // firmware's layout version (EC). Up to ~3.5 s for 1 KB of EEPROM.
    public bool EepromErase() => Ask("EC", 8000) == "OK";

    // -------------------------------------------------------------------------
    // Raw chip access -- Bench Test and the panel scans' IODIR reads.
    // -------------------------------------------------------------------------

    public bool McpSetDirection(byte vaddr, char port, byte mask) =>
        Ask($"MDIR {vaddr:X2} {port} {mask:X2}") == "OK";

    public bool McpSetPullup(byte vaddr, char port, byte mask) =>
        Ask($"MPU {vaddr:X2} {port} {mask:X2}") == "OK";

    public bool McpWritePort(byte vaddr, char port, byte val) =>
        Ask($"MW {vaddr:X2} {port} {val:X2}") == "OK";

    // Returns -1 on error.
    public int McpReadPort(byte vaddr, char port)
    {
        string? resp = Ask($"MR {vaddr:X2} {port}");
        if (resp != null && byte.TryParse(resp, NumberStyles.HexNumber, null, out byte val))
            return val;
        return -1;
    }

    // Generic MCP register read (MRR). Diagnostic only -- lets a bring-up
    // tool read IODIR/OLAT/GPPU to confirm a pin's configured direction and
    // latch, not just its live GPIO level. Common regs (BANK=0): IODIRA 0x00,
    // IODIRB 0x01, GPPUA 0x0C, OLATA 0x14, OLATB 0x15. Returns -1 on error.
    public int McpReadRegister(byte vaddr, byte reg)
    {
        string? resp = Ask($"MRR {vaddr:X2} {reg:X2}");
        if (resp != null && byte.TryParse(resp, NumberStyles.HexNumber, null, out byte val))
            return val;
        return -1;
    }

    // Mux presence check (MUX). The firmware ignores the mux's ACK when it
    // selects a bus, so this is the only way to tell whether one is fitted.
    // Raw reply: "ACK <ctrl>" (control byte = channel bits last selected),
    // "NACK <code>" (2 = nothing at 0x70, 5 = bus timeout), or "ERR ..."
    // in test mode. Null on no response.
    public string? MuxCheck() => Ask("MUX");

    // Writes the mux control byte (bit n = channel n, 0 = none), so I2CD
    // measures that bus segment. Holds until the next MCP access, which
    // selects its own bus.
    public bool MuxSelect(byte ctrl) => Ask($"MUX {ctrl:X2}") == "OK";

    // SDA/SCL bus diagnostic (I2CD). The firmware briefly detaches the TWI
    // peripheral and samples both lines as plain GPIO over ~1s per phase --
    // first with the AVR's internal pull-up enabled, then with it disabled
    // -- so a cable run that worked on the bench (short cable) but not once
    // installed can be told apart from a bad board: steady high both ways is
    // healthy; high only with the internal pull-up means no external
    // pull-up is reaching the Arduino; steady low both ways is a short to
    // GND; a mix is a floating/broken wire. Also carries min/max
    // analogRead()-derived millivolts per phase, sampled across that same
    // second -- supplemental to the high/low counts: a weak/resistive
    // connection reads a narrow band well below the ~4.7-5.1V a healthy line
    // shows, while a wide swing (picking up mains hum) is the signature of a
    // genuinely open/floating wire even on samples that happened to read
    // digitally high throughout. Finally, for the no-pull-up phase, the
    // transition count and min/max gap (ms) between consecutive digital
    // transitions -- piggybacked on the same 1ms-spaced samples used for the
    // high-count, so every gap is directly in ms. A real 50Hz pickup crosses
    // the logic threshold roughly every ~10ms fairly consistently (narrow
    // min/max gap); an intermittent mechanical connection shows irregular,
    // unrelated gaps instead. Returns null on no response.
    public sealed record I2cDiagResult(
        int SdaHighWithPullup, int SdaHighNoPullup, int SclHighWithPullup, int SclHighNoPullup, int Samples,
        int SdaMvPuMin, int SdaMvPuMax, int SdaMvNpMin, int SdaMvNpMax,
        int SclMvPuMin, int SclMvPuMax, int SclMvNpMin, int SclMvNpMax,
        int SdaNpTransitions, int SdaNpGapMinMs, int SdaNpGapMaxMs,
        int SclNpTransitions, int SclNpGapMinMs, int SclNpGapMaxMs);

    public I2cDiagResult? I2CDiagnostic()
    {
        // ~2s of firmware-side sampling (two ~1s phases) plus serial margin.
        string? resp = Ask("I2CD", 5000);
        if (resp == null) return null;
        var p = resp.Split(' ');
        if (p.Length != 19) return null;
        var v = new int[19];
        for (int i = 0; i < 19; i++)
            if (!int.TryParse(p[i], out v[i])) return null;
        return new I2cDiagResult(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8], v[9], v[10], v[11], v[12],
            v[13], v[14], v[15], v[16], v[17], v[18]);
    }

    // Returns the changed byte value, or -1 on timeout/error.
    public bool McpSetBit(byte vaddr, char port, int bit, bool val) =>
        Ask($"MBIT {vaddr:X2} {port} {bit} {(val ? 1 : 0)}") == "OK";

    public int PinsRead(byte vaddr) =>
        ushort.TryParse(Ask($"PR {vaddr:X2}"), NumberStyles.HexNumber, null, out ushort pins) ? pins : -1;

    public bool PinsWrite(byte vaddr, ushort mask, ushort value) =>
        Ask($"PW {vaddr:X2} {mask:X4} {value:X4}") == "OK";

    // -------------------------------------------------------------------------
    // Switch-table read -- feedback position of a scanned pens (SR).
    // -------------------------------------------------------------------------

    public enum SwitchState { Rett, Avvik, Between, Fault, Error }

    public SwitchState ReadSwitch(int slot)
    {
        string? resp = Ask($"SR {slot}");
        if (resp == null || resp.StartsWith("ERR", StringComparison.Ordinal)) return SwitchState.Error;
        return ParseState(resp);
    }

    static SwitchState ParseState(string s) => s switch
    {
        "RETT" => SwitchState.Rett,
        "AVVIK" => SwitchState.Avvik,
        "BETWEEN" => SwitchState.Between,
        "FAULT" => SwitchState.Fault,
        _ => SwitchState.Error,
    };

    // -------------------------------------------------------------------------
    // Bulk transfer: HWU (hardware.json) and SCU (SystemConfig.json) share the
    // same READY / line-OK / END-STORED handshake.
    // -------------------------------------------------------------------------

    // Null on success, else what failed.
    string? BulkSend(string command, IEnumerable<string> lines)
    {
        _conn.StartCapture();
        try
        {
            _conn.SendLine(command);
            if (_conn.GetCapturedLine(1500)?.Trim() != "READY") return $"no READY after {command}";
            foreach (string line in lines)
            {
                _conn.SendLine(line);
                if (_conn.GetCapturedLine(1500)?.Trim() != "OK") return $"line '{line}' not accepted";
            }
            _conn.SendLine("END");
            return _conn.GetCapturedLine(2000)?.Trim() == "STORED" ? null : "storage not confirmed";
        }
        finally { _conn.StopCapture(); }
    }

    public string? HardwareConfigSend(IEnumerable<HardwareConfig.ResolvedChip> chips) =>
        BulkSend("HWU", chips.Select(c => $"{c.VAddr:X2} {c.IodirA:X2} {c.IodirB:X2} {c.GppuA:X2} {c.GppuB:X2}"));

    // Board hardware table rows (HWD). Null on timeout or if any row doesn't
    // parse -- a partial table must never pass for the whole one. Reads on
    // to END either way so leftover rows can't leak into the next command.
    public List<HardwareConfig.ResolvedChip>? HardwareConfigDownload()
    {
        var rows = new List<HardwareConfig.ResolvedChip>();
        bool bad = false;
        _conn.StartCapture();
        try
        {
            _conn.SendLine("HWD");
            while (true)
            {
                string? line = _conn.GetCapturedLine(2000)?.Trim();
                if (line == null) return null;
                if (line == "END") return bad ? null : rows;
                if (HardwareConfig.ResolvedChip.Parse(line) is { } chip) rows.Add(chip);
                else bad = true;
            }
        }
        finally { _conn.StopCapture(); }
    }

    public string? SystemConfigSend(IEnumerable<string> lines) => BulkSend("SCU", lines);

    // Whole SCD dump as lines (without the END marker). Null on timeout.
    public List<string>? SystemConfigDownload()
    {
        var lines = new List<string>();
        _conn.StartCapture();
        try
        {
            _conn.SendLine("SCD");
            while (true)
            {
                string? line = _conn.GetCapturedLine(2000)?.Trim();
                if (line == null) return null;
                if (line == "END") return lines;
                lines.Add(line);
            }
        }
        finally { _conn.StopCapture(); }
    }

    // -------------------------------------------------------------------------
    // Misc
    // -------------------------------------------------------------------------

    public bool SetRuntime(bool on) => Ask($"RT {(on ? 1 : 0)}") == "OK";

    public RuntimeStatus? GetRuntimeStatus() => RuntimeStatus.Parse(Ask("RT"));

    public void SoftReset() => _conn.SendLine("RST");
}
