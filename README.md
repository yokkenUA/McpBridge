# McpBridge

A **GameHelper2 plugin** that lets an **AI agent read the running game**.

It exposes an [MCP](https://modelcontextprotocol.io) endpoint on loopback, so a client like Claude
Code can ask the game direct questions — *what is around me, what does this UI element hold, what is
on the Atlas, what changed at this address* — and get structured answers instead of guesses or
screenshots.

Everything is **read-only** towards the game. No tool writes game memory, sends input, or automates play.
The one action, `reload_plugin`, only reloads GameHelper plugins from disk.

## Why a plugin

Reading a game normally means maintaining your own signature scan and a pile of struct offsets that
break on patch day. This plugin sits inside GameHelper and answers from `Core.States` — the offsets
GameHelper already maintains — so it keeps working for as long as GameHelper does, and it inherits
the elevation needed to attach to the game.

Living in-process also buys things an outside tool simply cannot do: it can draw on the overlay, and
it can wait on a game event instead of polling for it.

## Install

1. Drop the project into `Plugins/McpBridge` and build it:

   ```powershell
   dotnet build Plugins\McpBridge\McpBridge.csproj -c Debug
   ```

   The build copies the DLL into GameHelper's `Plugins` output folder.
2. **Restart GameHelper** (it holds plugin DLLs while running), then enable **McpBridge** in the
   plugin list. The endpoint auto-starts on port **3002**; the settings panel shows its status, lets
   you change the port, and lists recent activity.
3. Point your MCP client at it. For Claude Code, in `.mcp.json`:

   ```json
   {
     "mcpServers": {
       "gh-bridge": { "type": "http", "url": "http://127.0.0.1:3002" }
     }
   }
   ```

The game and GameHelper must be running for tools to return data; the plugin re-attaches on its own
when you restart the game.

## What the agent can ask

### Game state and raw memory

| Tool | What it does |
|---|---|
| `status` | is the game attached, PID, main module base/size, game state, area loaded |
| `state` | addresses of InGameState / AreaInstance / WorldData / GameUi / LocalPlayer / ServerData, plus area id, name, level, hash and entity counts |
| `read_value_at` | one typed value (`u8…u64`, `i8…i64`, `f32`, `f64`, `ptr`) |
| `read_bytes_at` | hex dump, 16 bytes per row with an ASCII gutter |
| `read_w_string` | MSVC `std::wstring`, small-string optimisation handled |
| `read_string` | null-terminated buffer, `utf16` or `utf8` |
| `find_ptr_to` | pointer back-search — who points at this address |
| `find_string` | UTF-16 substring scan over committed memory |

Both scans report `regionsScanned` / `bytesScanned` next to `timedOut`, so a truncated walk is
visible instead of looking like a clean miss. A full walk of a multi-gigabyte process takes ~40 s;
when you already know roughly where to look, pass a window (`startAddress`/`endAddress`, or
`nearAddress` + `windowMb`) and it returns immediately.

### Parsed game objects

| Tool | What it does |
|---|---|
| `entities` | entities in the area, filterable by metadata path, sorted by distance: id, address, path, type, grid, life, rarity |
| `entity` | one entity in full: component name→address map, life, render, mods, buffs, stats (`withStats` / `statsFilter` — the dictionaries hold hundreds of entries) |
| `ui_roots` | named UI roots GameHelper tracks, with addresses, visibility and child counts |
| `ui_element` | walk the UI tree from a root or address along a path of child indices |
| `ui_find_text` | search the UI tree (breadth-first) for elements whose label text or string id contains a query; returns each hit's index path |
| `ui_at` | every visible element whose on-screen rect contains a point (default: the mouse), smallest first |
| `ui_tree` | recursive dump of a UI subtree to a depth, under a node budget (path, flags, rect, id, text per node) |
| `dump` | reflective dump of any `GameHelper.Core` object by member path, e.g. `States.InGameStateObject.CurrentAreaInstance.Player` (`[n]` / `[key]` index collections) |
| `loaded_files` | game files loaded for the current area (`Core.CurrentAreaLoadedFiles`), substring-filtered |
| `atlas_nodes` | Atlas nodes: map id, name, grid, biome, state, content, badges, effects, connections (pages via `offset` / `hasMore`) |
| `atlas_node` | one node by index or grid, plus its raw content tokens and badge ids |

Atlas tools need the Atlas (WORLD) panel open — that is when GameHelper caches the nodes.

### Live, in-process

| Tool | What it does |
|---|---|
| `highlight` | outline a UI element, Atlas node or entity on the game overlay, with a label and colour; it expires on its own |
| `highlight_clear` | remove every marker |
| `wait_for` | block until `areaChange`, `uiVisible` (named root), `atlasReady`, or `valueChanged` (address + type) |
| `plugins` | which plugins GameHelper has loaded, and which are enabled |
| `plugin_state` | another plugin's live settings/state, flattened to primitives |
| `reload_plugin` | reload one plugin's DLL from disk (or all, with no name), keeping whether it was enabled; reloading the bridge itself only queues it |
| `offsets_verify` | patch day: run GameHelper's own OffsetHelper sweep and report which `GameOffsets` structs still match the running client, with recovered offset candidates |

`offsets_verify` is the one to reach for after a game update. It drives
`GameHelper.Ui.OffsetHelperEngine`, which walks the `[StructLayout]` offset structs, reads live
instances out of the game and runs value-based anchor checks on each field (a component's
back-pointer to its entity, `First <= Last <= End` on a `StdVector`, a UI element's `Self` pointer
equalling its own address, pointer fields being in range and readable). The summary is one line per
struct; `name=<struct>` returns its field table plus `configured -> candidate` offset suggestions,
which is what you patch `GameOffsets` with. `maxHealth` / `maxMana` / `maxEnergyShield` off the
character sheet turn otherwise ambiguous vitals into exact anchors. It covers GameHelper's own
offsets only -- a plugin's private offsets live outside `GameOffsets`, so check those through
`plugin_state` (if what a plugin resolved reads as empty or nonsense, one of its offsets moved).

`highlight` is the answer to "which one do you mean" — the agent can point at a thing on your screen
instead of describing an address. Entity markers re-project every frame, so they follow a moving
target.

`wait_for` holds an HTTP worker (never the game thread) until the condition holds. MCP clients
usually abandon a call around 60 s, so keep `timeoutMs` under that when calling it as a tool.

## How it works

- **Transport** — hand-rolled JSON-RPC 2.0 over `HttpListener`, bound to `127.0.0.1`, stateless.
  ASP.NET Core was deliberately avoided: pulling it into a plugin assembly-load-context makes
  GameHelper's plugin hot-unload unreliable.
- **Threading** — GameHelper rebuilds its parsed objects every frame, so tools that read
  `Core.States` are marshalled onto the render thread by `FrameDispatcher` (drained in `DrawUI`
  inside a per-frame budget). Raw reads and memory scans use the plugin's own read-only process
  handle and run on the HTTP worker, so a multi-second scan never stalls the game.
- **Overlay and events** — `LiveOverlay.Tick()` evaluates pending `wait_for` predicates on the render
  thread and `Draw()` paints markers on the ImGui background draw list.

### Notes for contributors

Three GameHelper APIs are `internal`, and the plugin reaches them by reflection. They are the most
likely things to break when the core changes:

- `Entity.componentAddresses` — the component name→address map behind `entity`.
- `UiElementBase`'s constructor — elements are built through the core's own
  `PluginUiElementReflection` helper, which exists for this purpose.
- `PManager.Plugins` — the loaded-plugin list behind `plugins` / `plugin_state`.
- `GameHelper.Plugin.PluginReloader` (public, newer cores only) — behind `reload_plugin`. Found by
  reflection so an older core still loads the plugin; the tool then reports it is unsupported.
- `OffsetHelperEngine.RunSweep` and its result types — behind `offsets_verify`. Reflection is also
  what lets the tool degrade to a clear "this build has no OffsetHelper" message on an older core
  instead of failing to load.

Two threading details worth knowing if you add tools: a game-thread tool gets `ToolDefinition
.TimeoutMs` on the render thread (5 s by default — `offsets_verify` asks for 60 s, since a sweep
walks every struct over several roots), and the JSON writer is configured with
`AllowNamedFloatingPointLiterals`, because game floats are genuinely infinite sometimes (a permanent
buff's remaining duration) and plain JSON has no literal for that — without it the serializer throws
mid-response and the whole call fails with nothing readable.

Memory scanning has four non-obvious requirements, all of which look identical when you get them
wrong — the scan quietly reports "0 matches":

- `VirtualQueryEx` needs **`PROCESS_QUERY_INFORMATION`** (or the LIMITED variant). A handle with only
  `PROCESS_VM_READ` reads memory fine but fails every region query, so the walk covers nothing. The
  first failed query now throws instead of returning empty.
- `ReadProcessMemory` reads **exactly** the requested length, so a shared 1 MB buffer fails outright
  on any smaller region. Chunks use exactly-sized buffers.
- Accept **any readable** protection, not just read-write — read-only and untouched copy-on-write
  pages hold plenty of what is worth finding.
- Matching must be vectorised (`Span.IndexOf`); reading another process caps out near 200-300 MB/s,
  so a naive per-offset compare cannot finish a full walk in any usable budget.

## Safety

Read-only towards the game by construction: there is no memory write, no input injection, and no
automation. `reload_plugin` acts on GameHelper itself (plugin assemblies), never on the game. The endpoint
listens on loopback only, and only while GameHelper runs with the plugin enabled.
