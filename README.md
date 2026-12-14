<p align="center">
  <img src="liberty-core-logo.png" alt="LibertyCore Logo" width="600">
</p>

# LibertyCore

Local modular server emulator and packet-capture tooling for *Throne and Liberty* built with C# 15 / .NET 11 (`net11.0`) on Windows.

## Repository Layout

- `server/LibertyCore.Core/` — Domain entities, repository interfaces, and configuration options.
- `server/LibertyCore.Protocol/` — Compiled Google.Protobuf (`proto3`) contracts (`schemas/*.proto`), wire framing/codecs, and IPC channel models.
- `server/LibertyCore.Infrastructure/` — PostgreSQL EF Core `DbContext`, migrations, character repository, and session stores.
- `server/LibertyCore.World.Engine/` — Assembly-embedded `tools/data/*.json` resources (`LibertyCore.Data.*.json`), `EmbeddedJsonCatalogLoader`, `CombatMath`, `WorldPacketRouter*.cs`, simulation loop, and handlers.
- `server/LibertyCore.ControlApi/` â€” Local HTTPS/HTTP bootstrap, launcher config, auth, and cloud storage API (`127.0.0.1:5000` / `5001`).
- `server/LibertyCore.Gateway/` â€” TCP edge proxy using `System.IO.Pipelines` (`127.0.0.1:7000`).
- `server/LibertyCore.World/` â€” Fixed-timestep (20Hz) world/zone simulation service (`127.0.0.1:11100` / `11103`).
- `launcher/` â€” `LibertyCore.Launcher.csproj`: dual-mode game launcher with reversible `hosts` redirection, `/32` loopback alias management, CA bundle prep, and Steam account verification.
- `editor/` â€” `LibertyCore.GmTool.csproj`: Solisium WinForms GM Console talking to `http://127.0.0.1:11099/dev/...`.
- `tools/LibertyCore.PacketLogger/` â€” Dual-mode capture tool (`LocalEmulator` MITM proxy vs `LivePassive` Windows `pktmon` capture).
- `tools/TLClientProbe/`, `tools/AssetProbe/`, `tools/WorldProbe/`, `tools/TerrainProbe/`, `tools/NavProbe/` â€” Focused `.NET 11` C# probes (sharing `tools/LibertyCore.ProbeCore`) extracting client metadata, DataTables, level spawners, heightmaps, and collision shapes into `data/probe_out/`.
- `tools/build_all.py` (+ `skills.py`, `skill_combos.py`, `npcs.py`, `world_npcs.py`, `world_objects.py`, `map_events.py`, `items.py`, `quests.py`, `shops.py`, `loot.py`, `morphs.py`, `zones.py`, `nav.py`) — Python 3 table builders emitting normalized `tools/data/*.json` files embedded into `server/LibertyCore.World.Engine`.

## Dual-Mode Workflow (`LocalEmulator` vs `LivePassive`)

Both `LibertyCore.PacketLogger` and `LibertyCore.Launcher` support `--mode local` (`LocalEmulator`) and `--mode live` (`LivePassive`), configured in `launcher/launcher.json` and `tools/LibertyCore.PacketLogger/`.

### 1. Local Emulator Mode (`--mode local`)

Redirects client HTTPS (`hosts`) and Gate TCP (`193.203.4.8:10000` loopback `/32` alias) traffic to `PacketLogger` â†’ `ControlApi` & `Gateway`:

```powershell
# Terminal 1 & 2: Start local backend services (or double-click start-all.cmd)
dotnet run --project server/LibertyCore.ControlApi
dotnet run --project server/LibertyCore.Gateway
dotnet run --project server/LibertyCore.World

# Terminal 3 (Elevated): Start PacketLogger in LocalEmulator MITM mode (proxies 80/443/10000/11000/11003)
dotnet run --project tools/LibertyCore.PacketLogger -- --mode local

# Terminal 4 (Elevated): Redirect hosts/loopback/CA and launch via Steam
dotnet run --project launcher -- --mode local
```

### 2. Live Passive Capture Mode (`--mode live`)

Captures untruncated traffic (`--pkt-size 0`) from live servers cleanly without modifying `hosts`, binding loopback aliases, injecting custom CAs, or running MITM listeners:

1. Optionally set `"liveSteamAccountName"` in `launcher/launcher.json` to your secondary Steam test account so `LibertyCore.Launcher` verifies `HKCU\Software\Valve\Steam\AutoLoginUser`.
2. Start `PacketLogger` and `Launcher` in `LivePassive` mode from elevated PowerShell terminals:

```powershell
# Terminal 1 (Elevated): Automated pktmon --pkt-size 0 capture on LiveCapturePorts (default [10000])
# Waits for TL.exe to exit (or Ctrl+C), converts to captures\tcp_10000_live_<timestamp>.pcapng,
# deletes the temporary .etl, and clears pktmon filters automatically.
dotnet run --project tools/LibertyCore.PacketLogger -- --mode live

# Terminal 2 (Elevated): Cleans any leftover hosts/loopback/CA overrides, checks Steam AutoLoginUser, and launches TL
dotnet run --project launcher -- --mode live
```

> [!NOTE]
> Use `dotnet run --project launcher -- --cleanup` at any time to strip leftover `hosts` entries, `193.203.4.8` / `206.127.147.8` loopback `/32` aliases, and patched game `.pem` files.

## Compiling Embedded Static Game Data (`AssetProbe` + `tools/build_all.py`)

Run `.\tools\import-fmodel.ps1` (or `dotnet run --project tools/AssetProbe` + `python tools/build_all.py`) to compile exported Unreal DataTables (`data/client_dump/Exports/TL/Content/Game/Client/`) using `.usmap` mappings (`research/local/tooling/mappings/*.usmap`) into normalized `tools/data/*.json` files embedded directly inside `server/LibertyCore.World.Engine`. See `docs/SERVER_CONFIGURATION.md` and `tools/README.md` for details.

1. Place your `.usmap` mapping file in `research/local/tooling/mappings/` (or `tools/mappings/`).
2. Export Unreal `DataTable` / `GuidTable` / `ClientXml` JSON files into `data/client_dump/Exports/`.

```powershell
# Inspect TL.exe metadata & verified wire/internal opcodes -> research/local/tooling/opcodes.json
dotnet run --project tools/TLClientProbe

# Index exported DataTables, GuidTables, SkillSet XMLs, and Nav collision bounds -> data/probe_out/
dotnet run --project tools/AssetProbe
dotnet run --project tools/NavProbe

# Build all 11 normalized tools/data/*.json tables (and disk-only data/probe_out/localization.json)
python tools/build_all.py

# Validate normalized JSON table envelopes, snake_case keys, sorting, and millisecond timings
python -m unittest discover -s tests -v
```

## Build Verification

```powershell
dotnet build LibertyCore.sln
```
