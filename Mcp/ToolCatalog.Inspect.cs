// <copyright file="ToolCatalog.Inspect.cs" company="yokkenUA">
// Copyright (c) yokkenUA. All rights reserved.
// </copyright>

namespace McpBridge.Mcp
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Numerics;
    using System.Reflection;
    using System.Text.Json;
    using System.Text.RegularExpressions;
    using GameHelper;
    using GameHelper.Plugin;
    using GameHelper.RemoteObjects.UiElement;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using McpBridge.Memory;

    /// <summary>
    ///     Phase 4: whole-tree UI inspection (text search, hit-test under the cursor, recursive dump),
    ///     reflective dump of GameHelper's own Core objects, and the current area's loaded-file list.
    ///     UI walks read raw memory through the bridge's own handle and run off the render thread, so
    ///     a 200k-node sweep never stalls the game; only root resolution and the mouse position hop
    ///     onto the render thread.
    /// </summary>
    internal sealed partial class ToolCatalog
    {
        private const int UiStringIdOffset = 0x128;
        private const int MaxUiChildren = 100_000;
        private const int UiTextOutputCap = 300;

        private static readonly Regex DumpSegment = new(
            @"^(?<name>[^\[\]]*)(?:\[(?<idx>[^\]]*)\])*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private void RegisterInspect()
        {
            var rootProps = new Dictionary<string, object>
            {
                ["root"] = new { type = "string", description = "Named root from 'ui_roots' (default 'gameUi')." },
                ["address"] = new { type = "string", description = "Start from this element address instead of a named root." },
                ["path"] = new { type = "array", items = new { type = "integer" }, description = "Child indices to follow from the root, e.g. [21,6,1]." },
            };

            this.tools.Add(new ToolDefinition(
                "ui_find_text",
                "Search the UI tree for elements whose displayed text (label) or string id contains a query " +
                "(case-insensitive). Breadth-first from a root; returns each hit's index path from that root, " +
                "address, visibility, absolute rect, id and text.",
                Schema(
                    Merge(rootProps, new Dictionary<string, object>
                    {
                        ["query"] = new { type = "string", description = "Substring to find in the label text or string id." },
                        ["visibleOnly"] = new { type = "boolean", description = "Skip hidden elements and their subtrees (default true)." },
                        ["maxResults"] = new { type = "integer", description = "Max hits (default 50, max 500)." },
                        ["maxNodes"] = new { type = "integer", description = "Node visit cap (default 200000, max 1000000)." },
                    }),
                    "query"),
                false,
                args => this.UiFindText(args),
                timeoutMs: 60000));

            this.tools.Add(new ToolDefinition(
                "ui_at",
                "Hit-test the UI: every visible element whose on-screen rect contains a point (default: the " +
                "current mouse position on the overlay), smallest first — i.e. 'what is under the cursor'.",
                Schema(Merge(rootProps, new Dictionary<string, object>
                {
                    ["x"] = new { type = "number", description = "Overlay X; give with y to test a point instead of the mouse." },
                    ["y"] = new { type = "number", description = "Overlay Y." },
                    ["maxResults"] = new { type = "integer", description = "Max hits (default 15, max 100)." },
                })),
                false,
                args => this.UiAt(args),
                timeoutMs: 60000));

            this.tools.Add(new ToolDefinition(
                "ui_tree",
                "Recursively dump a UI subtree: path, address, visibility, flags, child count, absolute rect, " +
                "string id and text for every node down to a depth, under a node budget.",
                Schema(Merge(rootProps, new Dictionary<string, object>
                {
                    ["depth"] = new { type = "integer", description = "Levels below the root to expand (default 2, max 12)." },
                    ["visibleOnly"] = new { type = "boolean", description = "Omit hidden children (counted in hiddenKids; default true)." },
                    ["maxNodes"] = new { type = "integer", description = "Node budget (default 500, max 5000)." },
                })),
                false,
                args => this.UiTree(args),
                timeoutMs: 60000));

            this.tools.Add(new ToolDefinition(
                "dump",
                "Reflectively dump any GameHelper Core object by member path, e.g. 'States.InGameStateObject', " +
                "'States.InGameStateObject.CurrentAreaInstance.Player', 'GameScale', " +
                "'States.InGameStateObject.CurrentAreaInstance.AwakeEntities[123]'. [n] = nth item, [key] = dictionary key.",
                Schema(new
                {
                    path = new { type = "string", description = "Member path from GameHelper.Core (default 'States.InGameStateObject')." },
                    depth = new { type = "integer", description = "Object levels to expand below the target (default 2, max 8)." },
                    maxItems = new { type = "integer", description = "Items shown per collection (default 50, max 2000)." },
                    includePrivate = new { type = "boolean", description = "Also dump non-public properties (default false)." },
                }),
                true,
                args => this.DumpCore(args),
                timeoutMs: 15000));

            this.tools.Add(new ToolDefinition(
                "loaded_files",
                "Game files loaded for the current area (GameHelper's CurrentAreaLoadedFiles), filtered by a " +
                "case-insensitive substring. Same source as PreloadAlert.",
                Schema(new
                {
                    contains = new { type = "string", description = "Substring filter (default: all)." },
                    maxResults = new { type = "integer", description = "Max paths returned (default 200, max 5000)." },
                }),
                false,
                args => LoadedFiles(args)));
        }

        private static Dictionary<string, object> Merge(Dictionary<string, object> a, Dictionary<string, object> b)
        {
            var merged = new Dictionary<string, object>(a);
            foreach (var kv in b)
            {
                merged[kv.Key] = kv.Value;
            }

            return merged;
        }

        // ---------------------------------------------------------------- UI walking

        /// <summary>Raw node read: the bridge's own handle, safe off the render thread.</summary>
        private static bool TryReadUiNode(IntPtr address, out UiElementBaseOffset data)
        {
            data = default;
            return address != IntPtr.Zero && GameMemory.TryRead(address, out data) &&
                   (data.Self == IntPtr.Zero || data.Self == address);
        }

        private static IntPtr[] UiChildren(in UiElementBaseOffset data)
        {
            var first = (long)data.ChildrensPtr.First;
            var bytes = (long)data.ChildrensPtr.Last - first;
            if (first == 0 || bytes <= 0 || bytes % 8 != 0 || bytes / 8 > MaxUiChildren)
            {
                return Array.Empty<IntPtr>();
            }

            var raw = GameMemory.ReadBytes((IntPtr)first, (int)bytes);
            if (raw == null)
            {
                return Array.Empty<IntPtr>();
            }

            var result = new IntPtr[raw.Length / 8];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = (IntPtr)BitConverter.ToInt64(raw, i * 8);
            }

            return result;
        }

        private static bool IsPrintable(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return false;
            }

            foreach (var c in s)
            {
                if (char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')
                {
                    return false;
                }
            }

            return true;
        }

        private static string UiStringId(IntPtr address)
        {
            var id = GameMemory.ReadStdWString(address + UiStringIdOffset);
            return IsPrintable(id) && id.Length <= 512 ? id : null;
        }

        private static string UiText(IntPtr address)
        {
            string text;
            try
            {
                // GH-maintained label reader (0x358, then 0x490). Read-only through GH's handle.
                text = UiElementBase.ReadLabelText(address);
            }
            catch
            {
                return null;
            }

            return IsPrintable(text) ? text : null;
        }

        private static Dictionary<string, object> UiNodeJson(IntPtr address, in UiElementBaseOffset data, IReadOnlyList<int> path, int childCount, string id, string text)
        {
            var node = new Dictionary<string, object>
            {
                ["path"] = "[" + string.Join("][", path) + "]",
                ["address"] = Hex(address),
                ["visible"] = UiElementBaseFuncs.IsVisibleChecker(data.Flags),
                ["flags"] = Hex(data.Flags),
                ["children"] = childCount,
            };

            if (PluginUiElementReflection.TryGetAbsoluteRect(address, out var pos, out var size))
            {
                node["rect"] = new[] { MathF.Round(pos.X), MathF.Round(pos.Y), MathF.Round(size.X), MathF.Round(size.Y) };
            }

            if (id != null)
            {
                node["id"] = id;
            }

            if (text != null)
            {
                node["text"] = text.Length > UiTextOutputCap ? text.Substring(0, UiTextOutputCap) + "…" : text;
            }

            return node;
        }

        /// <summary>
        ///     Resolves the walk start (named root / address + child path) on the render thread, where
        ///     GameHelper's UI objects live. Returns the element address and the path walked.
        /// </summary>
        private (IntPtr Address, List<int> Path) ResolveUiStart(JsonElement args)
        {
            IntPtr start;
            if (args.TryGetProperty("address", out var a) && a.ValueKind != JsonValueKind.Null)
            {
                start = ParseAddress(args, "address");
            }
            else
            {
                var rootName = ParseString(args, "root", "gameUi");
                start = this.dispatcher.Invoke(() => this.NamedRoot(rootName)?.Address ?? IntPtr.Zero, 5000);
            }

            if (start == IntPtr.Zero)
            {
                throw new InvalidOperationException("that root is not resolved right now (not in game, or the panel is closed?)");
            }

            var walked = new List<int>();
            if (args.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.Array)
            {
                foreach (var step in p.EnumerateArray())
                {
                    var index = step.GetInt32();
                    if (!TryReadUiNode(start, out var data))
                    {
                        throw new InvalidOperationException($"unreadable element {Hex(start)} at path [{string.Join(",", walked)}]");
                    }

                    var kids = UiChildren(data);
                    if (index < 0 || index >= kids.Length)
                    {
                        throw new InvalidOperationException(
                            $"child [{index}] does not exist at path [{string.Join(",", walked)}] (element has {kids.Length} children)");
                    }

                    start = kids[index];
                    walked.Add(index);
                }
            }

            return (start, walked);
        }

        /// <summary>Breadth-first walk with a seen-set; hidden subtrees are pruned when visibleOnly.</summary>
        private static IEnumerable<(IntPtr Address, UiElementBaseOffset Data, List<int> Path, IntPtr[] Kids)> WalkUi(
            IntPtr start, List<int> startPath, bool visibleOnly, int maxNodes)
        {
            var seen = new HashSet<IntPtr>();
            var queue = new Queue<(IntPtr, List<int>)>();
            queue.Enqueue((start, startPath));
            var visited = 0;
            var isRoot = true;

            while (queue.Count > 0 && visited < maxNodes)
            {
                var (address, path) = queue.Dequeue();
                if (!seen.Add(address) || !TryReadUiNode(address, out var data))
                {
                    continue;
                }

                // The start node is always visited so a closed panel still answers with its own record.
                if (visibleOnly && !isRoot && !UiElementBaseFuncs.IsVisibleChecker(data.Flags))
                {
                    continue;
                }

                isRoot = false;
                visited++;
                var kids = UiChildren(data);
                for (var i = 0; i < kids.Length; i++)
                {
                    if (kids[i] != IntPtr.Zero)
                    {
                        queue.Enqueue((kids[i], new List<int>(path) { i }));
                    }
                }

                yield return (address, data, path, kids);
            }
        }

        private object UiFindText(JsonElement args)
        {
            var query = ParseString(args, "query", null);
            if (string.IsNullOrEmpty(query))
            {
                throw new InvalidOperationException("'query' is required");
            }

            var visibleOnly = ParseBool(args, "visibleOnly", true);
            var maxResults = Math.Clamp(ParseInt(args, "maxResults", 50), 1, 500);
            var maxNodes = Math.Clamp(ParseInt(args, "maxNodes", 200000), 1, 1000000);
            var (start, startPath) = this.ResolveUiStart(args);

            var matches = new List<object>();
            var scanned = 0;
            foreach (var (address, data, path, kids) in WalkUi(start, startPath, visibleOnly, maxNodes))
            {
                scanned++;
                var text = UiText(address);
                var id = UiStringId(address);
                if ((text?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (id?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    matches.Add(UiNodeJson(address, data, path, kids.Length, id, text));
                    if (matches.Count >= maxResults)
                    {
                        break;
                    }
                }
            }

            return new { root = Hex(start), scanned, truncated = scanned >= maxNodes, matches };
        }

        private object UiAt(JsonElement args)
        {
            var maxResults = Math.Clamp(ParseInt(args, "maxResults", 15), 1, 100);
            Vector2 point;
            var hasX = args.TryGetProperty("x", out var xe) && xe.ValueKind == JsonValueKind.Number;
            var hasY = args.TryGetProperty("y", out var ye) && ye.ValueKind == JsonValueKind.Number;
            var source = "argument";
            if (hasX && hasY)
            {
                point = new Vector2(xe.GetSingle(), ye.GetSingle());
            }
            else
            {
                point = this.dispatcher.Invoke(() => ImGui.GetMousePos(), 5000);
                source = "mouse";
            }

            var (start, startPath) = this.ResolveUiStart(args);
            var hits = new List<(float Area, Dictionary<string, object> Json)>();
            foreach (var (address, data, path, kids) in WalkUi(start, startPath, true, 300000))
            {
                if (!PluginUiElementReflection.TryGetAbsoluteRect(address, out var pos, out var size))
                {
                    continue;
                }

                if (point.X >= pos.X && point.Y >= pos.Y && point.X <= pos.X + size.X && point.Y <= pos.Y + size.Y)
                {
                    hits.Add((size.X * size.Y, UiNodeJson(address, data, path, kids.Length, UiStringId(address), UiText(address))));
                }
            }

            return new
            {
                point = new[] { point.X, point.Y },
                source,
                totalHits = hits.Count,
                hits = hits.OrderBy(h => h.Area).Take(maxResults).Select(h => h.Json).ToList(),
            };
        }

        private object UiTree(JsonElement args)
        {
            var depth = Math.Clamp(ParseInt(args, "depth", 2), 0, 12);
            var visibleOnly = ParseBool(args, "visibleOnly", true);
            var budget = Math.Clamp(ParseInt(args, "maxNodes", 500), 1, 5000);
            var (start, startPath) = this.ResolveUiStart(args);
            var seen = new HashSet<IntPtr>();

            Dictionary<string, object> Build(IntPtr address, List<int> path, int level)
            {
                budget--;
                if (!TryReadUiNode(address, out var data))
                {
                    return new Dictionary<string, object> { ["path"] = "[" + string.Join("][", path) + "]", ["address"] = Hex(address), ["error"] = "unreadable" };
                }

                var kids = UiChildren(data);
                var node = UiNodeJson(address, data, path, kids.Length, UiStringId(address), UiText(address));
                if (!seen.Add(address))
                {
                    node["cycle"] = true;
                    return node;
                }

                if (level >= depth || kids.Length == 0)
                {
                    return node;
                }

                var children = new List<object>();
                var hidden = 0;
                for (var i = 0; i < kids.Length; i++)
                {
                    if (budget <= 0)
                    {
                        children.Add($"… truncated at maxNodes ({kids.Length - i} more children here)");
                        break;
                    }

                    if (visibleOnly && (!TryReadUiNode(kids[i], out var kd) || !UiElementBaseFuncs.IsVisibleChecker(kd.Flags)))
                    {
                        hidden++;
                        continue;
                    }

                    children.Add(Build(kids[i], new List<int>(path) { i }, level + 1));
                }

                node["kids"] = children;
                if (hidden > 0)
                {
                    node["hiddenKids"] = hidden;
                }

                return node;
            }

            return Build(start, startPath, 0);
        }

        // ---------------------------------------------------------------- loaded files

        private static object LoadedFiles(JsonElement args)
        {
            var contains = ParseString(args, "contains", string.Empty);
            var maxResults = Math.Clamp(ParseInt(args, "maxResults", 200), 1, 5000);
            var all = Core.CurrentAreaLoadedFiles.PathNames.ToArray();
            var filtered = all
                .Where(kv => string.IsNullOrEmpty(contains) || kv.Key.Contains(contains, StringComparison.OrdinalIgnoreCase))
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new
            {
                totalLoaded = all.Length,
                matched = filtered.Count,
                files = filtered.Take(maxResults).Select(kv => kv.Key).ToList(),
                note = all.Length == 0 ? "empty: GameHelper fills this list only after an area load (and only if the file-root offset resolves)" : null,
            };
        }

        // ---------------------------------------------------------------- Core object dump

        private object DumpCore(JsonElement args)
        {
            var path = ParseString(args, "path", "States.InGameStateObject");
            var depth = Math.Clamp(ParseInt(args, "depth", 2), 0, 8);
            var maxItems = Math.Clamp(ParseInt(args, "maxItems", 50), 1, 2000);
            var includePrivate = ParseBool(args, "includePrivate", false);

            var target = ResolveCorePath(path);
            var dumper = new CoreDumper(depth, maxItems, includePrivate);
            return new { path, value = dumper.Dump(target, 0) };
        }

        private static object ResolveCorePath(string path)
        {
            object current = null;
            var type = typeof(Core);
            var isStatic = true;
            var segments = (path ?? string.Empty).Split('.', StringSplitOptions.RemoveEmptyEntries);
            var first = true;

            foreach (var segment in segments)
            {
                var m = DumpSegment.Match(segment.Trim());
                if (!m.Success)
                {
                    throw new InvalidOperationException($"bad path segment '{segment}'");
                }

                var name = m.Groups["name"].Value;
                if (first && name.Equals("Core", StringComparison.OrdinalIgnoreCase))
                {
                    first = false;
                    if (m.Groups["idx"].Captures.Count > 0)
                    {
                        throw new InvalidOperationException("Core cannot be indexed");
                    }

                    continue;
                }

                first = false;
                if (name.Length > 0)
                {
                    if (!isStatic && current == null)
                    {
                        throw new InvalidOperationException($"'{name}': parent is null");
                    }

                    current = GetMemberValue(isStatic ? type : current.GetType(), isStatic ? null : current, name);
                    isStatic = false;
                }

                foreach (Capture idx in m.Groups["idx"].Captures)
                {
                    if (isStatic)
                    {
                        throw new InvalidOperationException("cannot index Core itself");
                    }

                    current = IndexInto(current, idx.Value.Trim());
                }
            }

            if (isStatic)
            {
                throw new InvalidOperationException("path names no member of Core");
            }

            return current;
        }

        private static object GetMemberValue(Type type, object instance, string name)
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly |
                        BindingFlags.IgnoreCase | (instance == null ? BindingFlags.Static : BindingFlags.Instance);
            for (var t = type; t != null; t = t.BaseType)
            {
                var prop = t.GetProperties(flags).FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                                                                      p.GetIndexParameters().Length == 0 && p.GetMethod != null);
                if (prop != null)
                {
                    return prop.GetValue(instance);
                }

                var field = t.GetFields(flags).FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (field != null)
                {
                    return field.GetValue(instance);
                }
            }

            throw new InvalidOperationException($"no member '{name}' on {type.Name}");
        }

        private static object IndexInto(object current, string key)
        {
            if (current == null)
            {
                throw new InvalidOperationException($"cannot index null with [{key}]");
            }

            if (current is IDictionary dict)
            {
                foreach (DictionaryEntry e in dict)
                {
                    if (string.Equals(KeyString(e.Key), key, StringComparison.OrdinalIgnoreCase))
                    {
                        return e.Value;
                    }
                }

                throw new InvalidOperationException($"key [{key}] not found ({dict.Count} entries)");
            }

            if (current is not IEnumerable seq || current is string)
            {
                throw new InvalidOperationException($"{current.GetType().Name} is not indexable");
            }

            var isInt = int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n);
            var i = 0;
            foreach (var item in seq)
            {
                // KeyValuePair<,> sequences (ConcurrentDictionary, IReadOnlyDictionary) match by key first.
                var t = item?.GetType();
                if (t != null && t.IsGenericType && t.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                {
                    var k = t.GetProperty("Key")!.GetValue(item);
                    if (string.Equals(KeyString(k), key, StringComparison.OrdinalIgnoreCase))
                    {
                        return t.GetProperty("Value")!.GetValue(item);
                    }
                }
                else if (isInt && i == n)
                {
                    return item;
                }

                i++;
            }

            throw new InvalidOperationException($"index/key [{key}] not found ({i} items)");
        }

        private static string KeyString(object key) => key switch
        {
            null => "null",
            IntPtr p => Hex(p),
            _ => Convert.ToString(key, CultureInfo.InvariantCulture),
        };

        /// <summary>Reflection → JSON-friendly tree with depth, item and cycle limits.</summary>
        private sealed class CoreDumper
        {
            private readonly int maxDepth;
            private readonly int maxItems;
            private readonly bool includePrivate;
            private readonly HashSet<object> stack = new(ReferenceEqualityComparer.Instance);

            public CoreDumper(int maxDepth, int maxItems, bool includePrivate)
            {
                this.maxDepth = maxDepth;
                this.maxItems = maxItems;
                this.includePrivate = includePrivate;
            }

            public object Dump(object value, int depth)
            {
                switch (value)
                {
                    case null: return null;
                    case string s: return s.Length > 4000 ? s.Substring(0, 4000) + "…" : s;
                    case IntPtr p: return Hex(p);
                    case UIntPtr up: return Hex((ulong)up);
                    case bool or char: return value;
                    case Enum e: return e.ToString();
                    case float f: return float.IsFinite(f) ? f : f.ToString(CultureInfo.InvariantCulture);
                    case double d: return double.IsFinite(d) ? d : d.ToString(CultureInfo.InvariantCulture);
                    case decimal or sbyte or byte or short or ushort or int or uint or long or ulong: return value;
                    case Vector2 v2: return new { x = v2.X, y = v2.Y };
                    case Vector3 v3: return new { x = v3.X, y = v3.Y, z = v3.Z };
                    case Vector4 v4: return new { x = v4.X, y = v4.Y, z = v4.Z, w = v4.W };
                    case DateTime dt: return dt.ToString("O", CultureInfo.InvariantCulture);
                    case TimeSpan ts: return ts.ToString("c", CultureInfo.InvariantCulture);
                    case Type t: return "type " + t.FullName;
                    case Delegate or MemberInfo or Assembly or Pointer: return "<" + value.GetType().Name + ">";
                }

                var type = value.GetType();
                if (depth >= this.maxDepth)
                {
                    return value is ICollection c ? $"<{ShortName(type)} count={c.Count}>" : $"<{ShortName(type)}>";
                }

                var isRef = !type.IsValueType;
                if (isRef && !this.stack.Add(value))
                {
                    return $"<cycle {ShortName(type)}>";
                }

                try
                {
                    if (value is IDictionary dict)
                    {
                        return this.DumpMap(dict.Cast<DictionaryEntry>().Select(e => (e.Key, e.Value)), depth);
                    }

                    if (IsKeyValueSequence(type) && value is IEnumerable kvs)
                    {
                        return this.DumpMap(
                            kvs.Cast<object>().Select(o =>
                            {
                                var t = o.GetType();
                                return (t.GetProperty("Key")!.GetValue(o), t.GetProperty("Value")!.GetValue(o));
                            }),
                            depth);
                    }

                    if (value is IEnumerable seq)
                    {
                        var list = new List<object>();
                        var total = 0;
                        foreach (var item in seq)
                        {
                            if (total < this.maxItems)
                            {
                                list.Add(this.Dump(item, depth + 1));
                            }

                            total++;
                            if (total > 100_000)
                            {
                                break;
                            }
                        }

                        if (total > this.maxItems)
                        {
                            list.Add($"… {total - this.maxItems} more (total {total})");
                        }

                        return list;
                    }

                    return this.DumpObject(value, type, depth);
                }
                finally
                {
                    if (isRef)
                    {
                        this.stack.Remove(value);
                    }
                }
            }

            private static bool IsKeyValueSequence(Type type) =>
                type.GetInterfaces().Concat(new[] { type }).Any(i =>
                    i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));

            private static string ShortName(Type t)
            {
                if (!t.IsGenericType)
                {
                    return t.Name;
                }

                var name = t.Name;
                var tick = name.IndexOf('`');
                if (tick > 0)
                {
                    name = name.Substring(0, tick);
                }

                return name + "<" + string.Join(",", t.GetGenericArguments().Select(ShortName)) + ">";
            }

            private object DumpMap(IEnumerable<(object Key, object Value)> entries, int depth)
            {
                var result = new Dictionary<string, object>();
                var total = 0;
                foreach (var (k, v) in entries)
                {
                    total++;
                    if (result.Count >= this.maxItems)
                    {
                        continue;
                    }

                    var key = KeyString(k);
                    var unique = key;
                    var dup = 1;
                    while (result.ContainsKey(unique))
                    {
                        unique = $"{key}#{++dup}";
                    }

                    result[unique] = this.Dump(v, depth + 1);
                }

                result["_count"] = total;
                return result;
            }

            private object DumpObject(object value, Type type, int depth)
            {
                var result = new Dictionary<string, object> { ["_type"] = ShortName(type) };
                var seenNames = new HashSet<string>(StringComparer.Ordinal) { "_type" };
                var flags = BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.Public |
                            (this.includePrivate ? BindingFlags.NonPublic : 0);

                for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                {
                    foreach (var prop in t.GetProperties(flags))
                    {
                        if (prop.GetIndexParameters().Length != 0 || prop.GetMethod == null || !seenNames.Add(prop.Name))
                        {
                            continue;
                        }

                        object v;
                        try
                        {
                            v = prop.GetValue(value);
                        }
                        catch (Exception ex)
                        {
                            var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                            result[prop.Name] = $"!{inner.GetType().Name}: {inner.Message}";
                            continue;
                        }

                        result[prop.Name] = this.Dump(v, depth + 1);
                    }

                    foreach (var field in t.GetFields(flags))
                    {
                        if (field.Name.Contains('<') || !seenNames.Add(field.Name))
                        {
                            continue;
                        }

                        try
                        {
                            result[field.Name] = this.Dump(field.GetValue(value), depth + 1);
                        }
                        catch (Exception ex)
                        {
                            result[field.Name] = $"!{ex.GetType().Name}: {ex.Message}";
                        }
                    }
                }

                return result;
            }
        }
    }
}
