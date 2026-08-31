# McpBridge

A **GameHelper2 plugin** that exposes a read-only **MCP endpoint** over loopback, so tooling
(Claude Code, scripts) can query live Path of Exile 2 state *through GameHelper itself*.

The point: **stop maintaining a second copy of the game offsets.** The standalone research tool
carried its own AOB signature and struct offsets and broke on its own schedule. Running inside
GameHelper, the bridge reuses `Core.States` — offsets that upstream already maintains (plus their
OffsetHelper) — and inherits the elevation GameHelper needs to attach.

## Status

**Phase 1** — transport + process/state introspection + raw read primitives.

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
`timedOut`, so a truncated walk is visible instead of looking like a clean miss.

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

Planned: entities/components, stats, UI-tree and Atlas tools on top of GameHelper's parsed objects
(Phase 2), then in-process extras — highlighting an address/element in the overlay, waiting on game
events, and reading other plugins' resolved state (Phase 3).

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
