using System.Text.Json;
using System.Text.Json.Serialization;

namespace DrammenMJKConfig;

// ---------------------------------------------------------------------------
// boards.json DTOs. Each board lists its chips and the devices it holds, with
// pins named as on the schematic: "A0".."B7" on the board's first chip, or
// "0x21:B3" for another of its chips (real I2C address). Any device can sit on
// any pin (PLAN_Phase3.md, section 3).
// ---------------------------------------------------------------------------
sealed class BoardDeclaration
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("bus")] public int Bus { get; set; } // production bus -- ignored when addressMode=test
    [JsonPropertyName("chips")] public List<string> Chips { get; set; } = new(); // real I2C addresses, e.g. "0x20"
    [JsonPropertyName("switches")] public List<string> Switches { get; set; } = new(); // pens labels
    // Motor pin(s) per switch, same order as `switches`: "B1" or "A0+A1"
    // (two-pin drive). Left out while the wiring isn't known yet.
    [JsonPropertyName("motors")] public List<string>? Motors { get; set; }
    [JsonPropertyName("dreieskive")] public List<string>? Dreieskive { get; set; } // its 2 motor pins
    [JsonPropertyName("statusLed")] public string? StatusLed { get; set; }
    [JsonPropertyName("signal")] public List<string>? Signal { get; set; } // 3 lamp pins, any order (Signal Scan finds the colors)
    [JsonPropertyName("inverterEnable")] public string? InverterEnable { get; set; }
    [JsonPropertyName("trackDetect")] public string? TrackDetect { get; set; }
    // Has panel switches/LEDs, found by the panel scans.
    [JsonPropertyName("panel")] public bool Panel { get; set; }

    // Catches keys from the old schema (category, motorBits, ...) instead of
    // silently ignoring them.
    [JsonExtensionData] public Dictionary<string, JsonElement>? Unknown { get; set; }
}

sealed class SvbDeclaration
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("number")] public int Number { get; set; }
}

sealed class BoardsFile
{
    [JsonPropertyName("_todo")] public List<string> Todo { get; set; } = new();
    // "test": every chip resolves as bus 0 regardless of declared `bus`
    // (bench, no mux). "prod": declared `bus` is used.
    [JsonPropertyName("addressMode")] public string AddressMode { get; set; } = "test";
    [JsonPropertyName("svb")] public SvbDeclaration Svb { get; set; } = new();
    [JsonPropertyName("boards")] public List<BoardDeclaration> Boards { get; set; } = new();
}

// ---------------------------------------------------------------------------
// Domain model, resolved from BoardsFile: every pin carries its vaddr.
// ---------------------------------------------------------------------------

// Motor null: wiring not declared yet.
sealed record BoardSwitch(string Label, MotorPins? Motor);

// Index = position in boards.json; the firmware's per-board device tables
// (status LED, signal, inverter enable, track detection) are keyed by it.
sealed record Board(
    string Name,
    int Index,
    IReadOnlyList<byte> VAddrs,
    IReadOnlyList<BoardSwitch> Switches,
    (Pin A, Pin B)? Dreieskive = null,
    Pin? StatusLed = null,
    IReadOnlyList<Pin>? Signal = null,
    Pin? InverterEnable = null,
    Pin? TrackDetect = null,
    bool HasPanel = false)
{
    public bool HasMotors => Switches.Any(s => s.Motor != null);

    // Outputs the board's declared devices drive. The panel LED scan never
    // lights these: one could be a motor pin.
    public IEnumerable<Pin> DeclaredOutputs =>
        Switches.SelectMany(s => s.Motor is { } m ? m.Levels(true).Select(l => l.Pin) : [])
            .Concat(Dreieskive is { } d ? [d.A, d.B] : [])
            .Concat(Signal ?? [])
            .Concat(new[] { StatusLed, InverterEnable }.OfType<Pin>());
}

static class BoardConfig
{
    const int DeviceTableSize = 16; // Firmware.ino DEV_CAP

    static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string SvbName { get; private set; } = "(not loaded)";
    public static IReadOnlyList<Board> Boards { get; private set; } = [];
    public static IEnumerable<Board> MotorBoards => Boards.Where(b => b.HasMotors);
    public static IEnumerable<Board> PanelBoards => Boards.Where(b => b.HasPanel);

    public static void Load(string path)
    {
        var file = JsonSerializer.Deserialize<BoardsFile>(File.ReadAllText(path), ReadOptions) ?? new BoardsFile();
        ApplyBoardsFile(file);
    }

    // Split out from Load() so tests can build a BoardsFile in memory.
    public static void ApplyBoardsFile(BoardsFile file)
    {
        bool testMode = file.AddressMode != "prod";
        if (file.Boards.Count > DeviceTableSize)
            throw new InvalidOperationException($"boards.json: {file.Boards.Count} boards, the firmware holds {DeviceTableSize}.");
        var boards = file.Boards.Select((b, i) => Resolve(b, i, testMode)).ToList();

        var dupes = boards.SelectMany(b => b.Switches.Select(s => (s.Label, b.Name)))
            .GroupBy(x => x.Label).Where(g => g.Count() > 1).ToList();
        if (dupes.Count > 0)
            throw new InvalidOperationException("Pens labels must be unique across all boards (everything finds a pens by its label). Duplicates: " +
                string.Join("; ", dupes.Select(g => $"'{g.Key}' on {string.Join(" and ", g.Select(x => x.Name))}")));

        SvbName = file.Svb.Name;
        Boards = boards;
    }

    // Config typos fail here, at startup, instead of halfway through a scan.
    static Board Resolve(BoardDeclaration b, int index, bool testMode)
    {
        InvalidOperationException Bad(string problem) => new($"boards.json, board '{b.Name}': {problem}.");

        if (b.Unknown is { Count: > 0 } unknown)
            throw Bad($"unknown key(s) {string.Join(", ", unknown.Keys)} -- see PLAN_Phase3.md 3.5.4 for the schema");
        if (b.Motors != null && b.Motors.Count != b.Switches.Count)
            throw Bad($"motors has {b.Motors.Count} entries but switches has {b.Switches.Count}");
        if (b.Signal != null && b.Signal.Count != 3) throw Bad($"signal needs exactly 3 pins (Red/Green1/Green2), has {b.Signal.Count}");
        if (b.Dreieskive != null && b.Dreieskive.Count != 2) throw Bad($"dreieskive needs exactly 2 pins, has {b.Dreieskive.Count}");

        var chips = b.Chips.Select(hex => Convert.ToByte(hex, 16)).ToList();
        int bus = testMode ? 0 : b.Bus;
        var vaddrs = chips.Select(real => ArduinoDevice.VirtualAddress(bus, real)).ToList();

        Pin PinOf(string text)
        {
            string[] parts = text.Split(':');
            int chip = parts.Length == 2 ? chips.IndexOf(Convert.ToByte(parts[0], 16)) : 0;
            if (parts.Length > 2 || chip < 0 || chip >= vaddrs.Count || Pin.IndexOf(parts[^1]) is not int pin)
                throw Bad($"'{text}' is not a pin on this board's chips (e.g. B3, or 0x21:B3)");
            return new Pin(vaddrs[chip], pin);
        }

        MotorPins MotorOf(string text)
        {
            string[] parts = text.Split('+');
            var pin1 = PinOf(parts[0]);
            if (parts.Length == 1) return new MotorPins(pin1);
            if (parts.Length == 2 && Pin.IndexOf(parts[1]) is int p2 && p2 != pin1.Index) return new MotorPins(pin1, p2);
            throw Bad($"motor '{text}' must be one pin or two pins on one chip (e.g. A0+A1)");
        }

        return new Board(
            b.Name,
            index,
            vaddrs,
            b.Switches.Select((label, i) => new BoardSwitch(label, b.Motors is { } m ? MotorOf(m[i]) : null)).ToList(),
            b.Dreieskive is { } d ? (PinOf(d[0]), PinOf(d[1])) : null,
            b.StatusLed is { } led ? PinOf(led) : null,
            b.Signal?.Select(PinOf).ToList(),
            b.InverterEnable is { } inv ? PinOf(inv) : null,
            b.TrackDetect is { } td ? PinOf(td) : null,
            b.Panel);
    }

    public static Board? BoardNamed(string name) => Boards.FirstOrDefault(b => b.Name == name);

    // Slot index for a switch = its position across Boards[].Switches[] in
    // declaration order.
    public static IEnumerable<(Board Board, BoardSwitch Switch, int Slot)> AllSwitchSlots()
    {
        int slot = 0;
        foreach (var board in Boards)
            foreach (var sw in board.Switches)
                yield return (board, sw, slot++);
    }

    public static bool TryFindSlotByLabel(string label, out int slot)
    {
        foreach (var (_, sw, s) in AllSwitchSlots())
        {
            if (sw.Label == label) { slot = s; return true; }
        }
        slot = -1;
        return false;
    }
}
