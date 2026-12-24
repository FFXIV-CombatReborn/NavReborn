# NavReborn

NavReborn is a Dalamud plugin for Final Fantasy XIV that builds and queries zone navigation meshes (Detour/Recast) and 3D flight voxel volumes, with out-of-process building and path-following utilities.
Based on the original vnavmesh plugin by awgil, but rewritten from scratch.

## Structure

- `NavReborn/` — Dalamud plugin, UI, movement controller, IPC, and territory customizations
- `NavReborn.Core/` — Pure navigation engine (build, mesh, voxel volume, query, smoothing)
- `NavReborn.Builder/` — Out-of-process builder executable

## Building

```sh
dotnet build NavReborn.sln -c Release
```
