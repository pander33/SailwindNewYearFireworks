# Changelog

## 1.0.2
- When you join during a rocket launch or mortar show, you see only the part still in progress. This uses the clock for the current server run, not the clock on either player's PC. The launch sound does not repeat.
- Expired effects and effects from a previous server run no longer replay. An older effect ending cannot clear a newer launch. If the server clock is unavailable, the mod skips the late-join replay; solo shows and live launches are unchanged.

## 1.0.1
- Fixed `CoopModBridge` binding on SailwindCoop Mod API ABI 1 (removed legacy `ver >= 2`/`3` version gates so F8 keybind registration, `GetExternalUiBlocks`, `GetLocalBoat`, and `PickRenderCamera` bind cleanly on ABI 1+).

## 1.0.0
- Initial release: 6 procedural New Year firework shell styles + Festive Mix, 3D deck/shore Mortar Battery shows, luminous additive ribbon trails, speed-of-sound 3D audio, Floating Origin safety, and full `SailwindCoop.ModApi` v2 (`PolicyClientOptional`) cross-bubble multiplayer sync.
