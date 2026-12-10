# New Year Fireworks for Sailwind

Spectacular procedural New Year fireworks for **Sailwind** — built as a clean single-DLL BepInEx 5 plugin that runs in **single-player** and syncs seamlessly across **SailwindCoop** multiplayer sessions (LAN/Steam P2P, Embedded Bubble Host, and Dedicated `.NET 10` multi-bubble servers) via `SailwindCoop.ModApi` v2.

---

## Features

- **Six Pyrotechnic Shell Patterns + Festive Mix:**
  - **Golden Chrysanthemum** — dense 152-star Fibonacci champagne-gold sphere with long tapering ribbon trails.
  - **Emerald & Ruby Peony** — dual-shell holiday burst with inner emerald ring and outer crimson sphere.
  - **Silver Willow** — weeping Kamuro tendrils that droop gracefully and drift with `Wind.currentWind`.
  - **Frost Star & Ring** — tilted 3D 5-pointed star encircled by an icy sapphire Saturn ring.
  - **Rainbow Crackle** — vivid multicolor burst followed `+0.55 s` later by sparkling crackle strobes.
  - **Grand Finale** — double-break midnight shell exploding into 8 colorful crossette sub-bursts.
- **Deck-Mounted 3D Mortar Battery Shows (`J` / `Ctrl + U`):**
  - Places a lacquered red-and-gold 3×3 mortar crate ahead of you (riding securely on moving, pitching boat decks in both solo and multiplayer).
  - Burns a sparkling 1.8 s fuse, then fires a choreographed fan salvo ending in a rapid Grand Finale crescendo — replicated to every crewmate across the ocean in a single packet.
- **Luminous Shuriken Visuals & Dynamic Lighting:**
  - Additive ribbon trails (`ParticleSystem.trails`), aerodynamic drag (`LimitVelocityOverLifetime`), dynamic point lights illuminating sails and waves, and distance-adaptive horizon glare visible 2–8 km across bubbles.
  - Floating-origin safe (`Refs.shiftingWorld` anchored roots with local simulation spaces).
- **Hybrid Real CC0 3D Audio (`44100 Hz` embedded WAVs + procedural fallback):**
  - Embedded CC0 real firework recordings (seamless looping fuse sizzle plus A/B variations for mortar thump, ascending whistle, aerial burst boom, and star crackle — see [Assets/Audio/CREDITS.txt](Assets/Audio/CREDITS.txt)) with automatic procedural fallback, routed to Sailwind's SFX mixer with realistic speed-of-sound propagation delay (`343 m/s`).

---

## Controls & Configuration

| Action | Default Key | Config Key (`BepInEx/config/com.pander33.sailwind.newyearfireworks.cfg`) |
|---|---|---|
| Launch single rocket | `U` | `Controls / FireRocketKey` |
| Cycle shell style | `Y` *(or `Shift + U`)* | `Controls / CycleStyleKey` |
| Place 3D Mortar Battery Show | `J` *(or `Ctrl + U`)* | `Controls / FireShowKey` |

When **SailwindCoop** (Bridge API v3+) is installed, all three keybinds automatically appear in the native 3D **Co-op -> Settings -> Controls -> Mods >** page and the **F8 -> Settings -> Controls** list with conflict detection.

Additional settings:
- `General / DefaultStyle` — starting style (`ChrysanthemumGold`, `PeonyFestive`, `WillowSilver`, `FrostStar`, `CrackleRainbow`, `GrandFinale`, `FestiveMix`).
- `General / RocketCooldownSeconds` — single rocket cooldown (`0.8 s` default).
- `General / ShowCooldownSeconds` — mortar battery placement cooldown (`4.0 s` default).
- `General / ShowRocketCount` — shells per mortar show (`12` default, `3..24`).
- `General / ShowIntervalSeconds` — base seconds between launches (`0.85 s` default).
- `Visuals / LightIntensityMultiplier` — burst lighting scale (`1.15` default).
- `Visuals / ParticleScale` — star & trail width scale (`1.05` default).
- `Audio / FireworkVolume` — firework audio volume (`0.90` default).
- `Audio / SpeedOfSoundDelay` — realistic `dist / 343 m/s` acoustic delay (`true` default).
- `Audio / AudioPack` — `RealHybrid` (default, embedded CC0 real recordings with A/B variations) or `Procedural` (synthesized).

---

## Building & Testing

```powershell
# Generate 256x256 icon.png
pwsh -NoProfile -File Tools\generate-icon.ps1

# Build & deploy to local Sailwind BepInEx\plugins\SailwindNewYearFireworks\
dotnet build SailwindNewYearFireworks.csproj -c Release -p:DeployToGame=true

# Run headless unit & SailwindCoop ModApi binding smoke tests
dotnet run --project Tools\FireworkSmoke\FireworkSmoke.csproj -c Release

# Build release & Thunderstore archives into dist\
pwsh -NoProfile -File Tools\pack.ps1
```

---

## License

[MIT](LICENSE)
