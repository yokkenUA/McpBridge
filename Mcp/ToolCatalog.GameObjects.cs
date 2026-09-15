// <copyright file="ToolCatalog.GameObjects.cs" company="yokkenUA">
// Copyright (c) yokkenUA. All rights reserved.
// </copyright>

namespace McpBridge.Mcp
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Text.Json;
    using GameHelper;
    using GameHelper.Plugin;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameHelper.RemoteObjects.UiElement;
    using GameOffsets.Objects.UiElement;
    using McpBridge.Memory;

    /// <summary>
    ///     Phase 2 of the tool surface: entities, components and UI/Atlas objects read through
    ///     GameHelper's own parsed state instead of bridge-owned offsets.
    /// </summary>
    internal sealed partial class ToolCatalog
    {
        /// <summary>Heuristic: leaf UI elements keep their label in a wstring at this offset.</summary>
        // Leaf label wstring. 0.5.5: 0x4C0 -> 0x490 (-0x30: UiElementBase lost 0x18 and the derived text
        // element another 0x18). Verified by reading a recipe row's text child, which returns its real
        // label. A stale value here shows up as garbage half-characters in the tree dump.
        private const int UiElementTextOffset = 0x490;

        private static readonly FieldInfo ComponentAddressesField =
            typeof(Entity).GetField("componentAddresses", BindingFlags.NonPublic | BindingFlags.Instance);

        private void RegisterGameObjects()
        {
            this.tools.Add(new ToolDefinition(
                "entities",
                "List entities in the current area (GameHelper's parsed entity list): id, address, path, " +
                "type/subtype/state, grid position, distance from the player, life and rarity.",
                Schema(new
                {
                    pathFilter = new { type = "string", description = "Case-insensitive substring of the metadata path." },
                    includeSleeping = new { type = "boolean", description = "Include sleeping (out-of-bubble) entities (default false)." },
                    maxResults = new { type = "integer", description = "Cap on returned entities (default 50)." },
                }),
                true,
                args => this.Entities(args)));

            this.tools.Add(new ToolDefinition(
                "entity",
                "Full detail for one entity by id or address: metadata path, every component name→address, " +
                "life, render (world/grid/terrain), rarity + mod names, buffs and stat dictionaries.",
                Schema(new
                {
                    id = new { type = "integer", description = "Entity id (as reported by 'entities')." },
                    address = new { type = "string", description = "Entity address; use instead of id." },
                    withStats = new { type = "boolean", description = "Include the full stat dictionaries (hundreds of entries; default false)." },
                    statsFilter = new { type = "string", description = "Return only stats whose name contains this substring." },
                }),
                true,
                args => this.EntityDetail(args)));

            this.tools.Add(new ToolDefinition(
                "ui_roots",
                "Named UI roots GameHelper tracks (atlas, panels, map, chat …) with their addresses and " +
                "child counts — the starting points for 'ui_element'.",
                Schema(new { }),
                true,
                _ => this.UiRoots()));

            this.tools.Add(new ToolDefinition(
                "ui_element",
                "Walk the live UI tree: pick a named root (see 'ui_roots') or an address, follow a path of " +
                "child indices, and get position/size/visibility/flags plus a summary of the children.",
                Schema(new
                {
                    root = new { type = "string", description = "Named root from 'ui_roots' (default 'gameUi')." },
                    address = new { type = "string", description = "Start from this element address instead of a named root." },
                    path = new { type = "array", items = new { type = "integer" }, description = "Child indices to follow, e.g. [21,6,1]." },
                    withChildren = new { type = "boolean", description = "Include a per-child summary (default true)." },
                }),
                true,
                args => this.UiElement(args)));

            this.tools.Add(new ToolDefinition(
                "atlas_nodes",
                "Atlas map nodes from GameHelper's own reader: map id, display name, grid, biome, state, " +
                "content names, badges, effects and connections. Requires the Atlas (WORLD) panel to be open.",
                Schema(new
                {
                    filter = new { type = "string", description = "Case-insensitive substring of map id or display name." },
                    contentFilter = new { type = "string", description = "Case-insensitive substring of a content/badge/effect name." },
                    nearGrid = new { type = "array", items = new { type = "integer" }, description = "[x,y] to search around." },
                    radius = new { type = "integer", description = "Grid radius used with nearGrid (default 10)." },
                    maxResults = new { type = "integer", description = "Cap on returned nodes (default 50, max 500)." },
                    offset = new { type = "integer", description = "Skip this many matches — page through a filter that matches more than maxResults." },
                }),
                true,
                args => this.AtlasNodes(args)));

            this.tools.Add(new ToolDefinition(
                "atlas_node",
                "One Atlas node by index (as reported by 'atlas_nodes') or by grid position, with its raw " +
                "content tokens and badge ids alongside the resolved names.",
                Schema(new
                {
                    index = new { type = "integer", description = "Node index from 'atlas_nodes'." },
                    grid = new { type = "array", items = new { type = "integer" }, description = "[x,y] grid position; use instead of index." },
                }),
                true,
                args => this.AtlasNode(args)));
        }

        internal static UiElementBase CreateElement(IntPtr address)
        {
            if (address == IntPtr.Zero)
            {
                return null;
            }

            // UiElementBase's constructor is internal to GameHelper; plugins go through the
            // reflection helper the core exposes for exactly this.
            var parents = PluginUiElementReflection.CreateParents("mcp-bridge")
                          ?? throw new InvalidOperationException("could not build UiElementParents via reflection");
            return PluginUiElementReflection.CreateUiElement(address, parents) as UiElementBase;
        }

        private static object DescribeEntity(Entity entity, StdTuple3DFloat? playerGrid, bool detailed, bool withStats = false, string statsFilter = null)
        {
            var grid = TryGrid(entity, out var gx, out var gy, out var terrain);
            double? distance = null;
            if (grid && playerGrid.HasValue)
            {
                var dx = gx - playerGrid.Value.X;
                var dy = gy - playerGrid.Value.Y;
                distance = Math.Round(Math.Sqrt((dx * dx) + (dy * dy)), 1);
            }

            object life = null;
            if (entity.TryGetComponent<Life>(out var lifeComponent))
            {
                life = new
                {
                    alive = lifeComponent.IsAlive,
                    hp = lifeComponent.Health.Current,
                    hpMax = lifeComponent.Health.Total,
                    es = lifeComponent.EnergyShield.Current,
                    esMax = lifeComponent.EnergyShield.Total,
                };
            }

            string rarity = null;
            if (entity.TryGetComponent<ObjectMagicProperties>(out var omp))
            {
                rarity = omp.Rarity.ToString();
            }

            var summary = new Dictionary<string, object>
            {
                ["id"] = entity.Id,
                ["address"] = Hex(entity.Address),
                ["path"] = entity.Path,
                ["type"] = entity.EntityType.ToString(),
                ["subtype"] = entity.EntitySubtype.ToString(),
                ["state"] = entity.EntityState.ToString(),
                ["isValid"] = entity.IsValid,
                ["grid"] = grid ? new { x = gx, y = gy } : null,
                ["terrainHeight"] = grid ? terrain : (float?)null,
                ["distance"] = distance,
                ["life"] = life,
                ["rarity"] = rarity,
            };

            if (!detailed)
            {
                return summary;
            }

            summary["components"] = ComponentMap(entity)
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => Hex(kv.Value));

            if (entity.TryGetComponent<Render>(out var render))
            {
                summary["render"] = new
                {
                    world = new { x = render.WorldPosition.X, y = render.WorldPosition.Y, z = render.WorldPosition.Z },
                    grid = new { x = render.GridPosition.X, y = render.GridPosition.Y },
                    terrainHeight = render.TerrainHeight,
                    bounds = new { x = render.ModelBounds.X, y = render.ModelBounds.Y, z = render.ModelBounds.Z },
                };
            }

            if (entity.TryGetComponent<Positioned>(out var positioned))
            {
                summary["positioned"] = new { flags = positioned.Flags, isFriendly = positioned.IsFriendly };
            }

            if (entity.TryGetComponent<ObjectMagicProperties>(out var props))
            {
                summary["mods"] = new
                {
                    rarity = props.Rarity.ToString(),
                    names = props.ModNames.OrderBy(n => n, StringComparer.Ordinal).ToList(),
                    values = props.Mods.Select(m => new { name = m.name, value0 = m.values.value0, value1 = m.values.value1 }).ToList(),
                };
            }

            if (entity.TryGetComponent<Buffs>(out var buffs))
            {
                summary["buffs"] = buffs.StatusEffects.Keys.OrderBy(n => n, StringComparer.Ordinal).ToList();
            }

            if (entity.TryGetComponent<Stats>(out var stats))
            {
                // The player's stat dictionaries run to several hundred entries each — far too much
                // to dump on every call, so they are summarised unless explicitly requested.
                if (!string.IsNullOrEmpty(statsFilter))
                {
                    summary["stats"] = new
                    {
                        filter = statsFilter,
                        fromItems = FilterStats(stats.StatsChangedByItems, statsFilter),
                        fromBuffsAndActions = FilterStats(stats.StatsChangedByBuffAndActions, statsFilter),
                    };
                }
                else if (withStats)
                {
                    summary["stats"] = new
                    {
                        fromItems = stats.StatsChangedByItems.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
                        fromBuffsAndActions = stats.StatsChangedByBuffAndActions.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
                    };
                }
                else
                {
                    summary["stats"] = new
                    {
                        note = "pass withStats:true for the full dictionaries, or statsFilter to narrow them",
                        fromItemsCount = stats.StatsChangedByItems.Count,
                        fromBuffsAndActionsCount = stats.StatsChangedByBuffAndActions.Count,
                    };
                }
            }

            return summary;
        }

        private static Dictionary<string, int> FilterStats<TKey>(Dictionary<TKey, int> source, string filter)
        {
            return source
                .Select(kv => new KeyValuePair<string, int>(kv.Key.ToString(), kv.Value))
                .Where(kv => kv.Key.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(kv => kv.Key, kv => kv.Value);
        }

        private static IEnumerable<KeyValuePair<string, IntPtr>> ComponentMap(Entity entity)
        {
            // Entity exposes the component map only to GameHelper itself; the bridge is a plugin,
            // so it reads the same dictionary reflectively rather than duplicating the lookup.
            if (ComponentAddressesField?.GetValue(entity) is ConcurrentDictionary<string, IntPtr> map)
            {
                return map.ToArray();
            }

            return Array.Empty<KeyValuePair<string, IntPtr>>();
        }

        private static bool TryGrid(Entity entity, out float x, out float y, out float terrain)
        {
            x = 0;
            y = 0;
            terrain = 0;
            if (!entity.TryGetComponent<Render>(out var render))
            {
                return false;
            }

            x = render.GridPosition.X;
            y = render.GridPosition.Y;
            terrain = render.TerrainHeight;
            return true;
        }

        private static object DescribeUiElement(UiElementBase element, bool withChildren)
        {
            var text = GameMemory.ReadStdWString(element.Address + UiElementTextOffset);
            var payload = new Dictionary<string, object>
            {
                ["address"] = Hex(element.Address),
                ["position"] = new { x = element.Position.X, y = element.Position.Y },
                ["size"] = new { x = element.Size.X, y = element.Size.Y },
                ["scale"] = element.Scale,
                ["isVisible"] = element.IsVisible,
                ["flags"] = ReadUiFlags(element),
                ["childCount"] = element.TotalChildrens,

                // Heuristic offset (leaf label), not a GameHelper-maintained field: may be null.
                ["text"] = string.IsNullOrEmpty(text) ? null : text,
            };

            if (!withChildren)
            {
                return payload;
            }

            var children = new List<object>();
            for (var i = 0; i < element.TotalChildrens; i++)
            {
                var child = element[i];
                if (child == null)
                {
                    children.Add(new { index = i, address = (string)null });
                    continue;
                }

                var childText = GameMemory.ReadStdWString(child.Address + UiElementTextOffset);
                children.Add(new
                {
                    index = i,
                    address = Hex(child.Address),
                    isVisible = child.IsVisible,

                    // Raw Flags per child. Plugins identify panels by walking a chain of flag
                    // "fingerprints" (with the 0x800 visible bit masked off), so a tree dump without
                    // them cannot say WHERE such a walk breaks. It also survives the game backgrounding
                    // itself: IsVisible goes false everywhere then, while the fingerprints stay readable.
                    flags = ReadUiFlags(child),
                    childCount = child.TotalChildrens,
                    size = new { x = child.Size.X, y = child.Size.Y },
                    text = string.IsNullOrEmpty(childText) ? null : childText,
                });
            }

            payload["children"] = children;
            return payload;
        }

        private static string ReadUiFlags(UiElementBase element)
        {
            return GameMemory.TryRead<UiElementBaseOffset>(element.Address, out var data)
                ? Hex(data.Flags)
                : null;
        }

        private static object DescribeAtlasNode(AtlasMapNode node, bool detailed)
        {
            var payload = new Dictionary<string, object>
            {
                ["index"] = node.Index,
                ["address"] = Hex(node.Address),
                ["mapId"] = node.MapId,
                ["displayName"] = node.DisplayName,
                ["grid"] = new { x = node.GridPosition.X, y = node.GridPosition.Y },
                ["biomeId"] = node.BiomeId,
                ["state"] = node.State.ToString(),
                ["contentNames"] = node.ContentNames.ToList(),
                ["badges"] = node.Badges.Select(b => new { id = b.Id, name = b.Name, description = b.Description }).ToList(),
                ["effects"] = node.Effects.Select(e => new { id = e.Id, description = e.Description }).ToList(),
                ["connections"] = node.ConnectedGridPositions.Select(g => new { x = g.X, y = g.Y }).ToList(),
            };

            if (detailed)
            {
                payload["contentTokens"] = node.ContentTokens.Select(t => Hex(t)).ToList();
                payload["badgeContentIds"] = node.BadgeContentIds.ToList();
                payload["badgeAddresses"] = node.BadgeAddresses.Select(Hex).ToList();
                payload["contentDisplayNames"] = node.GetContentDisplayNames().ToList();
            }

            return payload;
        }

        /// <summary>Resolves a named UI root (shared by ui_element and the live watchers).</summary>
        internal UiElementBase NamedRoot(string rootName)
        {
            var ui = Core.States.InGameStateObject.GameUi;
            return rootName.ToLowerInvariant() switch
            {
                "gameui" => CreateElement(ui.Address),
                "atlas" => ui.Atlas,
                "atlasskillspanel" => ui.AtlasSkillsPanel,
                "worldmappanel" => ui.WorldMapPanel,
                "largemap" => ui.LargeMap,
                "minimap" => ui.MiniMap,
                "leftpanel" => ui.LeftPanel,
                "rightpanel" => ui.RightPanel,
                "currencyexchangepanel" => ui.CurrencyExchangePanel,
                "templeconsole" => ui.TempleConsole,
                "chatparent" => ui.ChatParent,
                "act1" => ui.Act1,
                "act2" => ui.Act2,
                "act3" => ui.Act3,
                "act4" => ui.Act4,
                "interlude" => ui.Interlude,
                _ => throw new InvalidOperationException($"unknown root '{rootName}' — call ui_roots for the list"),
            };
        }

        /// <summary>Finds one Atlas node by index or grid (shared by atlas_node and highlight).</summary>
        internal static AtlasMapNode ResolveAtlasNode(int index, int[] grid)
        {
            var nodes = Core.States.InGameStateObject.GameUi.AtlasMaps;
            if (nodes == null || nodes.Count == 0)
            {
                throw new InvalidOperationException(
                    "GameHelper has no Atlas nodes cached — open the Atlas (WORLD) panel and retry");
            }

            if (grid != null && grid.Length == 2)
            {
                return nodes.FirstOrDefault(n => n.GridPosition.X == grid[0] && n.GridPosition.Y == grid[1])
                       ?? throw new InvalidOperationException($"no node at grid {grid[0]},{grid[1]}");
            }

            return nodes.FirstOrDefault(n => n.Index == index)
                   ?? throw new InvalidOperationException($"no node with index {index}");
        }

        private object Entities(JsonElement args)
        {
            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            if (area.Address == IntPtr.Zero)
            {
                throw new InvalidOperationException("no area is loaded");
            }

            var pathFilter = ParseString(args, "pathFilter", null);
            var includeSleeping = ParseBool(args, "includeSleeping", false);
            var maxResults = Math.Clamp(ParseInt(args, "maxResults", 50), 1, 500);

            StdTuple3DFloat? playerGrid = null;
            if (area.Player != null && area.Player.TryGetComponent<Render>(out var playerRender))
            {
                playerGrid = new StdTuple3DFloat(playerRender.GridPosition.X, playerRender.GridPosition.Y, 0);
            }

            var source = area.AwakeEntities.Values.AsEnumerable();
            if (includeSleeping)
            {
                source = source.Concat(area.SleepingEntities.Values);
            }

            var candidates = source.ToList();
            var matched = candidates
                .Where(e => string.IsNullOrEmpty(pathFilter) ||
                            (e.Path?.Contains(pathFilter, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();

            var described = matched
                .Select(e => DescribeEntity(e, playerGrid, false))
                .OrderBy(o => ((IDictionary<string, object>)o)["distance"] as double? ?? double.MaxValue)
                .Take(maxResults)
                .ToList();

            return new
            {
                area = new { id = Core.States.InGameStateObject.CurrentWorldInstance.AreaDetails.Id, hash = area.AreaHash },
                counts = new
                {
                    awake = area.AwakeEntities.Count,
                    sleeping = area.SleepingEntities.Count,
                    matched = matched.Count,
                    returned = described.Count,
                },
                entities = described,
            };
        }

        private object EntityDetail(JsonElement args)
        {
            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            if (area.Address == IntPtr.Zero)
            {
                throw new InvalidOperationException("no area is loaded");
            }

            Entity found = null;
            if (args.TryGetProperty("address", out var addressElement) && addressElement.ValueKind != JsonValueKind.Null)
            {
                var address = ParseAddress(args, "address");
                found = area.AwakeEntities.Values.Concat(area.SleepingEntities.Values)
                    .FirstOrDefault(e => e.Address == address);
                if (found == null)
                {
                    throw new InvalidOperationException($"no entity at {Hex(address)} in the current area");
                }
            }
            else
            {
                var id = (uint)ParseInt(args, "id", -1);
                found = area.AwakeEntities.Values.Concat(area.SleepingEntities.Values)
                    .FirstOrDefault(e => e.Id == id);
                if (found == null)
                {
                    throw new InvalidOperationException($"no entity with id {id} in the current area");
                }
            }

            StdTuple3DFloat? playerGrid = null;
            if (area.Player != null && area.Player.TryGetComponent<Render>(out var playerRender))
            {
                playerGrid = new StdTuple3DFloat(playerRender.GridPosition.X, playerRender.GridPosition.Y, 0);
            }

            return DescribeEntity(
                found,
                playerGrid,
                true,
                ParseBool(args, "withStats", false),
                ParseString(args, "statsFilter", null));
        }

        private object UiRoots()
        {
            var ui = Core.States.InGameStateObject.GameUi;
            var roots = new Dictionary<string, UiElementBase>
            {
                ["gameUi"] = CreateElement(ui.Address),
                ["atlas"] = ui.Atlas,
                ["atlasSkillsPanel"] = ui.AtlasSkillsPanel,
                ["worldMapPanel"] = ui.WorldMapPanel,
                ["largeMap"] = ui.LargeMap,
                ["miniMap"] = ui.MiniMap,
                ["leftPanel"] = ui.LeftPanel,
                ["rightPanel"] = ui.RightPanel,
                ["currencyExchangePanel"] = ui.CurrencyExchangePanel,
                ["templeConsole"] = ui.TempleConsole,
                ["chatParent"] = ui.ChatParent,
                ["act1"] = ui.Act1,
                ["act2"] = ui.Act2,
                ["act3"] = ui.Act3,
                ["act4"] = ui.Act4,
                ["interlude"] = ui.Interlude,
            };

            return new
            {
                roots = roots
                    .Where(kv => kv.Value != null)
                    .Select(kv => new
                    {
                        name = kv.Key,
                        address = Hex(kv.Value.Address),
                        isVisible = kv.Value.Address == IntPtr.Zero ? (bool?)null : kv.Value.IsVisible,
                        childCount = kv.Value.Address == IntPtr.Zero ? 0 : kv.Value.TotalChildrens,
                    })
                    .ToList(),
            };
        }

        private object UiElement(JsonElement args)
        {
            var withChildren = ParseBool(args, "withChildren", true);
            UiElementBase element;

            if (args.TryGetProperty("address", out var addressElement) && addressElement.ValueKind != JsonValueKind.Null)
            {
                element = CreateElement(ParseAddress(args, "address"))
                          ?? throw new InvalidOperationException("could not build a UiElement at that address");
            }
            else
            {
                element = this.NamedRoot(ParseString(args, "root", "gameUi"));
            }

            if (element == null || element.Address == IntPtr.Zero)
            {
                throw new InvalidOperationException("that root is not resolved right now (is the panel open?)");
            }

            var walked = new List<int>();
            if (args.TryGetProperty("path", out var pathElement) && pathElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var step in pathElement.EnumerateArray())
                {
                    var index = step.GetInt32();
                    var child = element[index]
                                ?? throw new InvalidOperationException(
                                    $"child [{index}] does not exist at path [{string.Join(",", walked)}] " +
                                    $"(element has {element.TotalChildrens} children)");
                    element = child;
                    walked.Add(index);
                }
            }

            var payload = (Dictionary<string, object>)DescribeUiElement(element, withChildren);
            payload["path"] = walked;
            return payload;
        }

        private object AtlasNodes(JsonElement args)
        {
            var nodes = Core.States.InGameStateObject.GameUi.AtlasMaps;
            if (nodes == null || nodes.Count == 0)
            {
                throw new InvalidOperationException(
                    "GameHelper has no Atlas nodes cached — open the Atlas (WORLD) panel and retry");
            }

            var filter = ParseString(args, "filter", null);
            var contentFilter = ParseString(args, "contentFilter", null);
            var maxResults = Math.Clamp(ParseInt(args, "maxResults", 50), 1, 500);

            int? nearX = null;
            int? nearY = null;
            if (args.TryGetProperty("nearGrid", out var near) && near.ValueKind == JsonValueKind.Array)
            {
                var coords = near.EnumerateArray().Select(v => v.GetInt32()).ToArray();
                if (coords.Length == 2)
                {
                    nearX = coords[0];
                    nearY = coords[1];
                }
            }

            var radius = Math.Max(1, ParseInt(args, "radius", 10));

            var matched = nodes.Where(n =>
            {
                if (!string.IsNullOrEmpty(filter) &&
                    !(n.MapId?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) &&
                    !(n.DisplayName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    return false;
                }

                if (!string.IsNullOrEmpty(contentFilter))
                {
                    var hit = n.ContentNames.Any(c => c.Contains(contentFilter, StringComparison.OrdinalIgnoreCase)) ||
                              n.Badges.Any(b => b.Name.Contains(contentFilter, StringComparison.OrdinalIgnoreCase)) ||
                              n.Effects.Any(e => e.Description.Contains(contentFilter, StringComparison.OrdinalIgnoreCase));
                    if (!hit)
                    {
                        return false;
                    }
                }

                if (nearX.HasValue && nearY.HasValue)
                {
                    var dx = n.GridPosition.X - nearX.Value;
                    var dy = n.GridPosition.Y - nearY.Value;
                    if ((dx * dx) + (dy * dy) > radius * radius)
                    {
                        return false;
                    }
                }

                return true;
            }).ToList();

            var offset = Math.Max(0, ParseInt(args, "offset", 0));
            var page = matched.Skip(offset).Take(maxResults).ToList();

            return new
            {
                total = nodes.Count,
                matched = matched.Count,
                offset,
                returned = page.Count,
                hasMore = offset + page.Count < matched.Count,
                nodes = page.Select(n => DescribeAtlasNode(n, false)).ToList(),
            };
        }

        private object AtlasNode(JsonElement args)
        {
            int[] grid = null;
            if (args.TryGetProperty("grid", out var gridElement) && gridElement.ValueKind == JsonValueKind.Array)
            {
                grid = gridElement.EnumerateArray().Select(v => v.GetInt32()).ToArray();
                if (grid.Length != 2)
                {
                    throw new InvalidOperationException("'grid' must be [x,y]");
                }
            }

            return DescribeAtlasNode(ResolveAtlasNode(ParseInt(args, "index", -1), grid), true);
        }

        /// <summary>Minimal float triple so the helpers do not depend on GameOffsets types.</summary>
        private readonly struct StdTuple3DFloat
        {
            public StdTuple3DFloat(float x, float y, float z)
            {
                this.X = x;
                this.Y = y;
                this.Z = z;
            }

            public float X { get; }

            public float Y { get; }

            public float Z { get; }
        }
    }
}
