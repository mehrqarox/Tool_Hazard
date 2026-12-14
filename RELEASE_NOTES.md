# Tool Hazard 1.0.2

Feature release with PC-era background viewing and more Resident Evil Zero tooling.

## New

- **Background viewer: RE1 (PC) PAK/PCK and RE2 (PC) ADT** - the BSS viewer now opens RE1 PC `.pak/.pck` and RE2 PC `.adt` backgrounds (TIM or raw images) next to the existing BSS (PS1) chunks. The PCK (PC) and ADT (PC) menu entries are enabled.
- **Resident Evil Zero MHP background extraction** - the RE0 (GC/Wii) menu exports the background frames stored in MHP files as JPEG, with decoded PNG copies.
- **Classic Rebirth file editor About section** - the editor now credits Gemini's original C++ File Editor from the RE1 Mod SDK.

## Fixes

- RE0 message and loctbl `.lz` files now decompress correctly (ALZ streams using the inverted control bit).
- Ukrainian "Extract" label corrected.
- The MHP extraction menu item is translated in all 16 supported languages.

## Under the hood

- The source tree is organized by game and file format.
- A CI workflow builds every push and pull request.

## Requirements

- Windows 10/11 (64-bit)
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)

## Updating

Existing installations are offered this update automatically (Settings > Check for Updates).
