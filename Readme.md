# MSFS Variable Watcher

## Monitor LVARs

This tool helps you find LVARs for MSFS quick and easy.

Simply run `MSFSVariableWatcher.exe` and visit `http://localhost:7672/` in a web browser of your choice.
Make sure to have MSFS running _before_ launching MSFSVariableWatcher (the FSUIPC connection is established once at startup).

By default, it only shows LVARs that have recently changed.

## Monitor SimVars

The SimVars page (`http://localhost:7672/simvars`) reads SimVars through SimConnect. SimVars cannot be listed from the sim, so add the ones you want to watch: search all ~1700 documented SimVars by name or description (filter by category; results open full screen, close with X or Esc) and click Watch, or type a name, which autocompletes and fills in the default unit. Values update live, and the watch list is saved between launches. SimVars are read-only for now.

## History

Click 📈 on an LVAR or SimVar row (or enter an LVAR name on the History page, `http://localhost:7672/history`) to record every change of that variable with its time. Each variable keeps its newest entries up to a limit (default 1000, max 10000); an optional minimum interval merges fast changes (e.g. altitude every frame) into at most one entry per interval, keeping the latest value. Entries can be copied as CSV. The subscription list is saved between launches, the recorded values are not. Agents share the same subscriptions through the MCP tools below.

## MCP server for AI agents

While the app runs it also serves an [MCP](https://modelcontextprotocol.io) endpoint at `http://localhost:7672/mcp` (Streamable HTTP), so agents such as Claude Code can read the sim. Add it to Claude Code with:

```
claude mcp add --transport http msfs http://localhost:7672/mcp
```

Tools (read-only towards the sim; nothing writes LVARs or fires events):

| Tool | What it does |
|---|---|
| `get_status` | FSUIPC and SimConnect connection state, LVAR/HVAR counts, aircraft title |
| `lvar_list` | Filter LVARs by words or regex, by "changed in the last N seconds" or change count; sort by name, most recent or most changes. Hides blacklisted LVARs by default |
| `lvar_get` | Current value and change history of named LVARs |
| `lvar_rescan` | Ask the sim for its current LVAR list and report the new ones |
| `lvar_mark` / `lvar_changes_since` | Snapshot, then see exactly which LVARs changed since (old and new value, how often, whether it ended up back where it was) |
| `lvar_record_changes` | Record for N seconds (or until the first matching change) and return what changed, e.g. while you press a cockpit button |
| `simvar_search` | Search the SimVar catalogue (names, units, descriptions, categories) |
| `simvar_read` | Read up to 50 SimVars once; the unit defaults to the catalogue unit |
| `simvar_watch_list` / `_add` / `_remove` | The SimVars page watch list, with live values |
| `hvar_list`, `kevent_search` | List the aircraft's H: variables, search the K: event catalogue |
| `history_subscribe` / `_unsubscribe` / `_list` / `_clear` | Manage history subscriptions (shared with the History page) |
| `history_get` | Recorded changes; poll with `afterSequence` for only new ones, `waitSeconds` to block until one arrives |

LVAR change history is tracked from app start, whether or not a browser tab is open. Requests carrying a browser `Origin` other than localhost are rejected.

Download: [Releases](https://github.com/Clamb94/MSFSVariableWatcher/releases)

![MSFSVariableWatcher](https://github.com/Clamb94/MSFSVariableWatcher/assets/17512695/9829ec03-bc35-41e0-9ca4-fbc9afc68afa)

## Features

- Search LVARs by name
- Rescan LVARs: picks up LVARs an aircraft creates after the initial scan (without reconnecting)
- Hide unchanged / keep-changed-once filtering
- Lock list: freeze the set of rows while values keep updating
- Blacklist LVARs to remove noise
- Write a value back to an LVAR (Set button)
- Search all documented SimVars (name, description, category, units incl. enum values)
- Watch SimVars (any name, index and unit; strings too), with a saved watch list
- History: record every change of chosen LVARs/SimVars (UI and MCP)
- MCP server for AI agents (LVAR change tracking, SimVar search and reads)

## Requirements

- Windows x64
- Microsoft Flight Simulator running, with FSUIPC + the WAPID WASM module active
- No .NET install needed: releases are self-contained single-file executables

## Build from source

```
dotnet restore
dotnet build
dotnet run --project MSFSVariableWatcher
```

The UI is served at `http://localhost:7672`.

Tests (no sim needed):

```
dotnet test
```

Standalone publish (self-contained, no .NET runtime required on the target machine):

```
dotnet publish MSFSVariableWatcher -r win-x64 -o publish -p:PublishSingleFile=true --self-contained true
```

The output folder contains `MSFSVariableWatcher.exe` plus `FSUIPC_WAPID.dll`, `SimConnect.dll` and `Microsoft.FlightSimulator.SimConnect.dll` (ship them together; they cannot be bundled into the exe).

## Credits & license

This tool uses the FSUIPC Client DLL for .NET by Paul Henty, and SimConnect from the Microsoft Flight Simulator SDK.

Licensed under the Apache License 2.0. See [LICENSE](LICENSE).
