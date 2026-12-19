// <copyright file="ToolCatalog.cs" company="yokkenUA">
// Copyright (c) yokkenUA. All rights reserved.
// </copyright>

namespace McpBridge.Mcp
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using GameHelper;
    using McpBridge.Memory;

    /// <summary>
    ///     The tool surface exposed over MCP. Phase 1: process/state introspection that reuses
    ///     GameHelper's maintained offsets, plus the raw read primitives needed for RE work.
    /// </summary>
    internal sealed partial class ToolCatalog
    {
        // A full walk of the game's committed private memory (~12 GB) takes ~40 s: reading another
        // process caps out around 200-300 MB/s. A shorter default silently truncates the scan,
        // which reads exactly like "not found".
        private const int DefaultScanBudgetMs = 45000;

        private readonly FrameDispatcher dispatcher;
        private readonly LiveOverlay overlay;
        private readonly List<ToolDefinition> tools = new();

        public ToolCatalog(FrameDispatcher dispatcher, LiveOverlay overlay)
        {
            this.dispatcher = dispatcher;
            this.overlay = overlay;
            this.Register();
            this.RegisterGameObjects();
            this.RegisterLive();
            this.RegisterOffsets();
            this.RegisterInspect();
        }

        /// <summary>Gets the tool list in MCP <c>tools/list</c> shape.</summary>
        public IReadOnlyList<object> Descriptors => this.tools
            .Select(t => (object)new { name = t.Name, description = t.Description, inputSchema = t.InputSchema })
            .ToList();

        /// <summary>Runs one tool by name.</summary>
        public object Call(string name, JsonElement arguments)
        {
            var tool = this.tools.FirstOrDefault(t => t.Name == name)
                       ?? throw new InvalidOperationException($"unknown tool '{name}'");

            if (!tool.RequiresGameThread)
            {
                return tool.Handler(arguments);
            }

            return this.dispatcher.Invoke(() => tool.Handler(arguments), tool.TimeoutMs);
        }

        private static object Schema(object properties, params string[] required) => new
        {
            type = "object",
            properties,
            required,
        };

        private static object ScanPayload(Memory.GameMemory.ScanResult result, long from = 0, long to = 0) => new
        {
            total = result.TotalMatches,
            timedOut = result.TimedOut,
            regionsScanned = result.RegionsScanned,
            bytesScanned = result.BytesScanned,
            range = to > 0 ? $"{Hex((ulong)from)}..{Hex((ulong)to)}" : "whole address space",
            addresses = result.Addresses.Select(Hex).ToList(),
        };

        /// <summary>
        ///     Resolves the optional scan window. A full walk costs ~40 s; when the interesting
        ///     region is already known, bounding it keeps the call well inside a client timeout.
        /// </summary>
        private static (long From, long To) ParseRange(JsonElement args)
        {
            if (args.TryGetProperty("nearAddress", out var near) && near.ValueKind != JsonValueKind.Null)
            {
                var centre = (long)ParseAddress(args, "nearAddress");
                var window = (long)Math.Clamp(ParseInt(args, "windowMb", 64), 1, 4096) * 1024 * 1024;
                return (Math.Max(0, centre - window), centre + window);
            }

            long from = 0;
            long to = 0;
            if (args.TryGetProperty("startAddress", out var s) && s.ValueKind != JsonValueKind.Null)
            {
                from = (long)ParseAddress(args, "startAddress");
            }

            if (args.TryGetProperty("endAddress", out var e) && e.ValueKind != JsonValueKind.Null)
            {
                to = (long)ParseAddress(args, "endAddress");
            }

            return (from, to);
        }

        private static string Hex(IntPtr value) => "0x" + ((ulong)value).ToString("X", CultureInfo.InvariantCulture);

        private static string Hex(ulong value) => "0x" + value.ToString("X", CultureInfo.InvariantCulture);

        private static IntPtr ParseAddress(JsonElement args, string name)
        {
            if (!args.TryGetProperty(name, out var element))
            {
                throw new InvalidOperationException($"'{name}' is required");
            }

            var text = element.ValueKind == JsonValueKind.Number
                ? element.GetInt64().ToString(CultureInfo.InvariantCulture)
                : element.GetString();

            if (string.IsNullOrWhiteSpace(text))
            {
                throw new InvalidOperationException($"'{name}' is empty");
            }

            text = text.Trim();
            var parsed = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? ulong.Parse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : ulong.Parse(text, CultureInfo.InvariantCulture);

            return (IntPtr)parsed;
        }

        private static int ParseInt(JsonElement args, string name, int fallback)
        {
            if (!args.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
            {
                return fallback;
            }

            return element.ValueKind == JsonValueKind.String
                ? int.Parse(element.GetString(), CultureInfo.InvariantCulture)
                : element.GetInt32();
        }

        private static bool ParseBool(JsonElement args, string name, bool fallback)
        {
            if (!args.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
            {
                return fallback;
            }

            return element.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => bool.TryParse(element.GetString(), out var parsed) ? parsed : fallback,
                _ => fallback,
            };
        }

        private static string ParseString(JsonElement args, string name, string fallback)
        {
            if (!args.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
            {
                return fallback;
            }

            return element.GetString() ?? fallback;
        }

        private void Register()
        {
            this.tools.Add(new ToolDefinition(
                "status",
                "GameHelper bridge status: whether the game is attached, PID, main module base/size, " +
                "current game state, and whether the plugin sees a loaded area.",
                Schema(new { }),
                true,
                _ => this.Status()));

            this.tools.Add(new ToolDefinition(
                "state",
                "Live game state resolved by GameHelper itself (no bridge-owned offsets): addresses of " +
                "InGameState / AreaInstance / LocalPlayer, area id+name, area level, area hash, entity counts.",
                Schema(new { }),
                true,
                _ => this.State()));

            this.tools.Add(new ToolDefinition(
                "read_value_at",
                "Read a single typed value at an address. type is one of u8,u16,u32,u64,i8,i16,i32,i64,f32,f64,ptr.",
                Schema(
                    new
                    {
                        address = new { type = "string", description = "Address, hex (0x...) or decimal." },
                        type = new { type = "string", description = "u8,u16,u32,u64,i8,i16,i32,i64,f32,f64,ptr (default u64)." },
                    },
                    "address"),
                false,
                args => this.ReadValue(args)));

            this.tools.Add(new ToolDefinition(
                "read_bytes_at",
                "Hex-dump bytes at an address (16 bytes per row with an ASCII gutter).",
                Schema(
                    new
                    {
                        address = new { type = "string", description = "Address, hex (0x...) or decimal." },
                        length = new { type = "integer", description = "Byte count (default 256, max 4096)." },
                    },
                    "address"),
                false,
                args => this.ReadBytes(args)));

            this.tools.Add(new ToolDefinition(
                "read_w_string",
                "Read an MSVC std::wstring (handles the small-string optimisation) at an address.",
                Schema(
                    new { address = new { type = "string", description = "Address of the wstring header." } },
                    "address"),
                false,
                args => new { address = Hex(ParseAddress(args, "address")), value = GameMemory.ReadStdWString(ParseAddress(args, "address")) }));

            this.tools.Add(new ToolDefinition(
                "read_string",
                "Read a null-terminated string buffer (utf16 or utf8).",
                Schema(
                    new
                    {
                        address = new { type = "string", description = "Address of the first character." },
                        encoding = new { type = "string", description = "utf16 (default) or utf8." },
                        maxChars = new { type = "integer", description = "Character cap (default 256)." },
                    },
                    "address"),
                false,
                args => new
                {
                    address = Hex(ParseAddress(args, "address")),
                    value = GameMemory.ReadNullTerminated(
                        ParseAddress(args, "address"),
                        !string.Equals(ParseString(args, "encoding", "utf16"), "utf8", StringComparison.OrdinalIgnoreCase),
                        Math.Clamp(ParseInt(args, "maxChars", 256), 1, 4096)),
                }));

            this.tools.Add(new ToolDefinition(
                "find_ptr_to",
                "Pointer back-search: scan committed private read-write memory for 8-byte-aligned fields " +
                "holding the given address.",
                Schema(
                    new
                    {
                        address = new { type = "string", description = "Target address." },
                        maxResults = new { type = "integer", description = "Max addresses returned (default 200)." },
                        budgetMs = new { type = "integer", description = "Scan time budget in ms (default 45000, max 120000)." },
                        startAddress = new { type = "string", description = "Lower bound of the scan; with endAddress this turns a full walk into a targeted one." },
                        endAddress = new { type = "string", description = "Upper bound of the scan." },
                        nearAddress = new { type = "string", description = "Scan only around this address (see windowMb)." },
                        windowMb = new { type = "integer", description = "Half-width in MB around nearAddress (default 64)." },
                    },
                    "address"),
                false,
                args =>
                {
                    var (from, to) = ParseRange(args);
                    var result = GameMemory.FindPointersTo(
                        ParseAddress(args, "address"),
                        Math.Clamp(ParseInt(args, "maxResults", 200), 1, 2000),
                        Math.Clamp(ParseInt(args, "budgetMs", DefaultScanBudgetMs), 1000, 120000),
                        from,
                        to);
                    return ScanPayload(result, from, to);
                }));

            this.tools.Add(new ToolDefinition(
                "find_bytes",
                "Scan committed private read-write memory for a byte pattern with wildcards, e.g. " +
                "\"96 6A ?? 00 36 00\". Finds unaligned data too (dat rows, packed structs) unless alignment is set.",
                Schema(
                    new
                    {
                        pattern = new { type = "string", description = "Hex bytes separated by spaces; ?? = any byte." },
                        alignment = new { type = "integer", description = "Only report hits at addresses divisible by this (default 1)." },
                        maxResults = new { type = "integer", description = "Max addresses returned (default 200)." },
                        budgetMs = new { type = "integer", description = "Scan time budget in ms (default 45000, max 120000)." },
                        startAddress = new { type = "string", description = "Lower bound of the scan; with endAddress this turns a full walk into a targeted one." },
                        endAddress = new { type = "string", description = "Upper bound of the scan." },
                        nearAddress = new { type = "string", description = "Scan only around this address (see windowMb)." },
                        windowMb = new { type = "integer", description = "Half-width in MB around nearAddress (default 64)." },
                    },
                    "pattern"),
                false,
                args =>
                {
                    var (from, to) = ParseRange(args);
                    var result = GameMemory.FindBytes(
                        ParseString(args, "pattern", string.Empty),
                        Math.Clamp(ParseInt(args, "alignment", 1), 1, 4096),
                        Math.Clamp(ParseInt(args, "maxResults", 200), 1, 2000),
                        Math.Clamp(ParseInt(args, "budgetMs", DefaultScanBudgetMs), 1000, 120000),
                        from,
                        to);
                    return ScanPayload(result, from, to);
                }));

            this.tools.Add(new ToolDefinition(
                "find_string",
                "Scan committed private read-write memory for a UTF-16 substring.",
                Schema(
                    new
                    {
                        text = new { type = "string", description = "Text to look for." },
                        maxResults = new { type = "integer", description = "Max addresses returned (default 200)." },
                        budgetMs = new { type = "integer", description = "Scan time budget in ms (default 45000, max 120000)." },
                        startAddress = new { type = "string", description = "Lower bound of the scan; with endAddress this turns a full walk into a targeted one." },
                        endAddress = new { type = "string", description = "Upper bound of the scan." },
                        nearAddress = new { type = "string", description = "Scan only around this address (see windowMb)." },
                        windowMb = new { type = "integer", description = "Half-width in MB around nearAddress (default 64)." },
                    },
                    "text"),
                false,
                args =>
                {
                    var (from, to) = ParseRange(args);
                    var result = GameMemory.FindString(
                        ParseString(args, "text", string.Empty),
                        Math.Clamp(ParseInt(args, "maxResults", 200), 1, 2000),
                        Math.Clamp(ParseInt(args, "budgetMs", DefaultScanBudgetMs), 1000, 120000),
                        from,
                        to);
                    return ScanPayload(result, from, to);
                }));
        }

        private object Status()
        {
            var pid = Core.Process.Pid;
            if (pid == 0)
            {
                return new { attached = false, reason = "GameHelper is not attached to the game process." };
            }

            string moduleBase = null;
            string moduleSize = null;
            string processName = null;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                processName = process.ProcessName;
                moduleBase = Hex((ulong)process.MainModule!.BaseAddress);
                moduleSize = Hex((ulong)process.MainModule.ModuleMemorySize);
            }
            catch (Exception ex)
            {
                processName = "unavailable: " + ex.Message;
            }

            var inGame = Core.States.GameCurrentState;
            return new
            {
                attached = true,
                pid,
                processName,
                moduleBase,
                moduleSize,
                gameState = inGame.ToString(),
                foreground = Core.Process.Foreground,
                areaLoaded = Core.States.InGameStateObject.CurrentAreaInstance.Address != IntPtr.Zero,
            };
        }

        private object State()
        {
            var states = Core.States;
            var inGame = states.InGameStateObject;
            var area = inGame.CurrentAreaInstance;
            var world = inGame.CurrentWorldInstance;
            var player = area.Player;

            return new
            {
                gameState = states.GameCurrentState.ToString(),
                addresses = new
                {
                    gameStates = Hex(states.Address),
                    inGameState = Hex(inGame.Address),
                    areaInstance = Hex(area.Address),
                    worldData = Hex(world.Address),
                    gameUi = Hex(inGame.GameUi.Address),
                    localPlayer = Hex(player?.Address ?? IntPtr.Zero),
                    serverData = Hex(area.ServerDataObject?.Address ?? IntPtr.Zero),
                },
                area = new
                {
                    id = world.AreaDetails.Id,
                    name = world.AreaDetails.Name,
                    act = world.AreaDetails.Act,
                    isTown = world.AreaDetails.IsTown,
                    isHideout = world.AreaDetails.IsHideout,
                    level = area.CurrentAreaLevel,
                    hash = area.AreaHash,
                },
                entities = new
                {
                    awake = area.AwakeEntities.Count,
                    sleeping = area.SleepingEntities.Count,
                    networkBubble = area.NetworkBubbleEntityCount,
                },
                player = new
                {
                    address = Hex(player?.Address ?? IntPtr.Zero),
                    path = player?.Path,
                    id = player?.Id ?? 0,
                },
            };
        }

        private object ReadValue(JsonElement args)
        {
            var address = ParseAddress(args, "address");
            var type = ParseString(args, "type", "u64").ToLowerInvariant();

            object value;
            switch (type)
            {
                case "u8": value = GameMemory.TryRead<byte>(address, out var u8) ? u8 : (object)null; break;
                case "i8": value = GameMemory.TryRead<sbyte>(address, out var i8) ? i8 : (object)null; break;
                case "u16": value = GameMemory.TryRead<ushort>(address, out var u16) ? u16 : (object)null; break;
                case "i16": value = GameMemory.TryRead<short>(address, out var i16) ? i16 : (object)null; break;
                case "u32": value = GameMemory.TryRead<uint>(address, out var u32) ? u32 : (object)null; break;
                case "i32": value = GameMemory.TryRead<int>(address, out var i32) ? i32 : (object)null; break;
                case "i64": value = GameMemory.TryRead<long>(address, out var i64) ? i64 : (object)null; break;
                case "f32": value = GameMemory.TryRead<float>(address, out var f32) ? f32 : (object)null; break;
                case "f64": value = GameMemory.TryRead<double>(address, out var f64) ? f64 : (object)null; break;
                case "ptr":
                case "u64":
                default:
                    value = GameMemory.TryRead<ulong>(address, out var u64) ? u64 : (object)null;
                    break;
            }

            if (value == null)
            {
                throw new InvalidOperationException($"read failed at {Hex(address)}");
            }

            string hex = null;
            if (value is float || value is double)
            {
                hex = null;
            }
            else
            {
                hex = Hex(Convert.ToUInt64(value, CultureInfo.InvariantCulture) & ulong.MaxValue);
            }

            return new { address = Hex(address), type, value, hex };
        }

        private object ReadBytes(JsonElement args)
        {
            var address = ParseAddress(args, "address");
            var length = Math.Clamp(ParseInt(args, "length", 256), 1, 4096);
            var bytes = GameMemory.ReadBytes(address, length)
                        ?? throw new InvalidOperationException($"read failed at {Hex(address)}");

            var dump = new StringBuilder();
            for (var row = 0; row < bytes.Length; row += 16)
            {
                var count = Math.Min(16, bytes.Length - row);
                dump.Append(Hex((ulong)(address + row)).PadRight(18));
                for (var i = 0; i < 16; i++)
                {
                    dump.Append(i < count ? bytes[row + i].ToString("X2", CultureInfo.InvariantCulture) + " " : "   ");
                }

                dump.Append(' ');
                for (var i = 0; i < count; i++)
                {
                    var c = (char)bytes[row + i];
                    dump.Append(c >= ' ' && c <= '~' ? c : '.');
                }

                dump.Append('\n');
            }

            return new { address = Hex(address), bytesRead = bytes.Length, dump = dump.ToString() };
        }

        /// <summary>One MCP tool.</summary>
        internal sealed class ToolDefinition
        {
            public ToolDefinition(
                string name,
                string description,
                object inputSchema,
                bool requiresGameThread,
                Func<JsonElement, object> handler,
                int timeoutMs = 5000)
            {
                this.Name = name;
                this.Description = description;
                this.InputSchema = inputSchema;
                this.RequiresGameThread = requiresGameThread;
                this.Handler = handler;
                this.TimeoutMs = timeoutMs;
            }

            public string Name { get; }

            public string Description { get; }

            public object InputSchema { get; }

            public bool RequiresGameThread { get; }

            /// <summary>How long the game thread may spend on this tool. Most are instant; a sweep is not.</summary>
            public int TimeoutMs { get; }

            public Func<JsonElement, object> Handler { get; }
        }
    }
}
