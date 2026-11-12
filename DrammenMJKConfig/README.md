# DrammenMJKConfig

Console tool for configuring the LysKontroll Arduino controller over a serial connection.
Run it on a PC connected to the Arduino via USB. The program stores all configuration
in the Arduino's EEPROM and does not need to run during normal layout operation.

---

## Requirements

- .NET 10 runtime
- Arduino connected via USB (CH340 or genuine USB)
- Baud rate: 115200

---

## Starting the program

```txt
DrammenMJKConfig.exe
```

or

```txt
dotnet run
```

The program first tries the COM port that worked last time, then probes every other port
for an Arduino that answers `PING`/`SI`, and only asks you to choose if none does. Each
attempt waits 2 seconds for the Arduino to finish its reset. All config files (`boards.json`,
`hardware.json`, `SystemConfig.json`) live in `DrammenMJKConfig/DrammenMJKConfig`
under the repo root, found from the `.git` folder -- wherever the clone is and
wherever the tool is started from. Nothing is copied to `bin`.

```txt
C = Config mode    O = Operate    S = Status    R = Runtime    Q = Quit
```

---

## Setting up a new Arduino

1. Upload the firmware (Arduino Uno compatible board):

   ```txt
   arduino-cli compile --fqbn arduino:avr:uno Firmware
   arduino-cli upload  --fqbn arduino:avr:uno -p COM3 Firmware
   ```

   Run from the repo root. `arduino-cli board list` shows the port.
2. Start the tool. A blank EEPROM boots in TEST mode (I2C off).
3. Config → **M**: switch to Prod, then Config → **A** to restart.
4. Config → **H** → **U**: upload `hardware.json`.
5. Config → **J** → **U**: upload `SystemConfig.json`. Skip this for an empty board.
6. Config → **A**: restart, so the firmware sets up the chips from the new table.

Order matters: `hardware.json` must come before `SystemConfig.json`. The status LED,
signal, inverter-enable and track records look up their board in the hardware table, and
the upload stops with `ERR board not in hardware table -- upload hardware.json first`
without it. The mode only gates I2C, not EEPROM writes, but the bench tests need Prod.

Bench without the I2C mux: every bus reaches the same chips, so motor board vaddr 0x40
(Fossli Motors Venstre) lands on the panel chip at 0x20 and sets its A7 to output at
each boot. Workaround after each restart: Config → B → D, address `20`, port `A`, `FF`;
then U, `20`, `A`, `FF`. See `chatlogs/panel-bench-test.chatlog.md`.

---

## Layout operation (runtime loop)

In Prod mode the firmware runs the layout from the panel on its own, with no PC attached.
Design: `PLAN_Runtime.md` in the repo root.

- Every 10 ms it reads the panel switch ports and the pens feedback ports. A bit counts as
  changed after 3 equal reads in a row.
- **Panel switch changed:** the pens gets its new motor bit. The dreieskive runs CW or CCW,
  or stops in the middle position. Motors move only on a panel change.
- **Pens feedback changed:** the panel LEDs follow it. The pens leaves its position: both
  LEDs off. It reaches Rett or Avvik: that LED on. Both feedback contacts closed: both LEDs
  off and an error.
- At power-up all panel LEDs go dark, then every pens is driven to its panel switch.
- Panel LEDs are on when low. SCB signal LEDs are on when high.
- Not handled yet: signal lamps, the green request button, track detection.

Errors (both feedback contacts closed, or dreieskive CW and CCW both active) print a
`!ERR ...` line on serial and show under Status (S).

The tool pauses the runtime while it is connected, so Operate, the scans and the bench tests
don't fight it over the pins. It resumes the runtime on Quit (Q), which syncs every pens to
its panel switch again. Serial commands for this:

| Command | Reply                                             | Meaning                          |
|---------|---------------------------------------------------|----------------------------------|
| `RT 0`  | `OK`                                              | Pause the runtime                |
| `RT 1`  | `OK`                                              | Resume it, sync pens to the panel |
| `RT`    | `RT <0\|1> <pens error mask, hex> <dreieskive 0\|1>` | State and current errors       |

In TEST mode the runtime never runs (`RT 0`/`RT 1` answer `ERR test mode -- runtime needs I2C`).

---

## Debug mode (D)

Used to check LED wiring before configuration.

| Key | Action |
|-----|--------|
| A | Toggle all LEDs on / off — reveals short circuits |
| L | Cycle all LEDs one at a time, 1 second each (any key to stop) |
| Q | Exit debug mode |

---

## Config mode (C)

Stores hardware mappings in EEPROM. Run each command once during initial setup,
or again whenever the hardware changes.

The config menu has five groups; each opens its own submenu (Q = back):

| Key | Group        | Contents                                                                 |
|-----|--------------|--------------------------------------------------------------------------|
| 1   | Files        | H = hardware.json upload/download, J = SystemConfig.json backup/restore |
| 2   | Board scans  | 1 = Motor scan, 2 = Signal scan, 3 = Track detection, D = Dreieskive test, E = Edit switch config |
| 3   | Panel        | 1 = LED scan, 2 = Switch scan, E = Edit panel config, L = LED view, K = LED sync, P = Panel bench test |
| 4   | Arduino      | V = Verify EEPROM, R = Erase EEPROM, M = Test/Prod mode, A = Restart     |
| 5   | Low level    | Bench test: raw MCP23017 pins and I2C bus diagnostics                    |

**Recommended first-time order:** 4 → M (Prod) → 1 → H (upload hardware.json) →
2 → 1, 2, 3, D → 3 → 1, 2.

The command descriptions below predate the pin-level redesign
(PLAN_Phase3.md, section 3) and the grouped menu; their keys are out of date.

### Command 1 — Motor scan

Discovers all switch motors in a single scan. Each motor pair is driven in turn:
- **Feedback changes** → Pens motor — operator confirms and sets Rett/Avvik polarity.
- **Timeout, no feedback change** → Dreieskive — operator confirms and sets CW/CCW polarity.

| Key | Action |
|-----|--------|
| Y | Confirm / correct detection |
| N | Skip to next motor |
| R | Pens is currently at Rett position |
| A | Pens is currently at Avvik position |
| 1 | The `01` bit pattern drives CW (Dreieskive polarity) |
| 2 | The `10` bit pattern drives CW (Dreieskive polarity) |
| X | Emergency stop all motors |
| Q | Done, return to config menu |

### Command 2 — Manual switch → Pens mapping

Links each physical panel switch (B–I) to the corresponding Pens motor and feedback inputs.

1. Move **all** panel switches to Rett before starting.
2. Select a Pens letter (B–I).
3. Flip its panel switch to Avvik and back; the Arduino detects which input changed.
4. Confirm or retry, then set polarity.

| Key | Action |
|-----|--------|
| B–I | Select a Pens to configure |
| Y | Confirm detected switch |
| N | Retry |
| R | Set polarity: this position is Rett |
| A | Set polarity: this position is Avvik |
| Q | Done |

### Command 3 — LED mapping

Maps each Pens (B–I) to its physical Rett and Avvik indicator LEDs on the panel.
All Penser should be at Rett before starting (run Command 2 first).

| Key | Action |
|-----|--------|
| B–I | Select Pens to configure |
| N | Next LED |
| P | Previous LED |
| S | Save this LED for current switch position (Rett first, then Avvik) |
| Q | Done |

### Command M — Moment button

Detects which input pin the physical moment signal button is connected to.
Press the button when prompted. Confirm with Y or retry with N.

### Command D — Dreieskive switch

Configures the three-position turntable switch (middle / CW / CCW).

1. Move the switch to the **middle** position and press Enter.
2. Move to **CW** when prompted.
3. Move back to middle, then to **CCW**.
4. Confirm each step with Y.

### Command 4 — LED routing matrix

Controls which switch conditions must be satisfied before each indicator LED lights.
Configuration is loaded from a site-specific JSON file and uploaded to EEPROM.
See [RoutingMatrix.md](RoutingMatrix.md) for the file format and a complete Fossli example.

```
Routing> L   Load JSON file and upload to Arduino
Routing> S   Download current matrix from Arduino and save to JSON file
Routing> ?   Show JSON file format and example
Routing> Q   Done
```

When loading, the program:
1. Prompts for the path to a `.json` file (any name, one per site).
2. Displays the `site` label from the file so you can confirm it is the right one.
3. Validates all conditions and reports every error before asking to upload.
4. Sends the matrix to Arduino and confirms each LED row is accepted.

### Command R — Reset

**Destructive.** Erases all configuration from EEPROM (motor mappings, switch mappings,
LED mappings, polarity, routing matrix). The layout signal direction state is not affected.
Requires typing Y to confirm.

After a reset, run Commands 1, 2, 3, M, D and 4 to reconfigure.

---

## Verify mode (V)

Checks that the hardware still works correctly using the stored configuration.
Nothing is written to EEPROM.

### Command 1 — Motors and Pens feedback

For each configured Pens the Arduino:
1. Reads current position from feedback switches.
2. Moves the motor to the opposite position and confirms feedback changes.
3. Moves back and confirms again.
4. Reports PASS or FAIL.

The Dreieskive motor is skipped (no feedback switches).

| Key | Action |
|-----|--------|
| X | Emergency stop all motors |
| Q | Abort and return to verify menu |

---

## Site-specific files

The LED routing matrix is the only configuration stored outside the Arduino.
Keep one JSON file per physical layout:

| Site | File |
|------|------|
| Fossli | `Fossli.json` |
| Other site | `Sentrum.json`, etc. |

Pass the full path when prompted by Command 4 → L. The file may be stored anywhere.
See [RoutingMatrix.md](RoutingMatrix.md) for the format specification.
