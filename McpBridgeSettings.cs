// <copyright file="McpBridgeSettings.cs" company="yokkenUA">
// Copyright (c) yokkenUA. All rights reserved.
// </copyright>

namespace McpBridge
{
    using GameHelper.Plugin;

    /// <summary>
    ///     <see cref="McpBridgeCore"/> settings.
    /// </summary>
    public sealed class McpBridgeSettings : IPSettings
    {
        /// <summary>
        ///     Gets or sets the loopback port the MCP endpoint binds to.
        ///     3001 is taken by the standalone Research server, so the bridge defaults to 3002.
        /// </summary>
        public int Port { get; set; } = 3002;

        /// <summary>
        ///     Gets or sets a value indicating whether the endpoint starts as soon as the plugin is enabled.
        /// </summary>
        public bool AutoStart { get; set; } = true;

        /// <summary>
        ///     Gets or sets the per-frame budget (ms) for serving requests that need the game thread.
        /// </summary>
        public int FrameBudgetMs { get; set; } = 4;
    }
}
