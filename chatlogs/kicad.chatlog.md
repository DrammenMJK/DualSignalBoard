# KiCad schematics

## Tooling

- KiCad 9.0.5 is installed. `kicad-cli` is at
  `C:\Program Files\KiCad\9.0\bin\kicad-cli.exe` and is **not on PATH**; call
  it by full path (Git Bash: `"/c/Program Files/KiCad/9.0/bin/kicad-cli.exe"`).
- `.kicad_sch` and `.kicad_pcb` are plain-text S-expressions and can be read
  directly: symbols, references, values, footprints, pin numbers, labels,
  hierarchical sheets.
- Wires connect by coordinates, not by name, so tracing nets from the raw
  file is slow and error-prone. Export a netlist instead and read that.

## Useful commands

```
kicad-cli sch export netlist --format kicadsexpr -o out.net board.kicad_sch
kicad-cli sch export bom -o bom.csv board.kicad_sch
kicad-cli sch export svg -o out/ board.kicad_sch
```

- The netlist lists every net with its connected pins: use it to verify
  connections (MCP23017 address pins, feedback contact pull-ups, pin mapping
  against `HardwareConfig`).
- SVG/PDF export is only for viewing; downscale before reading as an image.
- Write exports to the session scratchpad, not the repo.

## Schematics in the repo

- `DualSignalKontroll/DualSignalKontroll.kicad_sch`
- `DualSignalKontroll/Connections.kicad_sch`
- `DualSignalKontroll/untitled.kicad_sch`
- `untitled.kicad_sch` (repo root)
