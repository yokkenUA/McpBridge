# McpBridge

A **GameHelper2 plugin** that exposes a read-only **MCP endpoint** over loopback, so tooling
(Claude Code, scripts) can query live Path of Exile 2 state *through GameHelper itself*.

The point: **stop maintaining a second copy of the game offsets.** The standalone research tool
carried its own AOB signature and struct offsets and broke on its own schedule. Running inside
GameHelper, the bridge reuses `Core.States` — offsets that upstream already maintains (plus their
OffsetHelper) — and inherits the elevation GameHelper needs to attach.

## Status

**Phases 1-2** — transport, process/state introspection, raw read primitives, and the parsed
entity / UI / Atlas surface.

| Tool | Game thread | What it does |
|---|---|---|
| `status` | yes | attached?, PID, main module base/size, game state, foreground, area loaded |
| `state` | yes | addresses of InGameState / AreaInstance / WorldData / GameUi / LocalPlayer / ServerData, area id+name+level+hash, entity counts |
| `read_value_at` | no | one typed value (`u8…u64`, `i8…i64`, `f32`, `f64`, `ptr`) |
| `read_bytes_at` | no | hex dump (16/row + ASCII gutter), max 4096 bytes |
| `read_w_string` | no | MSVC `std::wstring` incl. small-string optimisation |
| `read_string` | no | null-terminated buffer, `utf16` or `utf8` |
| `find_ptr_to` | no | pointer back-search over committed private memory |
| `find_string` | no | UTF-16 substring scan over the same regions |

Both scans take `budgetMs` (default 45 s) and report `regionsScanned` / `bytesScanned` alongside
`timedOut`, so a truncated walk is visible instead of looking like a clean miss. They also take a
window — `startAddress`/`endAddress`, or `nearAddress` + `windowMb` — which turns a ~40 s full walk
into a targeted scan that finishes well inside a client timeout.

`atlas_nodes` pages: `offset` plus `hasMore` in the reply (a loaded atlas can hold ~1000 nodes and one
call returns at most 500).

### Scanning gotchas (learned the hard way)

- `VirtualQueryEx` needs **`PROCESS_QUERY_INFORMATION`** (or the LIMITED variant). A handle with
  only `PROCESS_VM_READ` reads memory fine but fails every region query — the walk then covers zero
  regions and returns "0 matches", which is indistinguishable from a real miss. The first failed
  query now throws instead.
- `ReadProcessMemory` reads **exactly** the requested length: passing a shared 1 MB buffer fails
  outright on any smaller region. Chunks use exactly-sized buffers.
- Accept **any readable** protection, not just read-write: read-only and untouched copy-on-write
  pages hold plenty of the strings worth finding.
- Reading another process caps out near 200-300 MB/s, so a full ~12 GB walk needs ~40 s. Matching
  must be vectorised (`Span.IndexOf`); a naive per-offset compare cannot finish in any usable budget.

### Phase 2 — parsed game objects (no bridge-owned offsets)

| Tool | Game thread | What it does |
|---|---|---|
| `entities` | yes | area entity list, filterable by metadata path, sorted by distance: id, address, path, type/subtype/state, grid, life, rarity |
| `entity` | yes | one entity in full: component name→address map, life, render, mods (`ModNames`), buffs, stats (`withStats` / `statsFilter` — the dictionaries run to hundreds of entries) |
| `ui_roots` | yes | named UI roots GameHelper tracks, with addresses, visibility and child counts |
| `ui_element` | yes | walk the UI tree from a named root or address along a path of child indices |
| `atlas_nodes` | yes | Atlas nodes: map id, display name, grid, biome, state, content names, badges, effects, connections (Atlas panel must be open) |
| `atlas_node` | yes | one node by index or grid, plus raw content tokens and badge ids |

Two places where the core keeps things to itself, and how the bridge gets at them — both are
brittle points worth knowing about:

- `Entity.componentAddresses` is `internal`, so the component map is read reflectively rather than
  re-deriving the lookup (and re-introducing offsets).
- `UiElementBase`'s constructor is `internal`; elements are built through the core's own
  `PluginUiElementReflection` helper, which exists for exactly this.

UI leaf text uses the `+0x4C0` heuristic — the one offset the bridge still owns — and is reported
as best-effort (`null` when it does not resolve).

### Phase 3 — things only an in-process bridge can do

| Tool | Game thread | What it does |
|---|---|---|
| `highlight` | yes | outlines a UI element (address), an Atlas node (index/grid) or an entity (id) on the game overlay, with a label, colour and self-expiry |
| `highlight_clear` | no | removes every marker |
| `wait_for` | no | blocks until `areaChange`, `uiVisible` (named root), `atlasReady`, or `valueChanged` (address+type) — instead of polling |
| `plugins` | yes | which plugins GameHelper has loaded and which are enabled |
| `plugin_state` | yes | another plugin's live settings/state, flattened to primitives |

Markers and watchers are driven from `DrawUI`: `LiveOverlay.Tick()` evaluates pending `wait_for`
predicates on the render thread, `Draw()` paints markers on the background draw list. Entity markers
re-project every frame through `WorldData.WorldToScreen`, so they track a moving target.

`wait_for` holds an HTTP worker (not the game thread) for up to `timeoutMs`. MCP clients usually give
up around 60 s, so keep `timeoutMs` under that when calling as a tool, or POST directly for longer waits.

`plugins`/`plugin_state` reach `PManager` reflectively (it is `internal`), which is the third internal
API the bridge depends on — see the brittle-points list above.

## Design notes

- **Transport** is a hand-rolled JSON-RPC 2.0 over `HttpListener` (`127.0.0.1` only, stateless).
  ASP.NET Core was deliberately avoided: pulling it into a plugin assembly-load-context makes
  GameHelper's hot-unload unreliable.
- **Threading.** GameHelper mutates its parsed `RemoteObject`s per frame, so tools that read
  `Core.States` are marshalled onto the render thread by `FrameDispatcher` (drained in `DrawUI`
  within a per-frame budget). Raw memory reads and heap scans use the bridge's own read-only
  process handle and run straight on the HTTP worker thread — they never stall the game.
- **Read-only.** No tool writes game memory.

## Build / use

Built as part of the fork's plugin set (the project lives at `GIT/Plugins/McpBridge`, mounted via a
directory junction):

```powershell
dotnet build GIT\Plugins\McpBridge\McpBridge.csproj -c Debug
```

GameHelper shadow-copies plugin DLLs, so **restart GameHelper** after a rebuild. Enable *McpBridge*
in the plugin list; the endpoint auto-starts on port **3002** (3001 is the old standalone server).

Client registration (`.mcp.json`):

```json
"gh-bridge": { "type": "http", "url": "http://127.0.0.1:3002" }
```
