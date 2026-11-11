using System.Text.Json.Serialization;

namespace DrammenMJKConfig;

// SystemConfig.json: what the scans discovered, mirrored from EEPROM. Every
// pin is written "0x32:A5" (Pin), a motor "0x32:A0+A1" (MotorPins).

// One pens. Polarity = motor pin 1 level that drives to Rett. Rett/Avvik =
// its feedback contacts, each on any chip.
sealed class SwitchEntry
{
    [JsonPropertyName("motor")] public MotorPins? Motor { get; set; }
    [JsonPropertyName("polarity")] public int? Polarity { get; set; }
    [JsonPropertyName("rett")] public Pin? Rett { get; set; }
    [JsonPropertyName("avvik")] public Pin? Avvik { get; set; }

    [JsonIgnore] public bool IsConfigured => Motor != null;
}

// Dreieskive motor side. CwPolarity (set by Config -> 2 -> D): 0 = pin A high turns
// it clockwise, 1 = pin B high does, null = not found yet.
sealed class DreieskiveEntry
{
    [JsonPropertyName("pinA")] public Pin? PinA { get; set; }
    [JsonPropertyName("pinB")] public Pin? PinB { get; set; }
    [JsonPropertyName("cwPolarity")] public int? CwPolarity { get; set; }
}

// One board's single-pin device (status LED, inverter enable). Keyed by board name.
sealed class PinEntry
{
    [JsonPropertyName("pin")] public Pin? Pin { get; set; }
}

// One SVB panel input, keyed by what it controls: a pens label, "dreieskive"
// or "askGreen" (the green-request button). `Pin` for a pens switch or the
// button; `PinCw`/`PinCcw` for the dreieskive's on-off-on toggle. `Polarity`
// (pens only) = the input level that means the panel switch is at Rett.
sealed class SvbSwitchEntry
{
    [JsonPropertyName("pin")] public Pin? Pin { get; set; }
    [JsonPropertyName("pinCw")] public Pin? PinCw { get; set; }
    [JsonPropertyName("pinCcw")] public Pin? PinCcw { get; set; }
    [JsonPropertyName("polarity")] public int? Polarity { get; set; }

    [JsonIgnore] public IEnumerable<Pin> Pins => new[] { Pin, PinCw, PinCcw }.OfType<Pin>();
}

// One SVB panel LED. Target is a pens label (role "rett"/"avvik") or
// "signal" (role "red"/"green1"/"green2"). A pens has 2 LEDs, 5/6 has 3
// (2 Rett + 1 Avvik) -- just more entries with the same target.
sealed class PanelLedEntry
{
    [JsonPropertyName("pin")] public Pin? Pin { get; set; }
    [JsonPropertyName("target")] public string? Target { get; set; }
    [JsonPropertyName("role")] public string? Role { get; set; }

    // Entry number in the board's LED table, from the download. Not the list
    // position: the download skips entries it can't map, which shifts later
    // ones. Null for LEDs not read from the board (then position = index).
    [JsonIgnore] public int? Index { get; set; }
}

sealed class SignalEntry
{
    [JsonPropertyName("red")] public Pin? Red { get; set; }
    [JsonPropertyName("green1")] public Pin? Green1 { get; set; }
    [JsonPropertyName("green2")] public Pin? Green2 { get; set; }
}

sealed class TrackDetectionEntry
{
    [JsonPropertyName("pin")] public Pin? Pin { get; set; }
    [JsonPropertyName("activeHigh")] public bool? ActiveHigh { get; set; }
}

sealed class SystemConfigFile
{
    [JsonPropertyName("_todo")] public List<string> Todo { get; set; } = new();
    [JsonPropertyName("site")] public string Site { get; set; } = "";
    [JsonPropertyName("svb")] public string Svb { get; set; } = "";
    [JsonPropertyName("switches")] public Dictionary<string, SwitchEntry> Switches { get; set; } = new();
    [JsonPropertyName("dreieskive")] public DreieskiveEntry Dreieskive { get; set; } = new();
    [JsonPropertyName("statusLeds")] public Dictionary<string, PinEntry> StatusLeds { get; set; } = new();
    [JsonPropertyName("svbSwitches")] public Dictionary<string, SvbSwitchEntry> SvbSwitches { get; set; } = new();
    [JsonPropertyName("panelLeds")] public List<PanelLedEntry> PanelLeds { get; set; } = new();
    [JsonPropertyName("signals")] public Dictionary<string, SignalEntry> Signals { get; set; } = new();
    [JsonPropertyName("trackDetection")] public Dictionary<string, TrackDetectionEntry> TrackDetections { get; set; } = new();
    [JsonPropertyName("inverterEnables")] public Dictionary<string, PinEntry> InverterEnables { get; set; } = new();
}
