// <copyright file="LiveOverlay.cs" company="yokkenUA">
// Copyright (c) yokkenUA. All rights reserved.
// </copyright>

namespace McpBridge.Mcp
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Numerics;
    using System.Threading;
    using GameHelper;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.UiElement;
    using GameHelper.Utils;
    using ImGuiNET;

    /// <summary>
    ///     Things only an in-process bridge can do: draw on the game overlay and watch for game
    ///     events. Both are driven from the render thread by <see cref="Draw"/> and <see cref="Tick"/>.
    /// </summary>
    internal sealed class LiveOverlay
    {
        private readonly object sync = new();
        private readonly List<Marker> markers = new();
        private readonly List<Watcher> watchers = new();

        /// <summary>Kinds of thing a marker can point at.</summary>
        internal enum MarkerKind
        {
            /// <summary>A UI element, outlined by its own rect.</summary>
            UiElement,

            /// <summary>An entity in the world, projected to screen every frame.</summary>
            Entity,

            /// <summary>A point of the current area's grid, projected to screen every frame.</summary>
            WorldGrid,
        }

        /// <summary>Gets the number of markers currently drawn.</summary>
        public int MarkerCount
        {
            get
            {
                lock (this.sync)
                {
                    return this.markers.Count;
                }
            }
        }

        /// <summary>Gets the number of pending watchers.</summary>
        public int WatcherCount
        {
            get
            {
                lock (this.sync)
                {
                    return this.watchers.Count;
                }
            }
        }

        /// <summary>Adds a marker; it disappears on its own after <paramref name="durationMs"/>.</summary>
        public void Add(MarkerKind kind, IntPtr address, uint entityId, string label, Vector4 colour, int durationMs)
        {
            lock (this.sync)
            {
                this.markers.Add(new Marker
                {
                    Kind = kind,
                    Address = address,
                    EntityId = entityId,
                    Label = label,
                    Colour = colour,
                    ExpiresAt = Environment.TickCount64 + durationMs,
                });
            }
        }

        /// <summary>Adds a world-grid point marker (grid units of the current area).</summary>
        public void AddGrid(Vector2 grid, float radius, string label, Vector4 colour, int durationMs)
        {
            lock (this.sync)
            {
                this.markers.Add(new Marker
                {
                    Kind = MarkerKind.WorldGrid,
                    Grid = grid,
                    Radius = radius,
                    Label = label,
                    Colour = colour,
                    ExpiresAt = Environment.TickCount64 + durationMs,
                });
            }
        }

        /// <summary>Removes every marker.</summary>
        public int Clear()
        {
            lock (this.sync)
            {
                var count = this.markers.Count;
                this.markers.Clear();
                return count;
            }
        }

        /// <summary>
        ///     Blocks the calling (HTTP) thread until <paramref name="predicate"/> holds on the render
        ///     thread, or the timeout expires.
        /// </summary>
        public WaitOutcome Wait(Func<object> predicate, int timeoutMs)
        {
            var watcher = new Watcher { Predicate = predicate };
            lock (this.sync)
            {
                this.watchers.Add(watcher);
            }

            var fired = watcher.Done.Wait(timeoutMs);
            lock (this.sync)
            {
                this.watchers.Remove(watcher);
            }

            return new WaitOutcome
            {
                Fired = fired,
                Payload = watcher.Payload,
                Error = watcher.Error,
                WaitedMs = (int)(Environment.TickCount64 - watcher.StartedAt),
                FramesChecked = watcher.Checks,
            };
        }

        /// <summary>Evaluates pending watchers. Render thread, once per frame.</summary>
        public void Tick()
        {
            Watcher[] pending;
            lock (this.sync)
            {
                if (this.watchers.Count == 0)
                {
                    return;
                }

                pending = this.watchers.ToArray();
            }

            foreach (var watcher in pending)
            {
                if (watcher.Done.IsSet)
                {
                    continue;
                }

                watcher.Checks++;
                try
                {
                    var payload = watcher.Predicate();
                    if (payload != null)
                    {
                        watcher.Payload = payload;
                        watcher.Done.Set();
                    }
                }
                catch (Exception ex)
                {
                    watcher.Error = ex.Message;
                    watcher.Done.Set();
                }
            }
        }

        /// <summary>Draws the live markers. Render thread, once per frame.</summary>
        public void Draw()
        {
            Marker[] snapshot;
            lock (this.sync)
            {
                if (this.markers.Count == 0)
                {
                    return;
                }

                var now = Environment.TickCount64;
                this.markers.RemoveAll(m => m.ExpiresAt <= now);
                snapshot = this.markers.ToArray();
            }

            if (snapshot.Length == 0)
            {
                return;
            }

            var drawList = ImGui.GetBackgroundDrawList();
            foreach (var marker in snapshot)
            {
                try
                {
                    switch (marker.Kind)
                    {
                        case MarkerKind.UiElement:
                            DrawUiMarker(drawList, marker);
                            break;
                        case MarkerKind.Entity:
                            DrawEntityMarker(drawList, marker);
                            break;
                        case MarkerKind.WorldGrid:
                            DrawGridMarker(drawList, marker);
                            break;
                    }
                }
                catch (Exception)
                {
                    // A stale address is expected once the panel closes; drop the marker quietly.
                }
            }
        }

        private static void DrawUiMarker(ImDrawListPtr drawList, Marker marker)
        {
            var element = ToolCatalog.CreateElement(marker.Address);
            if (element == null || element.Address == IntPtr.Zero)
            {
                return;
            }

            var min = element.Position;
            var max = min + element.Size;
            var colour = ImGuiHelper.Color(marker.Colour);
            drawList.AddRect(min, max, colour, 0f, ImDrawFlags.None, 2f);
            if (!string.IsNullOrEmpty(marker.Label))
            {
                drawList.AddText(min + new Vector2(2f, -18f), colour, marker.Label);
            }
        }

        private static void DrawEntityMarker(ImDrawListPtr drawList, Marker marker)
        {
            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            var entity = area.AwakeEntities.Values.FirstOrDefault(e => e.Id == marker.EntityId);
            if (entity == null || !entity.TryGetComponent<Render>(out var render))
            {
                return;
            }

            var screen = Core.States.InGameStateObject.CurrentWorldInstance.WorldToScreen(render.WorldPosition);
            var colour = ImGuiHelper.Color(marker.Colour);
            drawList.AddCircle(screen, 18f, colour, 0, 2f);
            if (!string.IsNullOrEmpty(marker.Label))
            {
                drawList.AddText(screen + new Vector2(22f, -8f), colour, marker.Label);
            }
        }

        private static void DrawGridMarker(ImDrawListPtr drawList, Marker marker)
        {
            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            var world = Core.States.InGameStateObject.CurrentWorldInstance;
            var ratio = area.WorldToGridConvertor;
            float Height(Vector2 g)
            {
                var heights = area.GridHeightData;
                int x = (int)g.X, y = (int)g.Y;
                return y >= 0 && y < heights.Length && x >= 0 && x < heights[y].Length ? heights[y][x] : 0f;
            }

            Vector2 Project(Vector2 g) => world.WorldToScreen(g * ratio, Height(g));

            var colour = ImGuiHelper.Color(marker.Colour);
            var centre = Project(marker.Grid);
            if (marker.Radius > 0f)
            {
                // Ground circle of the given radius in grid units, so its shape shows the iso projection.
                const int segments = 24;
                Span<Vector2> points = stackalloc Vector2[segments];
                for (var i = 0; i < segments; i++)
                {
                    var a = MathF.PI * 2f * i / segments;
                    points[i] = Project(marker.Grid + new Vector2(MathF.Cos(a), MathF.Sin(a)) * marker.Radius);
                }

                drawList.AddPolyline(ref points[0], segments, colour, ImDrawFlags.Closed, 2f);
            }

            drawList.AddLine(centre - new Vector2(8f, 0f), centre + new Vector2(8f, 0f), colour, 2f);
            drawList.AddLine(centre - new Vector2(0f, 8f), centre + new Vector2(0f, 8f), colour, 2f);
            if (!string.IsNullOrEmpty(marker.Label))
            {
                drawList.AddText(centre + new Vector2(10f, -18f), colour, marker.Label);
            }
        }

        /// <summary>What a <see cref="Wait"/> ended up doing.</summary>
        internal sealed class WaitOutcome
        {
            public bool Fired { get; set; }

            public object Payload { get; set; }

            public string Error { get; set; }

            public int WaitedMs { get; set; }

            public int FramesChecked { get; set; }
        }

        private sealed class Marker
        {
            public MarkerKind Kind { get; set; }

            public IntPtr Address { get; set; }

            public uint EntityId { get; set; }

            public Vector2 Grid { get; set; }

            public float Radius { get; set; }

            public string Label { get; set; }

            public Vector4 Colour { get; set; }

            public long ExpiresAt { get; set; }
        }

        private sealed class Watcher
        {
            public Func<object> Predicate { get; set; }

            public ManualResetEventSlim Done { get; } = new(false);

            public object Payload { get; set; }

            public string Error { get; set; }

            public long StartedAt { get; } = Environment.TickCount64;

            public int Checks { get; set; }
        }
    }
}
