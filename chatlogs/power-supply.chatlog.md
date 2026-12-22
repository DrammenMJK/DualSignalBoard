# Power supply — 8 V and 5 V rails from 11–12 V input

## Design

- Input: 11–12 V.
- Two 78L05 regulators in TO-92 packages:
  - **5 V rail**: plain 78L05.
  - **8 V rail**: 78L05 with its GND pin lifted about 3 V by a diode string.
- Loads:
  - 8 V rail: two Tortoise switch motors. Each draws 20–25 mA while moving
    and 5–10 mA while holding (they run stalled at the end of travel, so the
    holding current is a continuous load). Peak is about 50 mA total.
  - 5 V rail: 3 LEDs at 5 mA, the power LED at 5 mA, the MCP23017 (about
    1 mA), and some pull-up/small resistors. Total is about 30 mA. No
    Arduino on this rail.

## TO-92 dissipation check (worst case 12 V in)

Assumes θJA ≈ 200 °C/W, Iq ≈ 3–6 mA, Tj max 125 °C.

| Rail | Load                                   | Drop | Power                          | Tj at 25 °C ambient         |
|------|----------------------------------------|------|--------------------------------|-----------------------------|
| 8 V  | ≤ 50 mA peak, 10–20 mA while holding   | 4 V  | ≤ 0.25 W peak, ~0.1 W holding  | ≤ 75 °C peak, ~45 °C holding |
| 5 V  | ~30 mA                                 | 7 V  | ~0.25 W                        | ~75 °C                      |

Result: TO-92 is fine for both rails. In a closed enclosure, subtract
20–30 °C from the margin.

The 78L05 needs about 1.7–2 V of headroom, so the 8 V rail needs at least
10 V in. 11 V works, but there is little margin if the supply sags.

## Ground lift for the 8 V rail

Four 1N4148 diodes in series from the regulator GND pin to circuit ground,
plus a 1 kΩ bias resistor from OUT to the top of the diode string (the same
node as the GND pin).

```
 12V ── IN  78L05  OUT ──┬──────── 8V out
           GND           │
            │           1kΩ
            ├────────────┘
            ▼  1N4148   (anode up, cathode down)
            ▼  1N4148
            ▼  1N4148
            ▼  1N4148
            │
 GND ───────┴───────────────────── GND
```

- The 78L05 holds 5 V between OUT and its GND pin, so the 1 kΩ resistor
  carries 5 V / 1 kΩ = 5 mA. That current flows down through the diodes.
- Diode current = Iq (3–6 mA) + 5 mA = 8–11 mA.
- At that current each 1N4148 drops 0.72–0.75 V. Four diodes give a
  2.9–3.0 V lift, so the output is 7.9–8.0 V.
- Five diodes would give about 8.6–8.75 V out.
- Without the bias resistor, the diodes carry only Iq, Vf falls to about
  0.68 V, and the output drops to about 7.7 V.
- The resistor must go to the top of the diode string. If it goes to circuit
  ground, its current bypasses the diodes and gives them no extra bias.
- The output drifts about −8 mV/°C (−2 mV/°C per diode). The Tortoise motors
  don't care.
- Alternative: replace two diodes with a red LED (Vf ≈ 1.9 V at 10 mA). That
  gives a free 8 V indicator and about 8.3 V out.
- Zener alternative (not chosen): BZX79-C3V0 from the GND pin to ground with
  the same 1 kΩ bias resistor gives 8.0 V nominal (7.85–8.15 V with ±5%
  tolerance).

## Indicator LEDs on each rail

Recently bought 3 mm red LEDs (AlGaInP, high efficiency). At 1 mA they are
clearly visible indoors. Vf ≈ 1.75–1.85 V at 1 mA.

| Rail | 1 mA (chosen)      | 2 mA     |
|------|--------------------|----------|
| 8 V  | 6.8 kΩ (0.92 mA)   | 3.3 kΩ   |
| 5 V  | 3.3 kΩ (0.98 mA)   | 1.5 kΩ   |

Calculation: R = (Vout − Vf) / I.

If an LED is too bright, use 10 kΩ on the 8 V rail and 4.7 kΩ on the
5 V rail.

## Decoupling and noise

- 0.33 µF from IN to ground and 0.1 µF from OUT to circuit ground, close to
  each regulator. On the 8 V regulator, connect the output capacitor to
  circuit ground, not to the lifted GND pin.
- 100 nF across each motor's terminals.
- Keep the motor ground return separate from the MCP23017/logic ground return
  so motor noise stays off the I2C bus.

## Boards back-powered from USB when the main power is off (2026-12-22)

With the main power off, the boards still run: they get 5 V from the
Arduino's USB port through the I2C cables. They answer on I2C, so it looks
normal, but a board can drop out.

- Symptom: Sidespor Motors (bus 0, chip 0x24) got its missing I2C cable, and
  Fossli Motors Hoyre (bus 2, chip 0x24, vaddr 0x44) stopped answering. The
  other nine chips read without errors.
- It looked like an address or mux problem, since both boards are chip 0x24,
  but it wasn't: the mux read back the right channel (`ACK 04`) after each
  failed read.
- Bus 2's idle SDA/SCL (`I2CD`) was unsteady, 4.3-5.0 V. The other buses were
  steady at 4.98-5.00 V.
- Fix: main power turned on. All ten chips answered, and bus 2 was steady at
  4.99-5.00 V.

Rules:

- Turn on the main power before testing or scanning.
- Don't run motors or Motor Scan on USB power alone.
- If a board goes missing, check the main power first, then the cables.

## Not verified

- Iq and θJA come from typical 78L05 data, not the datasheet of the exact
  part.
- Measure the 8 V output once after assembly.
- USB back-power: Hoyre's 5 V was not measured while it was missing. Too low
  a supply voltage is the likely cause, not a measured one.
