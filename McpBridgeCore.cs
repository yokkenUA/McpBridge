// <copyright file="McpBridgeCore.cs" company="yokkenUA">
// Copyright (c) yokkenUA. All rights reserved.
// </copyright>

namespace McpBridge
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using GameHelper.Plugin;
    using ImGuiNET;
    using McpBridge.Mcp;
    using McpBridge.Memory;
    using Newtonsoft.Json;

    /// <summary>
    ///     Exposes a read-only MCP endpoint backed by the running GameHelper, so tooling can query
    ///     live game state without maintaining a second copy of the game offsets.
    /// </summary>
    public sealed class McpBridgeCore : PCore<McpBridgeSettings>
    {
        private const int LogCapacity = 50;

        private readonly List<string> log = new();
        private readonly FrameDispatcher dispatcher = new();
        private readonly LiveOverlay overlay = new();
        private McpHttpServer server;
        private ToolCatalog catalog;

        private string SettingPathname => Path.Join(this.DllDirectory, "config", "settings.txt");

        /// <inheritdoc/>
        public override void OnEnable(bool isGameOpened)
        {
            var path = this.SettingPathname;
            if (File.Exists(path))
            {
                var content = File.ReadAllText(path);
                var loaded = JsonConvert.DeserializeObject<McpBridgeSettings>(content);
                if (loaded != null)
                {
                    this.Settings = loaded;
                }
            }

            this.catalog = new ToolCatalog(this.dispatcher, this.overlay);
            this.server = new McpHttpServer(this.catalog, this.Log);

            if (this.Settings.AutoStart)
            {
                this.server.Start(this.Settings.Port);
            }
        }

        /// <inheritdoc/>
        public override void OnDisable()
        {
            this.server?.Stop();
            this.server = null;
            this.dispatcher.CancelAll();
            this.overlay.Clear();
            GameMemory.Reset();
            this.Log("stopped");
        }

        /// <inheritdoc/>
        public override void SaveSettings()
        {
            var dir = Path.GetDirectoryName(this.SettingPathname);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(this.SettingPathname, JsonConvert.SerializeObject(this.Settings, Formatting.Indented));
        }

        /// <inheritdoc/>
        public override void DrawUI()
        {
            // Serve requests that need consistent access to GameHelper's parsed state.
            this.dispatcher.Pump(Math.Clamp(this.Settings.FrameBudgetMs, 1, 50));

            // Live extras: evaluate pending wait_for conditions, then draw any markers.
            this.overlay.Tick();
            this.overlay.Draw();
        }

        /// <inheritdoc/>
        public override void DrawSettings()
        {
            var running = this.server?.Running == true;
            ImGui.TextWrapped(this.PluginText.T(
                "mcpbridge.blurb",
                "Read-only MCP endpoint over loopback. Tools reuse GameHelper's own offsets, " +
                "so they keep working across game patches as long as GameHelper does."));
            ImGui.Separator();

            if (running)
            {
                ImGui.TextColored(new System.Numerics.Vector4(0.4f, 0.9f, 0.4f, 1f), $"listening on http://127.0.0.1:{this.server.Port}/");
                ImGui.SameLine();
                if (ImGui.Button(this.PluginText.Label("mcpbridge.stop", "Stop", "mcpbridge-stop")))
                {
                    this.server.Stop();
                }
            }
            else
            {
                ImGui.TextColored(new System.Numerics.Vector4(0.9f, 0.5f, 0.4f, 1f), "stopped");
                ImGui.SameLine();
                if (ImGui.Button(this.PluginText.Label("mcpbridge.start", "Start", "mcpbridge-start")))
                {
                    this.server?.Start(this.Settings.Port);
                }
            }

            var port = this.Settings.Port;
            if (ImGui.InputInt(this.PluginText.Label("mcpbridge.port", "Port", "mcpbridge-port"), ref port))
            {
                this.Settings.Port = Math.Clamp(port, 1024, 65535);
            }

            var autoStart = this.Settings.AutoStart;
            if (ImGui.Checkbox(this.PluginText.Label("mcpbridge.autostart", "Start automatically", "mcpbridge-autostart"), ref autoStart))
            {
                this.Settings.AutoStart = autoStart;
            }

            var budget = this.Settings.FrameBudgetMs;
            if (ImGui.SliderInt(this.PluginText.Label("mcpbridge.budget", "Frame budget (ms)", "mcpbridge-budget"), ref budget, 1, 20))
            {
                this.Settings.FrameBudgetMs = budget;
            }

            if (!string.IsNullOrEmpty(this.server?.LastError))
            {
                ImGui.TextColored(new System.Numerics.Vector4(0.9f, 0.4f, 0.4f, 1f), $"last error: {this.server.LastError}");
            }

            ImGui.Separator();
            ImGui.Text($"attached: {GameMemory.Attached}   pid: {GameMemory.Pid}   calls served: {this.server?.RequestsServed ?? 0}");
            ImGui.Text($"markers drawn: {this.overlay.MarkerCount}   pending waits: {this.overlay.WatcherCount}");
            if (this.overlay.MarkerCount > 0 && ImGui.Button(this.PluginText.Label("mcpbridge.clearmarkers", "Clear markers", "mcpbridge-clear")))
            {
                this.overlay.Clear();
            }

            if (ImGui.CollapsingHeader(this.PluginText.Title("mcpbridge.log", "Log", "mcpbridge-log")))
            {
                lock (this.log)
                {
                    for (var i = this.log.Count - 1; i >= 0; i--)
                    {
                        ImGui.TextUnformatted(this.log[i]);
                    }
                }
            }
        }

        private void Log(string message)
        {
            lock (this.log)
            {
                this.log.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
                if (this.log.Count > LogCapacity)
                {
                    this.log.RemoveAt(0);
                }
            }
        }
    }
}
