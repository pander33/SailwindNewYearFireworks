<img src="https://raw.githubusercontent.com/pander33/SailwindNewYearFireworks/main/icon.png" alt="Sailwind New Year Fireworks mod icon" width="96" align="right">

# 🎆 New Year Fireworks for Sailwind

[![Sailwind](https://img.shields.io/badge/game-Sailwind-1b2838?logo=steam&logoColor=white)](https://store.steampowered.com/app/1764530/)
[![BepInEx 5](https://img.shields.io/badge/BepInEx-5.x-orange)](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.5)
[![Solo and co-op](https://img.shields.io/badge/play-solo%20%2F%20co--op-blue)](https://github.com/pander33/SailwindCoop)
[![MIT license](https://img.shields.io/badge/license-MIT-green)](https://github.com/pander33/SailwindNewYearFireworks/blob/main/LICENSE)

Light up a harbor from the shore or put on a fireworks show from the deck of your ship. Launch a single rocket, pick from six firework styles, or set down a mortar crate that fires a full show with a finale. Play solo or share the show with other crews in SailwindCoop.

## 📦 Install on Windows

1. Install [BepInEx 5 for Windows x64](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.5) if you do not already use it. Start Sailwind once, then quit.
2. Install through a Thunderstore mod manager from the [Thunderstore page](https://thunderstore.io/c/sailwind/p/pander33/NewYearFireworks/), **or** download `NewYearFireworks-<version>.zip` from the Assets section of the [latest GitHub release](https://github.com/pander33/SailwindNewYearFireworks/releases/latest) and extract it into the folder that contains `Sailwind.exe`. In Steam, open **Sailwind → Manage → Browse local files** to find that folder.
3. Check that the DLL is at `BepInEx/plugins/SailwindNewYearFireworks/SailwindNewYearFireworks.dll`. Start the game, load a save and press **U**.

## 🎮 Controls

| Key | What it does |
| --- | --- |
| **U** | Launch one rocket in the selected style. |
| **Y** or **Shift + U** | Cycle through the styles. **Festive Mix** varies the style from rocket to rocket. |
| **J** or **Ctrl + U** | Set down a mortar crate in front of you and start the show. The fuse lights automatically. |

Try the **Golden Chrysanthemum** for long gold trails, the **Silver Willow** for falling sparks or the **Rainbow Crackle** for a burst followed by crackling sparks. **Festive Mix** is selected by default.

## 👥 Play with friends

Fireworks work in single-player with BepInEx alone. For a shared show, join the same [SailwindCoop](https://github.com/pander33/SailwindCoop) session and have everyone who wants to see and hear the fireworks install this mod. On servers that recognize version 1.0.2 as optional, friends without it can join without seeing or hearing the show. Older servers using strict mod matching may require everyone to install the same version.

If you join mid-show, the mod uses the server clock to pick up where the show is now, without repeating the launch sound. If the server does not provide a synchronized clock, you still see new launches; the mod skips effects already in progress.

The mod supports player-hosted games and SailwindCoop dedicated servers. Each player installs it in their own game folder. A dedicated server can relay the effects between crews without an extra server plugin.

## ⚙️ Settings and troubleshooting

- **A key does nothing.** Close the menu and try again with a save loaded. If another mod also uses **J**, use **Ctrl + U** for the show or change `FireShowKey`.
- **Change keys, sound or show length.** After the first launch, edit `BepInEx/config/com.pander33.sailwind.newyearfireworks.cfg` with the game closed. Use `Controls` for keys, `ShowRocketCount` for the number of rockets and `FireworkVolume` for sound. Recent SailwindCoop builds also expose the keys under **Co-op → Settings → Controls → Mods**.
- **A friend cannot see your fireworks.** Check that both players have the same version of the mod and compatible SailwindCoop builds. Fireworks have a limited viewing range.

Report problems with your Sailwind version, mod version and `BepInEx/LogOutput.log`. [GitHub Issues](https://github.com/pander33/SailwindNewYearFireworks/issues)

## Build from source

With the .NET SDK, Sailwind and BepInEx 5 installed, open PowerShell in this repository. Set the Steam path to your actual Sailwind folder, then run:

```powershell
$env:SAILWIND_DIR = 'C:\Program Files (x86)\Steam\steamapps\common\Sailwind'
dotnet build SailwindNewYearFireworks.csproj -c Release -p:DeployToGame=true
```

To make a ZIP for manual installation, run `pwsh -NoProfile -File Tools\pack.ps1`. The archive is written to `dist/`.

## License and credits

[MIT license](https://github.com/pander33/SailwindNewYearFireworks/blob/main/LICENSE) · [Firework sound credits](https://github.com/pander33/SailwindNewYearFireworks/blob/main/Assets/Audio/CREDITS.txt)
