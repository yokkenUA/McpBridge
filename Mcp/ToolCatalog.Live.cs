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
                "(by address), an Atlas node (by index or grid), or an entity (by id). Fades on its own.",
                Schema(new
                {
                    uiAddress = new { type = "string", description = "UI element address to outline." },
                    atlasIndex = new { type = "integer", description = "Atlas node index to outline." },
                    atlasGrid = new { type = "array", items = new { type = "integer" }, description = "[x,y] Atlas grid position to outline." },
                    entityId = new { type = "integer", description = "Entity id to circle in the world." },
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
                "Read another plugin's live settings/state object (public members, primitives only). " +
                "Useful to check what a plugin already resolved instead of re-deriving it here.",
                Schema(
                    new { name = new { type = "string", description = "Plugin name as reported by 'plugins'." } },
                    "name"),
                true,
                args => this.PluginState(args)));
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
                    throw new InvalidOperationException("pass one of uiAddress, atlasIndex, atlasGrid or entityId");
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
                var settings = Member(plugin, "Settings");
                return new
                {
                    name,
                    type = plugin.GetType().FullName,
                    settings = Flatten(settings, 4),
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
