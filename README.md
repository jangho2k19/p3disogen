# p3disogen

AutoCAD Plant 3D 2024 isometric drawing customization, post-processing plugin, and reference scripts.

## Repository Structure

- **`Plant3dIsoDimAlign/`** — AutoCAD Plant 3D 2024 .NET (`net48`) plugin (`ALIGNISODIM`, `ALIGNISOWATCH`):
  - Automatic ISO file renaming (`ISO-L-<CODE>-<NUMBER>-<SHT_NO>.dwg`)
  - Per-sheet spool ID replacement/re-indexing (`A, B, C...`) and duplicate spool box cleanup
  - `CONT. ON` label rewriting to match the filename rule
  - Continuation-Olet dimensioning
  - Exact `15 mm` overall / `6 mm` string dimension row alignment
  - Upright (`0°` oblique) dimension text
  - MLeader stub-vertex arrowhead fix
  - Elbow elevation stacking directly under the elbow item label (`[N]` / `EL +...`) with a single shared leader
- **`Isometric/`** — Customized Plant 3D `Vican-BORDER` Iso style (`IsoConfig.xml`, `Iso.atr`, `Iso.dwt`, `IsoSymbolStyles.dwg`, `IsoSkeyAcadBlockMap.xml`).
- **`scripts/`** — Standalone AutoLISP post-processor (`AlignIsoDims.lsp`) and batch runner (`Run-AlignIsoDims.ps1` / `Run-AlignIsoDims.bat`).
- **`DATA/`** — Line number parsing lists (`codes.txt`, `specs.txt`, `insulations.txt`, `linenumber samples.txt`) and reference AutoPLANT `SU.opl`.

## Build

```powershell
dotnet build Plant3dIsoDimAlign\Plant3dIsoDimAlign.csproj -c Release
```
