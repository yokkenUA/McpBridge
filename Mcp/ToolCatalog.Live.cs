// <copyright file="ToolCatalog.Live.cs" company="yokkenUA">
// Copyright (c) yokkenUA. All rights reserved.
// </copyright>

namespace McpBridge.Mcp
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Linq;
    using System.Numerics;
    using System.Reflection;
    using System.Text.Json;
    using GameHelper;
    using McpBridge.Memory;

    /// <summary>
    ///     Phase 3: the things that only work from inside GameHelper — drawing on the overlay,
    ///     waiting on game events, and reading the state of the other loaded plugins.
    /// </summary>
    internal sealed partial class ToolCatalog
    {
        private static readonly Dictionary<string, Vector4> Palette = new(StringComparer.OrdinalIgnoreCase)
        {
            ["red"] = new(1f, 0.25f, 0.25f, 1f),
            ["green"] = new(0.3f, 1f, 0.4f, 1f),
            ["blue"] = new(0.4f, 0.6f, 1f, 1f),
            ["yellow"] = new(1f, 0.9f, 0.3f, 1f),
            ["magenta"] = new(1f, 0.4f, 1f, 1f),
            ["cyan"] = new(0.3f, 1f, 1f, 1f),
            ["white"] = new(1f, 1f, 1f, 1f),
        };

        private void RegisterLive()
        {
            this.tools.Add(new ToolDefinition(
                "highlight",
                "Outline something on the game overlay so it can be identified on screen: a UI element " +
                "(by address), an Atlas node (by index or grid), an entity (by id), or world grid points. Fades on its own.",
                Schema(new
                {
                    uiAddress = new { type = "string", description = "UI element address to outline." },
                    atlasIndex = new { type = "integer", description = "Atlas node index to outline." },
                    atlasGrid = new { type = "array", items = new { type = "integer" }, description = "[x,y] Atlas grid position to outline." },
                    entityId = new { type = "integer", description = "Entity id to circle in the world." },
                    worldGrid = new { type = "array", items = new { }, description = "Area grid point [x,y] (numbers) or a list of points [[x,y],...] to mark in the world; labels default to the point index." },
                    radius = new { type = "number", description = "With worldGrid: also draw a ground circle of this radius in grid units (default 0 = cross only)." },
                    label = new { type = "string", description = "Text drawn next to the marker." },
                    colour = new { type = "string", description = "red, green, blue, yellow, magenta, cyan, white (default yellow)." },
                    durationMs = new { type = "integer", description = "How long it stays (default 15000, max 600000)." },
                }),
                true,
                args => this.Highlight(args)));

            this.tools.Add(new ToolDefinition(
                "highlight_clear",
                "Removes every marker this bridge is drawing.",
                Schema(new { }),
                false,
                _ => new { cleared = this.overlay.Clear() }));

            this.tools.Add(new ToolDefinition(
                "wait_for",
                "Block until something happens in the game, instead of polling: 'areaChange' (the player " +
                "loads a different area), 'uiVisible' (a named UI root becomes visible/hidden), " +
                "'atlasReady' (Atlas nodes are cached), or 'valueChanged' (a memory value changes).",
                Schema(
                    new
                    {
                        condition = new { type = "string", description = "areaChange | uiVisible | atlasReady | valueChanged" },
                        root = new { type = "string", description = "uiVisible: the named root from 'ui_roots'." },
                        visible = new { type = "boolean", description = "uiVisible: wait for this state (default true)." },
                        address = new { type = "string", description = "valueChanged: address to watch." },
                        type = new { type = "string", description = "valueChanged: value type (default u32)." },
                        timeoutMs = new { type = "integer", description = "Give up after this long (default 30000, max 120000)." },
                    },
                    "condition"),
                false,
                args => this.WaitFor(args)));

            this.tools.Add(new ToolDefinition(
                "plugins",
                "The plugins GameHelper currently has loaded, and whether each one is enabled.",
                Schema(new { }),
                true,
                _ => this.Plugins()));

            this.tools.Add(new ToolDefinition(
                "plugin_state",
                "Read another plugin's live state. With just 'name' it returns the plugin's Settings plus " +
                "'members': every instance field/property on the plugin, which is the menu for the next call. " +
                "Pass 'member' to dump one of those by name -- INCLUDING private ones, so a plugin's own " +
                "resolved working state (caches, per-entity views, computed values) can be read instead of " +
                "re-deriving it from memory here. Runs on the game thread, so live collections are not " +
                "being mutated mid-read.",
                Schema(
                    new
                    {
                        name = new { type = "string", description = "Plugin name as reported by 'plugins'." },
                        member = new
                        {
                            type = "string",
                            description = "Field or property to dump (private included). Omit for Settings + the member list.",
                        },
                        depth = new
                        {
                            type = "integer",
                            description = "How deep to flatten nested objects (default 4, max 8). Lower it if the dump is huge.",
                        },
                    },
                    "name"),
                true,
                args => this.PluginState(args)));

            this.tools.Add(new ToolDefinition(
                "reload_plugin",
                "Reload a plugin's DLL from disk (after rebuilding it), keeping whether it was enabled -- the " +
                "same as Settings -> Plugins -> Reload, without clicking. Pass 'name' for one plugin, or omit it " +
                "(or '*') to reload all of them. Waits for the reload and reports the result. Reloading this " +
                "bridge itself (or all plugins) drops the connection, so that is only queued: wait a moment and " +
                "call 'status' again. Needs a GameHelper build with the public reload API.",
                Schema(new
                {
                    name = new { type = "string", description = "Plugin name as reported by 'plugins'. Omit or '*' for all plugins." },
                }),
                false,
                args => ReloadPlugin(args)));
        }

        // Generous: the reload runs on the next frame, and a plugin's SaveSettings/OnDisable/OnEnable
        // plus the assembly load all happen inside it.
        private const int ReloadWaitMs = 20000;

        // A reload of the bridge itself closes this HTTP listener, which would cut the reply off.
        // Answer first, then ask GameHelper for the reload once the response is on the wire.
        private const int SelfReloadDelayMs = 500;

        private static object ReloadPlugin(JsonElement args)
        {
            var name = ParseString(args, "name", string.Empty)?.Trim() ?? string.Empty;
            bool all = name.Length == 0 || name == "*";

            // Resolved by reflection so the bridge still loads on a GameHelper without this API.
            var reloader = typeof(Core).Assembly.GetType("GameHelper.Plugin.PluginReloader");
            var request = reloader?.GetMethod(
                "RequestReload", BindingFlags.Public | BindingFlags.Static, new[] { typeof(string) });
            if (request == null)
            {
                return new
                {
                    supported = false,
                    error = "this GameHelper build has no public plugin reload API (GameHelper.Plugin.PluginReloader); " +
                            "update GameHelper, or use Settings -> Plugins -> Reload all plugins",
                };
            }

            var selfName = typeof(ToolCatalog).Assembly.GetName().Name;
            if (all || string.Equals(name, selfName, StringComparison.OrdinalIgnoreCase))
            {
                var target = all ? null : name;
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(SelfReloadDelayMs).ConfigureAwait(false);
                    request.Invoke(null, new object[] { target });
                });
                return new
                {
                    queued = true,
                    name = all ? "*" : name,
                    note = "the bridge reloads too, so this connection drops; call 'status' again in a few seconds",
                };
            }

            var task = (System.Threading.Tasks.Task)request.Invoke(null, new object[] { name });
            if (!task.Wait(ReloadWaitMs))
            {
                return new
                {
                    queued = true,
                    completed = false,
                    name,
                    note = $"still pending after {ReloadWaitMs} ms (GameHelper not rendering frames?); it runs on the next frame",
                };
            }

            var result = task.GetType().GetProperty("Result")?.GetValue(task);
            return new
            {
                completed = true,
                name = result == null ? name : Member(result, "Name") ?? name,
                success = result == null ? null : Member(result, "Success"),
                enabled = result == null ? null : Member(result, "Enabled"),
                loadedCount = result == null ? null : Member(result, "LoadedCount"),
                error = result == null ? null : Member(result, "Error"),
            };
        }

        private static IEnumerable<object> PluginContainers()
        {
            var managerType = typeof(Core).Assembly.GetType("GameHelper.Plugin.PManager")
                              ?? throw new InvalidOperationException("PManager not found in GameHelper");
            var field = managerType.GetField("Plugins", BindingFlags.NonPublic | BindingFlags.Static)
                        ?? managerType.GetField("Plugins", BindingFlags.Public | BindingFlags.Static)
                        ?? throw new InvalidOperationException("PManager.Plugins not found");
            return field.GetValue(null) is IEnumerable list ? list.Cast<object>() : Array.Empty<object>();
        }

        /// <summary>Instance fields and properties on a plugin, private included, minus compiler noise.</summary>
        private static List<string> MemberNames(Type type)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var names = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var f in type.GetFields(flags))
            {
                // Auto-property backing fields duplicate the property under an unusable name.
                if (f.Name.IndexOf('<') >= 0) continue;
                names.Add(f.Name);
            }

            foreach (var pr in type.GetProperties(flags))
            {
                if (pr.GetIndexParameters().Length > 0) continue;
                names.Add(pr.Name);
            }

            return new List<string>(names);
        }

        private static bool HasMember(Type type, string name)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            return type.GetField(name, flags) != null || type.GetProperty(name, flags) != null;
        }

        private static object Member(object target, string name)
        {
            var type = target.GetType();
            var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (property != null)
            {
                return property.GetValue(target);
            }

            var field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return field?.GetValue(target);
        }

        /// <summary>Flattens an object to primitives so any plugin's settings can be returned as JSON.</summary>
        private static object Flatten(object value, int depth)
        {
            if (value == null)
            {
                return null;
            }

            var type = value.GetType();
            if (type.IsPrimitive || value is string || value is decimal)
            {
                return value;
            }

            if (type.IsEnum)
            {
                return value.ToString();
            }

            // A System.Type is metadata, not game data, and walking it detonates: reflection exposes
            // DeclaringMethod / TypeId / nested attribute graphs, and most of those THROW when read
            // (they came back as "unreadable: Exception has been thrown by the target of an
            // invocation"). One Type in the payload blew a single struct's field table up to 485 KB
            // and buried the field rows that were the whole point of asking. The name is all a caller
            // can use anyway.
            if (value is Type reflected)
            {
                return reflected.FullName ?? reflected.Name;
            }

            if (value is Vector2 v2)
            {
                return new { x = v2.X, y = v2.Y };
            }

            if (value is Vector4 v4)
            {
                return new { x = v4.X, y = v4.Y, z = v4.Z, w = v4.W };
            }

            if (depth <= 0)
            {
                return type.Name;
            }

            if (value is IDictionary dictionary)
            {
                var mapped = new Dictionary<string, object>();
                var i = 0;
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (i++ >= 50)
                    {
                        mapped["…"] = $"{dictionary.Count} entries total";
                        break;
                    }

                    mapped[entry.Key?.ToString() ?? "null"] = Flatten(entry.Value, depth - 1);
                }

                return mapped;
            }

            if (value is IEnumerable enumerable)
            {
                var items = new List<object>();
                foreach (var item in enumerable)
                {
                    if (items.Count >= 50)
                    {
                        items.Add("…");
                        break;
                    }

                    items.Add(Flatten(item, depth - 1));
                }

                return items;
            }

            var result = new Dictionary<string, object>();
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                try
                {
                    result[property.Name] = Flatten(property.GetValue(value), depth - 1);
                }
                catch (Exception ex)
                {
                    result[property.Name] = "unreadable: " + ex.Message;
                }
            }

            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                try
                {
                    result[field.Name] = Flatten(field.GetValue(value), depth - 1);
                }
                catch (Exception ex)
                {
                    result[field.Name] = "unreadable: " + ex.Message;
                }
            }

            return result;
        }

        private object Highlight(JsonElement args)
        {
            var label = ParseString(args, "label", null);
            var colourName = ParseString(args, "colour", "yellow");
            var colour = Palette.TryGetValue(colourName, out var picked) ? picked : Palette["yellow"];
            var duration = Math.Clamp(ParseInt(args, "durationMs", 15000), 500, 600000);

            if (args.TryGetProperty("entityId", out var entityElement) && entityElement.ValueKind != JsonValueKind.Null)
            {
                var id = (uint)ParseInt(args, "entityId", 0);
                var area = Core.States.InGameStateObject.CurrentAreaInstance;
                var entity = area.AwakeEntities.Values.FirstOrDefault(e => e.Id == id)
                             ?? throw new InvalidOperationException($"no awake entity with id {id}");
                this.overlay.Add(LiveOverlay.MarkerKind.Entity, IntPtr.Zero, id, label ?? entity.Path, colour, duration);
                return new { drawn = "entity", id, path = entity.Path, durationMs = duration };
            }

            if (args.TryGetProperty("worldGrid", out var worldElement) && worldElement.ValueKind == JsonValueKind.Array)
            {
                var radius = args.TryGetProperty("radius", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetSingle() : 0f;
                var items = worldElement.EnumerateArray().ToArray();
                var points = items.Length > 0 && items[0].ValueKind == JsonValueKind.Array
                    ? items.Select(p => p.EnumerateArray().Select(v => v.GetSingle()).ToArray()).ToArray()
                    : new[] { items.Select(v => v.GetSingle()).ToArray() };
                if (points.Length == 0 || points.Any(p => p.Length != 2))
                {
                    throw new InvalidOperationException("worldGrid must be [x,y] or [[x,y],...]");
                }

                for (var i = 0; i < points.Length; i++)
                {
                    var text = points.Length == 1 ? label : (label == null ? i.ToString() : $"{label}{i}");
                    this.overlay.AddGrid(new System.Numerics.Vector2(points[i][0], points[i][1]), radius, text, colour, duration);
                }

                return new { drawn = "worldGrid", count = points.Length, radius, durationMs = duration };
            }

            IntPtr address;
            string what;
            if (args.TryGetProperty("uiAddress", out var uiElement) && uiElement.ValueKind != JsonValueKind.Null)
            {
                address = ParseAddress(args, "uiAddress");
                what = "uiElement";
            }
            else
            {
                int[] grid = null;
                if (args.TryGetProperty("atlasGrid", out var gridElement) && gridElement.ValueKind == JsonValueKind.Array)
                {
                    grid = gridElement.EnumerateArray().Select(v => v.GetInt32()).ToArray();
                }

                var index = ParseInt(args, "atlasIndex", -1);
                if (index < 0 && (grid == null || grid.Length != 2))
                {
                    throw new InvalidOperationException("pass one of uiAddress, atlasIndex, atlasGrid, entityId or worldGrid");
                }

                var node = ResolveAtlasNode(index, grid);
                address = node.Address;
                what = "atlasNode";
                label ??= $"{node.Index} {node.DisplayName}";
            }

            this.overlay.Add(LiveOverlay.MarkerKind.UiElement, address, 0, label, colour, duration);
            return new { drawn = what, address = Hex(address), label, durationMs = duration };
        }

        private object WaitFor(JsonElement args)
        {
            var condition = ParseString(args, "condition", string.Empty).ToLowerInvariant();
            var timeout = Math.Clamp(ParseInt(args, "timeoutMs", 30000), 1000, 120000);
            object baseline = null;

            Func<object> predicate = condition switch
            {
                "areachange" => () =>
                {
                    var area = Core.States.InGameStateObject.CurrentAreaInstance;
                    var current = area.AreaHash;
                    if (baseline == null)
                    {
                        baseline = current;
                        return null;
                    }

                    return Equals(baseline, current)
                        ? null
                        : new
                        {
                            condition = "areaChange",
                            from = baseline,
                            to = current,
                            area = Core.States.InGameStateObject.CurrentWorldInstance.AreaDetails.Id,
                        };
                }
                ,
                "uivisible" => () =>
                {
                    var rootName = ParseString(args, "root", "gameUi");
                    var want = ParseBool(args, "visible", true);
                    var element = this.NamedRoot(rootName);
                    var visible = element != null && element.Address != IntPtr.Zero && element.IsVisible;
                    return visible == want
                        ? new { condition = "uiVisible", root = rootName, visible, address = Hex(element?.Address ?? IntPtr.Zero) }
                        : null;
                }
                ,
                "atlasready" => () =>
                {
                    var nodes = Core.States.InGameStateObject.GameUi.AtlasMaps;
                    return nodes != null && nodes.Count > 0
                        ? new { condition = "atlasReady", nodes = nodes.Count }
                        : (object)null;
                }
                ,
                "valuechanged" => () =>
                {
                    var address = ParseAddress(args, "address");
                    var type = ParseString(args, "type", "u32");
                    var current = ReadTyped(address, type);
                    if (baseline == null)
                    {
                        baseline = current;
                        return null;
                    }

                    return Equals(baseline, current)
                        ? null
                        : new { condition = "valueChanged", address = Hex(address), type, from = baseline, to = current };
                }
                ,
                _ => throw new InvalidOperationException(
                    $"unknown condition '{condition}' — use areaChange, uiVisible, atlasReady or valueChanged"),
            };

            var outcome = this.overlay.Wait(predicate, timeout);
            if (outcome.Error != null)
            {
                throw new InvalidOperationException(outcome.Error);
            }

            return new
            {
                fired = outcome.Fired,
                waitedMs = outcome.WaitedMs,
                framesChecked = outcome.FramesChecked,
                result = outcome.Payload,
                note = outcome.Fired ? null : "timed out before the condition held",
            };
        }

        private object Plugins()
        {
            var list = new List<object>();
            foreach (var container in PluginContainers())
            {
                var metadata = Member(container, "Metadata");
                list.Add(new
                {
                    name = Member(container, "Name")?.ToString(),
                    enabled = metadata == null ? (object)null : Member(metadata, "Enable"),
                    type = Member(container, "Plugin")?.GetType().FullName,
                });
            }

            return new { count = list.Count, plugins = list };
        }

        private object PluginState(JsonElement args)
        {
            var name = ParseString(args, "name", string.Empty);
            foreach (var container in PluginContainers())
            {
                if (!string.Equals(Member(container, "Name")?.ToString(), name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var plugin = Member(container, "Plugin")
                             ?? throw new InvalidOperationException($"plugin '{name}' has no instance");
                var depth = Math.Clamp(ParseInt(args, "depth", 4), 1, 8);
                var wanted = ParseString(args, "member", null);

                if (string.IsNullOrEmpty(wanted))
                {
                    return new
                    {
                        name,
                        type = plugin.GetType().FullName,
                        members = MemberNames(plugin.GetType()),
                        settings = Flatten(Member(plugin, "Settings"), depth),
                    };
                }

                // Member() already searches NonPublic, which is the point: a plugin's interesting state is
                // usually private, while the types it holds expose public fields that Flatten can walk.
                var value = Member(plugin, wanted);
                if (value == null && !HasMember(plugin.GetType(), wanted))
                {
                    throw new InvalidOperationException(
                        $"'{name}' has no member '{wanted}' — available: " +
                        string.Join(", ", MemberNames(plugin.GetType())));
                }

                return new
                {
                    name,
                    type = plugin.GetType().FullName,
                    member = wanted,
                    value = Flatten(value, depth),
                };
            }

            throw new InvalidOperationException($"no loaded plugin named '{name}' — call 'plugins' for the list");
        }

        private static object ReadTyped(IntPtr address, string type) => type.ToLowerInvariant() switch
        {
            "u8" => GameMemory.TryRead<byte>(address, out var u8) ? u8 : (object)null,
            "u16" => GameMemory.TryRead<ushort>(address, out var u16) ? u16 : (object)null,
            "i32" => GameMemory.TryRead<int>(address, out var i32) ? i32 : (object)null,
            "i64" => GameMemory.TryRead<long>(address, out var i64) ? i64 : (object)null,
            "f32" => GameMemory.TryRead<float>(address, out var f32) ? f32 : (object)null,
            "ptr" or "u64" => GameMemory.TryRead<ulong>(address, out var u64) ? u64 : (object)null,
            _ => GameMemory.TryRead<uint>(address, out var u32) ? u32 : (object)null,
        };
    }
}
