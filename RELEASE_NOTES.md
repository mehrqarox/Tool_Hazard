# Tool Hazard 1.0.3

Patch release for the Gun Survivor (Behind The Mask) disc extraction.

## Fixes

- **Gun Survivor disc extraction layout** - extracting the game data from the Chinese/Taiwanese PC disc image now reproduces the installed game layout: the game assets go under `Resource\`, the bundled save under `Save\`, and `PSX_DATA`, `FIXRES` and `nab` stay at the root, instead of dumping the `Resource` data into the root folder.

## Changes

- The disc extractor moved under the **Behind The Mask** submenu (the Gun Survivor Classic Rebirth submenu, renamed after the patch mod).
- The extract dialog now states that it supports the Chinese/Taiwanese PC version only, for now.

## Requirements

- Windows 10/11 (64-bit)
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)

## Updating

Existing installations are offered this update automatically (Settings > Check for Updates).
