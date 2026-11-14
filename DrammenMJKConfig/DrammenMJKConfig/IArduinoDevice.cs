namespace DrammenMJKConfig;

// The board's serial protocol, as the sessions use it. An interface so tests
// can replace the real board (see ArduinoDevice for what each command does).
interface IArduinoDevice
{
    bool Ping();
    bool Init();
    bool? IsProdMode();
    (int Stored, int Expected)? Layout();
    bool SetMode(bool prod);

    bool EepromErase();

    bool McpSetDirection(byte vaddr, char port, byte mask);
    bool McpSetPullup(byte vaddr, char port, byte mask);
    bool McpWritePort(byte vaddr, char port, byte val);
    int McpReadPort(byte vaddr, char port);
    int McpReadRegister(byte vaddr, byte reg);
    ArduinoDevice.I2cDiagResult? I2CDiagnostic();
    string? MuxCheck();
    bool MuxSelect(byte ctrl);
    bool McpSetBit(byte vaddr, char port, int bit, bool val);

    // Pin layer: all 16 pins of a chip (bit 0 = A0, -1 on error), and a
    // masked write of both ports in one transaction.
    int PinsRead(byte vaddr);
    bool PinsWrite(byte vaddr, ushort mask, ushort value);

    ArduinoDevice.SwitchState ReadSwitch(int slot);

    string? HardwareConfigSend(IEnumerable<HardwareConfig.ResolvedChip> chips);
    List<HardwareConfig.ResolvedChip>? HardwareConfigDownload();
    string? SystemConfigSend(IEnumerable<string> lines);
    List<string>? SystemConfigDownload();

    // Firmware runtime loop (panel drives the layout): pause while the tool is connected.
    bool SetRuntime(bool on);
    RuntimeStatus? GetRuntimeStatus();

    void SoftReset();
}
