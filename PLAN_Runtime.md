# Plan: Firmware runtime loop -- panel controls the layout without the PC

Goal: with no PC attached, the Arduino reads the SVB panel switches, drives
the pens motors and the dreieskive, and lights the panel LEDs from the pens
feedback. Everything it needs is already in EEPROM; today `loop()` only
serves serial commands.

Background: `PLAN_Phase1.md` "Runtime / production behavior",
`chatlogs/stillverk.chatlog.md` "Motor drive vs feedback" and "Motor travel
timing", `chatlogs/panel-bench-test.chatlog.md`.

## 1. Rules (from the site owner, 2026-11-05)

1. Motors move ONLY on request from the panel. Nothing else moves them at
   runtime.
2. Everything is polled all the time, and every panel switch / pens pair is
   independent: while one pens moves, another switch can change.
3. Event driven, no per-pens state machine. Two kinds of event, each acted on
   at once:
   1. **Panel switch changed** -> send the new position to its pens.
   2. **Pens feedback changed** -> left its position (feedback `00` in the
      owner's notation): turn off its LEDs. Reached a position: turn on that
      position's LED.
4. A switch flipped back during a move needs no special case: it is just one
   more panel event, and the feedback events follow the motor.
5. Track monitoring comes later.
6. Panel LEDs are always active-low. SCB signal LEDs are always active-high.
   Fixed per board type, so no polarity is stored.
7. At boot, every pens is synced to its panel switch.
8. Dreieskive with CW and CCW both active = error: stop the motor.
9. Signal lamps and the green request come later.

## 2. Feedback encoding

The site owner writes a move as `10 -> 00 -> 01`, with `11` = error. That
notation is 1 = contact closed. The firmware reads raw pin levels with
pull-ups, where a closed contact reads 0, so the same move is
`10 -> 11 -> 01` raw (as in `stillverk.chatlog.md`), and the error is raw
`00`. The Rett contact closes at Rett, the Avvik contact at Avvik.
`feedback_state()` maps raw levels (Rett pin, Avvik pin) this way:

| Raw (pin level) | Owner notation | `feedback_state()` | Meaning                       |
|-----------------|----------------|--------------------|-------------------------------|
| 01              | 10             | RETT               | Rett contact closed           |
| 10              | 01             | AVVIK              | Avvik contact closed          |
| 11              | 00             | BETWEEN            | Travelling, both contacts open |
| 00              | 11             | FAULT              | Error: both contacts closed   |

Corrected 2026-11-11: up to then the firmware and Motor Scan had Rett and
Avvik swapped together (the pin stored as "Rett" was the contact that is
open at Rett). It behaved right because both sides agreed, but the stored
names were the wrong contacts. EEPROM layout v2 is rescanned anyway.

## 3. Scope

In (version 1): pens, panel LEDs, dreieskive, serial commands keep working,
config tool can pause the runtime.

Out: signal lamps, green request, panel signal-lamp LEDs (`Q` roles 2-4,
left dark), track detection, MCP23017 interrupts (polling is enough here),
how an error is shown (site owner decides later -- see Errors).

## 4. What already exists

| Need                                 | Where                                                   |
|--------------------------------------|---------------------------------------------------------|
| Pens slot -> motor vaddr/bit/polarity, feedback vaddr/bits | `resolve_switch()`, `REGION_SLOT_*`          |
| Feedback state                       | `read_switch_state()`                                   |
| Panel input -> kind, target slot, polarity | `REGION_SVBSW_*` (`P` records)                   |
| Panel LED -> target slot, role       | `REGION_PLED_*` (`Q` records)                           |
| Dreieskive motor vaddr, pins, CW polarity | `ADDR_DREI_*`                                      |
| Mux select per access, I2C timeout   | `mcp_read_reg`/`mcp_write_reg`, `Wire.setWireTimeout`   |

## 5. Design

### 5.1 Non-blocking serial

`loop()` today calls `readLine()`, which uses `Serial.readBytesUntil` with a
5 s timeout. With no PC that blocks for 5 s on every pass. Change: collect
characters from `Serial.available()` into a line buffer without waiting;
dispatch when `'\n'` arrives. Bulk commands (`HWU`, `SCU`) keep their
blocking `readLine()` inside the handler; the runtime just pauses while one
runs.

```cpp
void loop() {
    serviceSerial();               // non-blocking, dispatches complete lines
    if (g_runtimeOn) runtimeTick();
}
```

### 5.2 Polling (always, every 10 ms)

Each tick reads, once per chip and port:

1. every panel input port in the `P` table (Fossli: 0x20 A, 0x21 A),
2. every feedback port in the switch table (`SlotFeedbackVAddr`, port A;
   Fossli: the 2 SCB chips).

RAM keeps only the last debounced value of each read port. An event is a
debounced bit that differs from that value: the same level on 3 reads in a
row (~30 ms). That rides out contact bounce on the panel switches and on the
feedback contacts at arrival.

### 5.3 Events

No per-pens state is kept; the LEDs follow the feedback.

**Panel switch event** (`P` table, by kind):

1. Pens (kind 0): `rett = (level == SvbSwPolarity)`. Motor bit =
   `rett ? SlotPolarity : 1 - SlotPolarity`. Read-modify-write `OLATB` on the
   motor chip, the same as `cmdSW`, without the wait. Nothing else.
2. Dreieskive (kind 1): CW active -> CW, CCW active -> CCW, neither -> stop.
   Both active -> stop and report an error.

**Feedback event** (per pens slot, from its Rett/Avvik bits):

| New feedback (raw) | Owner notation | Action                                   |
|--------------------|----------------|------------------------------------------|
| BETWEEN (11)       | 00             | Left its position: both LEDs off         |
| RETT (01)          | 10             | Rett LED on, Avvik LED off               |
| AVVIK (10)         | 01             | Avvik LED on, Rett LED off               |
| FAULT (00)         | 11             | Error: both LEDs off, report             |

Results:

1. Several pens can move at once; each one's events are independent.
2. Switch flipped back mid-move: the motor bit flips back, the feedback
   returns to the old end, its LED comes back on.
3. A fast pens that skips the BETWEEN reading still lights the right LED: the
   arrival event sets both LEDs.
4. A pens moved by hand: the LEDs follow it. The motor is not driven back.

Trade-off of having no state: the firmware does not know where a pens was
told to go, so it cannot detect "never arrived" (timeout) or "arrived at the
wrong end". The operator sees it instead: both LEDs stay off, or the LED
does not match the panel switch (as in `stillverk.chatlog.md`, "Motor drive
vs feedback"). If those errors are wanted later, one byte per pens (the
requested end) and a start time are enough.

### 5.4 Panel LEDs

1. Only the runtime writes the panel LED ports, so keep the last written byte
   per LED port in RAM and write a port only when its byte changes.
2. On = low (active-low, all panel LEDs).
3. SCB signal LEDs are not driven in version 1. When they are: on = high.

### 5.5 Boot

PROD mode, after `apply_all_board_hw()`:

1. Write all panel LED ports dark. (Boot clears OLAT to 0x00, which lights
   every active-low panel LED.)
2. Read every panel input and feedback port once. Treat every panel input
   as changed: each pens gets its panel position, and the dreieskive its
   switch position.
3. Treat every feedback as changed: pens already at an end light that LED at
   once; the rest light as they arrive (~5 s).

TEST mode: the runtime never runs (I2C is off).

### 5.6 Pausing for the config tool

New command `RT <0|1>`: `RT 0` stops the runtime (no panel reads, no motor
writes, no LED writes), `RT 1` starts it again. `RT` alone answers
`RT <0|1> <pens error mask, 8 hex digits> <dreieskive error 0|1>`. `SI` is
unchanged (the C# side matches its `MODE P` ending).

1. The config tool sends `RT 0` right after connecting, so Operate and the
   bench tests don't fight the runtime. It sends `RT 1` on Quit.
2. `RT 1` runs steps 2-3 of the boot (section 5): the panel decides where
   every pens goes. Pens moved in Operate go back to their panel position.
3. If the PC disconnects without `RT 1`, the runtime stays stopped until
   reboot. Most Uno boards reset when the serial port opens or closes (DTR),
   so in practice it restarts anyway.

### 5.7 Errors

How to show an error is open (site owner decides later). Version 1 has two
errors: pens feedback FAULT (raw 00), and dreieskive CW + CCW both active.

1. Pens in error: both LEDs off (the feedback event already does that).
2. Print one line on serial, e.g. `ERR pens 3 fault`. No PC is usually
   attached, so this is for bench and debugging only.
3. Keep a bit per pens and one for the dreieskive, set while the error is
   present; `RT` reports them and Status shows them. The bit clears on the
   next good feedback or switch reading.
4. Error lines start with `!`, so the config tool prints them at once
   instead of taking them as a command reply.

### 5.8 Budget (ATmega328P)

1. RAM: last debounced byte + debounce counter per read port (a handful),
   32 error bits, LED port bytes: well under 100 bytes. Tables stay in
   EEPROM and are read on use, the same as today.
2. I2C at 100 kHz: a register read is ~0.3 ms. Fossli per 10 ms tick:
   2 panel + 2 feedback reads = ~1.2 ms, ~12 % bus load. Motor and LED writes
   only on events.

## 6. Config tool changes (C#)

1. `RT 0` on connect, `RT 1` on Quit (`Program.cs`, `IArduinoDevice`).
2. Status (`StatusSession`): runtime on/off and current errors.
3. No LED polarity change: `PanelScanSession.LedLevel` (active-low) is
   correct for every panel.

## 7. Tests

1. C#: unit tests for the `RT` and error wire formats (NSubstitute, as the
   existing tests do).
2. Integration (hardware, `[Explicit]`): `RT 0`/`RT 1` answer `OK`; `SI`
   reports the state.
3. Bench, panel only: without the mux, motor vaddr 0x40 aliases the panel
   chip at 0x20 (`chatlogs/panel-bench-test.chatlog.md`). Remove the Venstre
   slot or fit the mux first. Then: flip a switch, check the motor `OLATB`
   with Bench test -> D.
4. Layout with motor boards: switch -> old LED stays lit until the pens
   leaves -> old LED off -> new LED on after ~5 s. Move 2 switches at once ->
   both pens move. Flip a switch back mid-move -> the pens reverses and the
   old LED comes back. Short both feedback contacts -> error.

## 8. Steps

Status 2026-11-05, branch `Phase2`: steps 1-5 implemented, compiled and
uploaded to the bench board; not yet run against the panel.

Implementation notes:

1. Dreieskive inputs are assumed active-low (pull-up, switch to GND); there
   is no stored polarity for them. Marked `shortcut:` in `rt_panel_event`.
2. Watch lists: up to 16 read ports and 8 LED ports (`RT_PORT_CAP`,
   `RT_LEDPORT_CAP`).
3. The LED port byte starts from the chip's OLAT, so non-LED bits on an LED
   port are kept.
4. C#: `RuntimeStatus` parses `RT`; `ArduinoConnection.ReconnectCommand`
   re-sends `RT 0` after a reconnect; Config -> A (restart) pauses again.

Steps in order:

1. Firmware: non-blocking serial (`serviceSerial`), `RT` command, `SI`
   state. No behavior change while the runtime is off.
2. Firmware: polling + debounce, panel and feedback events, LEDs, boot
   sync.
3. Firmware: dreieskive.
4. Firmware: error reporting on serial and in `SI`.
5. C#: `RT` on connect/quit, status line.
6. Chatlog with the bench and layout results.

## 9. Open questions

1. How should an error be shown on the panel? (Site owner will decide.)
2. Signal lamps and the green request. (Later.)
