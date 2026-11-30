# Gearset Inspector

A **preview, not yet released** Dalamud plugin intended to display saved gearset numbers and names beside item tooltips while the Armoury Chest is open.

## Status

- Source and automated build workflow are committed.
- The code has **not been compiled or tested in the FFXIV client**.
- A custom Dalamud repository requires a publicly accessible `repo.json` and a successfully built `latest.zip`. **Do not add an install URL until both exist.**
- This repository is currently private; an unauthenticated Dalamud client cannot fetch a raw private GitHub repository manifest.

## Build

GitHub Actions runs the build on Windows and uploads an artifact when compilation succeeds. See **Actions → Build Gearset Inspector**. You can also build on a machine with the Dalamud SDK prerequisites using `dotnet build -c Release`. Release publishing is deliberately not enabled until build and behavior are validated.

## Limitations

This checks item IDs rather than a unique physical inventory instance. Duplicates, melds, and some item encodings may need further work. The UI is an adjacent noninteractive tooltip panel, not native tooltip injection. Native struct changes can make plugins unsafe after FFXIV updates. The addon-visible check is not an authoritative item source check. Do not use this as the only evidence before discarding equipment.

Third-party tools are prohibited by FFXIV's terms of service.
