<p align="center"><img src="assets/icon.png" alt="007 Tomorrow Never Dies PC" width="219"></p>

# 007TomorrowNeverDiesDefinitiveHDPC

**007TomorrowNeverDiesDefinitiveHDPC** by **Spring â€” Spring Code**

Unofficial native Windows port of 007 Tomorrow Never Dies (PlayStation, NTSC-U): HD rendering, 16:9 widescreen,
PC shooter controls for keyboard/mouse and controller, save states and bug fixes. Version **1.0**.

Built on the RecompOne static recompilation framework, keeping the original game logic intact.

**Requires your own copy of the game; no game data included.**

## Frame rate

The game starts in **Game's original FPS**: it runs as on the PlayStation (mission logic at 20 fps) and works
perfectly, with every control and bug fix of this project. This is the default and the recommended mode.

A frame rate above 20 in **Settings > Video** turns on the **240 Hz mode**, which redraws the picture up to 240
times a second between the game's frames. It is **experimental** (see [Known issues](#known-issues)) and takes
effect after restarting the game.

## What it adds

| Area | Improvement |
|---|---|
| Resolution | Internal resolution up to 8x (1080p and above). |
| Widescreen | Full 16:9 in missions: the game draws the wider picture, nothing is cut at the sides and the HUD goes to the screen edges. Menus and videos can be stretched or kept 4:3. |
| Keyboard and mouse | WASD walks and strafes, the mouse turns, right button aims (the mouse moves the sight), left button fires, Q/E switch items (lean while aiming), wheel / 1 / 2 switch weapons. |
| Controller | Shooter layout: left stick walks and strafes, right stick turns and aims, RT fires, LT aims, LB items and RB weapons (tap = next, hold = list + d-pad), LB/RB lean while aiming. |
| Save states | F5 / F8 quick save and load, plus a **Saves** menu with 8 slots per mission (mission 05 for now). |
| Frame rate | Game's original FPS (default, stable) or the experimental 240 Hz redraw. |
| Fullscreen | Borderless fullscreen; the menu bar appears with **F1**. |
| Portable | Put your disc image in the `game` folder; any `.cue` or `.chd` name works and the folder can be moved to another PC. |

## Requirements

- Windows 10/11 64-bit and a GPU with OpenGL 3.3 or newer
- [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- Your own copy of **007 Tomorrow Never Dies (USA)**, serial **SLUS-00975**, as `.bin` + `.cue` or `.chd`
- Only the USA release works: the recompiled code comes from the USA executable
- The Brazilian Portuguese fan-dubbed image ("Traduzido e Dublado", based on the USA release) also works: menus,
  briefings, mission texts and dub

## Installing

1. Install the .NET 10 Runtime.
2. Extract the release and copy your disc image into the `game` folder next to `tomorrowneverdies.exe`:
   ```
   007TomorrowNeverDiesDefinitiveHDPC\
   â”œâ”€â”€ tomorrowneverdies.exe
   â”œâ”€â”€ replacements\          (optional HD texture pack)
   â””â”€â”€ game\
       â”œâ”€â”€ AnyName.cue
       â””â”€â”€ AnyName.bin
   ```
3. Run `tomorrowneverdies.exe`.

Textures, saves and other changes you add are your own responsibility: HD texture packs in DuckStation format
(`texpage-*.png`) go in `replacements`; none are included.

## Controls

| Action | Keyboard / mouse | Controller (Xbox / PlayStation) |
|---|---|---|
| Walk / strafe | W S / A D | Left stick |
| Turn | Mouse, arrow keys | Right stick |
| Aim (sniper mode) | Right button (mouse moves the sight) | LT / L2 |
| Fire | Left button | RT / R2 |
| Look at, open, talk | F | A / Cross |
| Use item | X | X / Square |
| Crouch | Left Ctrl | B / Circle |
| Next item | Q / E | LB / L1 (hold: list + d-pad) |
| Next weapon | Wheel, 1 / 2 | RB / R1 (hold: list + d-pad) |
| Lean while aiming | Q / E | LB / RB |
| Start / Select | Enter / Backspace | Start / Back |

Every binding can be changed in **Settings > Controls**.

## Known issues

Original FPS (default):
- At high resolutions thin lines can show between pieces of the ground (the PlayStation has them too, smaller).
- Rarely, a dark wedge in a corner of the screen at the start of the mission.
- Widescreen and save states verified on mission 05 only; the PT-BR dub verified from the menus into mission 05.

240 Hz mode (experimental):
- Cracks on Bond and the enemies while they move.
- The 240 Hz redraw exists on mission 05 (USA) only; other missions and the PT-BR dub run at the original frame rate.

## Roadmap

1. 240 Hz without cracks on Bond, enemies, objects and effects, and on every mission.
2. Lower input lag and a frame cap at the monitor refresh rate.
3. Session log file (to attach to issues) and a menu entry to open the logs folder.
4. Controls tab with layouts and button icons (keyboard, Xbox, PlayStation) and automatic detection.
5. Quality of life: anisotropic filtering, anti-aliasing, adjustable FOV, draw distance, color correction, cheats.
6. Widescreen and save states on every mission; PT-BR dub tested end to end and with the 240 Hz mode.
7. HD textures.

## Reporting bugs

Open an issue with what you were doing, your settings (frame rate, resolution, fullscreen) and, if possible, a save
state from the moment (`savestates` folder). If the game closes with an error it writes a
`YYYY-MM-DD_HH-mm-ss.log` file in the game folder: attach it.

## Building from source

Requires the .NET 10 SDK and your USA disc in `disc\` named exactly `007 - Tomorrow Never Dies (USA).cue` and
`007 - Tomorrow Never Dies (USA).bin` (the PT-BR dub's code is read from `007 - Tomorrow Never Dies (PT-BR).cue`
in the same folder). The recompiler reads the game code from your disc; generated code is never
committed.

```
powershell -ExecutionPolicy Bypass -File tools\build.ps1
```

The game is built to `bin\Release\net10.0\`. Create a `game` folder there with your disc image.
Development notes (fixes, attempts and diagnostics, in Portuguese): [BUGS_E_MELHORIAS.md](BUGS_E_MELHORIAS.md).

## Credits

**007TomorrowNeverDiesDefinitiveHDPC** â€” **Gustavo "Spring" Melo** (Spring Code).

### Projects studied

- RecompOne by flaffy â€” PlayStation static recompilation framework and runtime, included and extended (MIT).
- DuckStation by Stenzek â€” PlayStation emulator, texture replacement pack format.

### Tools used

- .NET 10, Silk.NET, StbImageSharp, System.IO.Hashing.

## License

RecompOne is licensed under the MIT License (see `RecompOne/LICENSE`). The changes made in
007TomorrowNeverDiesDefinitiveHDPC are provided under the MIT License.

### Attribution

If you use, share, modify or build upon 007TomorrowNeverDiesDefinitiveHDPC (code, builds, videos, mods or other
derived work), you must give proper credit to **Gustavo "Spring" Melo (Spring Code)** and link to this repository,
and keep the credits listed above.

## Legal

This project is not affiliated with or endorsed by Electronic Arts, MGM, Danjaq or Sony Interactive Entertainment.
007 and Tomorrow Never Dies are trademarks of their respective owners; PlayStation is a trademark of Sony Interactive
Entertainment. This repository contains no code or data from the game: the game code is recompiled locally from your
own disc. Release builds contain the recompiled program code only; all game data (graphics, audio, video, levels) is
read from your disc. You need your own legally obtained copy of the game.
