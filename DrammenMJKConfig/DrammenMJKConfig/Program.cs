using DrammenMJKConfig;

Console.WriteLine("DrammenMJKConfig — Arduino Configuration Tool");
Console.WriteLine("==============================================");
Console.WriteLine();

// Every relative path from here on (boards.json, hardware.json,
// SystemConfig.json and paths typed at prompts) means the config folder.
if (ConfigFolder.Find(AppContext.BaseDirectory) is not { } configFolder)
{
    Console.WriteLine($"Can't find the repo root (.git) above {AppContext.BaseDirectory} -- run the tool from its git clone.");
    return;
}
Directory.SetCurrentDirectory(configFolder);
Console.WriteLine($"Config folder: {configFolder}");

const string BoardsPath = "boards.json";
try
{
    BoardConfig.Load(BoardsPath);
}
catch (Exception ex)
{
    Console.WriteLine($"Failed to load {BoardsPath}: {ex.Message}");
    return;
}

var connected = PortSelector.Connect();
if (connected == null) return;
using var conn = connected.Value.Conn;
var arduino = connected.Value.Device;

Console.WriteLine($"Connected on {connected.Value.PortName}. SVB: {BoardConfig.SvbName}");

// Surface Test/Prod mode up front -- in Test mode every I2C/MCP command
// (Motor scan, Operate, Bench test's raw pin tools) will silently report
// "no response" since the board never touches the TWI peripheral at all.
// Without this banner that looks like a hardware fault, not a mode setting.
bool? prod = arduino.IsProdMode();
Console.WriteLine(prod switch
{
    true => "Mode: PROD (I2C active).",
    false => "Mode: TEST (I2C OFF -- board won't respond on the bus. Config -> 4 -> M to switch to Prod.)",
    null => "Mode: unknown -- no response querying SI.",
});

// The firmware's runtime loop (panel drives pens and LEDs) would fight
// Operate, the scans and the bench tests over the same pins: pause it while
// connected, and again after any reconnect (reopening the port reboots the board).
if (prod == true)
{
    conn.ReconnectCommand = "RT 0";
    Console.WriteLine(arduino.SetRuntime(false)
        ? "Runtime loop paused while connected (resumes on Quit)."
        : "Runtime loop: no answer to RT -- old firmware? The panel may still drive pens.");
}
Console.WriteLine();
Console.WriteLine("Ready.");
Console.WriteLine();

// Composition root: every session gets the board (and what else it needs) here.
var io = new PinIo(arduino);
var store = new SystemConfigStore(arduino);
var switchTable = new SwitchTable(io, store);
var config = new ConfigSession(arduino, io, store);
var hardwareConfig = new HardwareConfigSession(arduino);
var panelScan = new PanelScanSession(io, store);
var panelEdit = new PanelEditSession(panelScan);
var panelBench = new PanelBenchSession(io, panelScan);
var panelLedVerify = new PanelLedVerifySession(io, panelScan);
var panelLedSync = new PanelLedSyncSession(io, panelScan);
var systemConfig = new SystemConfigSession(arduino);
var switchEdit = new SwitchEditSession(store, switchTable);
var benchTest = new BenchTestSession(arduino);
var dreieskive = new DreieskiveSession(io, store);
var command = new CommandSession(arduino, io, store, dreieskive);
var status = new StatusSession(arduino, io, switchTable);
var runtime = new RuntimeSession(arduino, store);

// The firmware only reports an EEPROM layout mismatch; the user decides here.
config.CheckLayout();

// Each group is its own submenu; Q goes back to the config menu.
Action Group(string title, List<(char, string, Action)> items) => () =>
{
    Console.WriteLine();
    Console.WriteLine($"--- {title} ---");
    new Menu(items, quitOption: ('Q', "Back")).Run();
};

var configMenu = new Menu(
    [
        ('1', "Files — hardware.json upload/download, SystemConfig.json backup/restore", Group("Files",
        [
            ('H', "Hardware config (upload/download hardware.json)", hardwareConfig.Run),
            ('J', "System Config Backup (backup/restore SystemConfig.json)", systemConfig.Run),
        ])),
        ('2', "Board scans — motors, signals, track detection, dreieskive", Group("Board scans",
        [
            ('1', "Motor scan — find switch motors + feedback", config.MotorScan),
            ('F', "Feedback scan — find feedback only, for a switch whose motor is known", config.FeedbackScan),
            ('2', "Signal scan — which signal lamp pin is Red/Green1/Green2", config.SignalScan),
            ('3', "Track detection — set which level means train present", config.TrackDetectionScan),
            ('D', "Dreieskive test — run it each way, set which is clockwise", dreieskive.Run),
            ('E', "Edit switch config — fix labeling/polarity mistakes", switchEdit.Run),
        ])),
        ('3', "Panel — LED and switch scans, edit, LED and bench tests", Group("Panel",
        [
            ('1', "Panel LED scan — which LED is which pens Rett/Avvik / signal lamp", panelScan.LedScan),
            ('2', "Panel switch scan — which input is which pens / dreieskive / green request", panelScan.SwitchScan),
            ('E', "Edit panel config — fix labeling/polarity mistakes", panelEdit.Run),
            ('L', "Panel LEDs — view by pens/board, on/off test", panelLedVerify.Run),
            ('K', "Panel LED sync — drive LEDs live from panel switches (no motor needed)", panelLedSync.Run),
            ('P', "Panel bench test — all/single LEDs, live switch view", panelBench.Run),
        ])),
        ('4', "Arduino — verify/erase EEPROM, Test/Prod mode, restart", Group("Arduino",
        [
            ('V', "Verify EEPROM — check config for broken references/pins", config.VerifyEeprom),
            ('R', "Reset: erase all config from EEPROM", config.ResetConfig),
            ('M', "Test/Prod mode — enable/disable I2C at boot", config.ModeConfig),
            ('A', "Restart Arduino (watchdog reset, re-runs setup())", config.Restart),
        ])),
        ('5', "Low level — raw MCP23017 pins and I2C bus diagnostics (Bench test)", benchTest.Run),
    ],
    quitOption: ('Q', "Exit config mode")
);

void RunConfig()
{
    Console.WriteLine();
    Console.WriteLine("=== Config Mode ===");
    configMenu.Run();
    Console.WriteLine("Exiting config mode.");
    Console.WriteLine();
}

new Menu(
    [
        ('C', "Config mode", RunConfig),
        ('O', "Operate — drive motors, signals, status lights", command.Run),
        ('S', "Status — EEPROM summary", status.Run),
        ('R', "Runtime — run the panel loop while connected, watch the switches", runtime.Run),
    ],
    quitOption: ('Q', "Quit")
).Run();

if (prod == true && arduino.SetRuntime(true))
    Console.WriteLine("Runtime loop resumed: the panel drives the layout.");
Console.WriteLine("Goodbye.");
