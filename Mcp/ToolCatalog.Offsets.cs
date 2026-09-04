// <copyright file="ToolCatalog.Offsets.cs" company="yokkenUA">
// Copyright (c) yokkenUA. All rights reserved.
// </copyright>

namespace McpBridge.Mcp
{
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Text.Json;

    /// <summary>
    ///     Patch-day tooling: drives GameHelper's own <c>OffsetHelperEngine</c> so a game update can be
    ///     triaged from here instead of by hand in the UI window.
    ///     <para>
    ///     Reached by reflection on purpose. The engine and its result types are <c>internal</c> to the
    ///     GameHelper assembly, so a plugin cannot bind to them at compile time; reflection also means this
    ///     tool degrades to a clear "your GameHelper has no OffsetHelper" message on an older build instead
    ///     of failing to load.
    ///     </para>
    /// </summary>
    internal sealed partial class ToolCatalog
    {
        private const string EngineTypeName = "GameHelper.Ui.OffsetHelperEngine, GameHelper";
        private const string HintsTypeName = "GameHelper.Ui.OffsetRecoveryHints, GameHelper";

        /// <summary>A sweep walks every registered struct over several live roots — far past the 5 s default.</summary>
        private const int OffsetSweepTimeoutMs = 60000;

        private void RegisterOffsets()
        {
            this.tools.Add(new ToolDefinition(
                "offsets_verify",
                "Patch-day check: runs GameHelper's own OffsetHelper sweep and reports which GameOffsets " +
                "structs still match the running client. Default output is one line per struct (verdict + " +
                "why). Pass 'name' for one struct in full: every field with its offset, read value and " +
                "status, plus any recovered offset candidates (configured -> candidate, shift), which is " +
                "what you patch GameOffsets with. 'degradedOnly' hides the structs that verified clean. " +
                "maxHealth/maxMana/maxEnergyShield (read off the character sheet) turn otherwise ambiguous " +
                "vitals into exact anchors. Needs to be in-game, in an area. " +
                "SCOPE: GameHelper's core offsets only -- a plugin's own private offsets are not in " +
                "GameOffsets and are not covered here; check those through 'plugin_state'.",
                Schema(new
                {
                    name = new
                    {
                        type = "string",
                        description = "Struct/component name from the summary, for the full field table.",
                    },
                    degradedOnly = new
                    {
                        type = "boolean",
                        description = "List only structs that did NOT verify clean (default false).",
                    },
                    maxHealth = new { type = "integer", description = "Character-sheet maximum life." },
                    maxMana = new { type = "integer", description = "Character-sheet maximum mana." },
                    maxEnergyShield = new { type = "integer", description = "Character-sheet maximum energy shield." },
                    depth = new
                    {
                        type = "integer",
                        description = "Flatten depth for a single named struct (default 5, max 8).",
                    },
                }),
                true,
                args => this.OffsetsVerify(args),
                OffsetSweepTimeoutMs));
        }

        private object OffsetsVerify(JsonElement args)
        {
            var engine = Type.GetType(EngineTypeName)
                         ?? throw new InvalidOperationException(
                             "this GameHelper build has no OffsetHelperEngine — update GameHelper (it arrived " +
                             "with the OffsetHelper window in the 2026-09 sync)");

            var run = engine.GetMethod(
                          "RunSweep",
                          BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                      ?? throw new InvalidOperationException(
                          "OffsetHelperEngine.RunSweep is gone — the engine's API changed, re-check this tool");

            var sweep = run.Invoke(null, new[] { BuildHints(args) })
                        ?? throw new InvalidOperationException("RunSweep returned nothing");

            if (!(Prop(sweep, "InGame") is true))
            {
                return new
                {
                    inGame = false,
                    note = "not in a loaded area — the sweep needs live instances to read; enter a zone and retry",
                };
            }

            var probes = (Prop(sweep, "Probes") as IEnumerable)?.Cast<object>().ToList() ?? new List<object>();
            var wanted = ParseString(args, "name", null);

            if (!string.IsNullOrEmpty(wanted))
            {
                var one = probes.FirstOrDefault(
                    p => string.Equals(Prop(p, "Name") as string, wanted, StringComparison.OrdinalIgnoreCase));
                if (one == null)
                {
                    throw new InvalidOperationException(
                        $"no struct '{wanted}' in this sweep — available: " +
                        string.Join(", ", probes.Select(p => Prop(p, "Name") as string).Where(n => n != null)));
                }

                return new
                {
                    inGame = true,
                    when = Prop(sweep, "WhenLocal")?.ToString(),
                    struct_ = wanted,
                    detail = Flatten(one, Math.Clamp(ParseInt(args, "depth", 5), 1, 8)),
                };
            }

            bool degradedOnly = ParseBool(args, "degradedOnly", false);
            var rows = new List<object>(probes.Count);
            foreach (var p in probes)
            {
                var verdict = Prop(p, "Verdict")?.ToString() ?? "?";
                if (degradedOnly && string.Equals(verdict, "Intact", StringComparison.Ordinal)) continue;

                var recoveries = (Prop(p, "Recoveries") as IEnumerable)?.Cast<object>().ToList();
                rows.Add(new
                {
                    name = Prop(p, "Name") as string,
                    verdict,
                    roots = Prop(p, "RootCount"),
                    unmapped = Prop(p, "Unmapped"),
                    sample = Prop(p, "SampleLabel") as string,
                    detail = Prop(p, "Detail") as string,

                    // Only the headline of each suggestion; the full list comes with 'name'.
                    recovery = recoveries == null || recoveries.Count == 0
                        ? null
                        : recoveries.Select(r => new
                        {
                            field = Prop(r, "FieldName") as string,
                            was = Prop(r, "ConfiguredOffset"),
                            now = Prop(r, "CandidateOffset"),
                            shift = Prop(r, "Shift"),
                            ambiguous = Prop(r, "IsAmbiguous"),
                        }).ToList(),
                });
            }

            return new
            {
                inGame = true,
                when = Prop(sweep, "WhenLocal")?.ToString(),
                summary = new
                {
                    intact = Prop(sweep, "Intact"),
                    degraded = Prop(sweep, "Degraded"),
                    unverifiable = Prop(sweep, "Unverifiable"),
                    noRoot = Prop(sweep, "NoRoot"),
                },
                hint = "pass name=<struct> for its field table and offset candidates",
                structs = rows,
            };
        }

        /// <summary>Player vitals the caller supplied, wrapped in the engine's hints object (null if none).</summary>
        private static object? BuildHints(JsonElement args)
        {
            int hp = ParseInt(args, "maxHealth", 0);
            int mp = ParseInt(args, "maxMana", 0);
            int es = ParseInt(args, "maxEnergyShield", 0);
            if (hp <= 0 && mp <= 0 && es <= 0) return null;

            var type = Type.GetType(HintsTypeName);
            if (type == null) return null;

            var hints = Activator.CreateInstance(type);
            SetProp(hints, "MaxHealth", hp);
            SetProp(hints, "MaxMana", mp);
            SetProp(hints, "MaxEnergyShield", es);
            return hints;
        }

        private static object? Prop(object target, string name) =>
            target?.GetType()
                .GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?.GetValue(target);

        private static void SetProp(object? target, string name, int value)
        {
            if (target == null || value <= 0) return;
            target.GetType()
                .GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?.SetValue(target, value);
        }
    }
}
