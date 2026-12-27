// SPDX-License-Identifier: GPL-3.0-only
// Original Four Zone Relay training preset for Simulant v0.6.1.0.
// Uses the existing generic training territory and simulation APIs.
using Simulant.Core;
using Simulant.Core.Environment;
using Simulant.Simulation;
using Simulant.Simulation.Checks;
using Simulant.Simulation.Geometry;
using Simulant.Simulation.Runtime;
using Simulant.Simulation.Timeline;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Simulant.Content.Training
{
    // No SimTerritory attribute: StrikingDummy already registers this territory.
    internal sealed class FourZoneRelay : SimPresetBase<SimScene>
    {
        public override int TerritoryId => StrikingDummy.ArenaTerritoryId;
        public override string Name => "四区接力训练 V0.1 / Four Zone Relay";
        public override string Author => "Original training extension";
        public override DateTime LastUpdated => new DateTime(2026, 12, 27);
        public override PhaseData Phase => PhaseData.TerritoryDefaults;
        public override int Level => 100;
        public override string Description =>
            "原创八人分区练习：随机分成四组，三轮换区；每次按聊天提示前往 A/B/C/D 标点。";
        public override List<SimOptionBase> Options { get; } = new List<SimOptionBase>
        {
            Role8Option(),
            Choice(nameof(RoundSeconds), "每轮时间", 10,
                (8, "8 秒"), (10, "10 秒"), (14, "14 秒"))
        };
        public int RoundSeconds { get; set; }

        private static readonly Vector2 Center = new Vector2(100, 100);
        private static readonly Vector2[] Offsets =
        {
            new Vector2(-7, -7), new Vector2(7, -7),
            new Vector2(7, 7), new Vector2(-7, 7)
        };
        private const string ZoneNames = "ABCD";
        private const float ZoneRadius = 2.5f;
        private const int RoundCount = 3;

        public override WaymarkLayout Waymarks => WaymarkLayout.Center(100, 100)
            .At("A", -7, -7).At("B", 7, -7)
            .At("C", 7, 7).At("D", -7, 7);

        protected override SimScene CreateScene(SimEntityManager entities) =>
            new SimScene(_host, entities);

        protected override bool KeepPlayerPosition => true;

        protected override void OnStart()
        {
            PositionParty(slot =>
            {
                var a = slot * Math.PI / 4;
                return Center + new Vector2((float)Math.Cos(a), (float)Math.Sin(a)) * 3;
            }, Center);

            // Fisher-Yates: each zone receives exactly two players.
            int[] shuffled = { 0, 1, 2, 3, 4, 5, 6, 7 };
            for (int i = shuffled.Length - 1; i > 0; i--)
            {
                int j = Random.Next(i + 1);
                int tmp = shuffled[i];
                shuffled[i] = shuffled[j];
                shuffled[j] = tmp;
            }

            int[] group = new int[8];
            for (int i = 0; i < shuffled.Length; i++)
                group[shuffled[i]] = i / 2;

            int direction = Random.Next(2) == 0 ? 1 : -1;
            int interval = Math.Max(8, RoundSeconds);

            StartCombat(() => { }, () =>
            {
                BeginTimeline();
                var timeline = new SimTimeline();
                for (int round = 0; round < RoundCount; round++)
                {
                    int r = round;
                    double start = r * interval;
                    double check = start + interval - 1;
                    timeline.At(start, () =>
                    {
                        int ZoneFor(int slot) => (group[slot] + r * direction + 8) % 4;
                        Hint($"Relay {r + 1}/{RoundCount}: go to {ZoneNames[ZoneFor(Self)]}.");
                        MoveAll(slot => SimPosition.Ellipse(Center + Offsets[ZoneFor(slot)], 0.6f),
                            (check - 2, check - 0.8), check + 0.5);
                    }, "Relay assignment");
                    timeline.At(check, () =>
                    {
                        int zone = (group[Self] + r * direction + 8) % 4;
                        Vector2 target = Center + Offsets[zone];
                        float distance = Vector2.Distance(Scene.Party[Self].Pos, target);
                        if (float.IsNaN(distance) || distance > ZoneRadius)
                        {
                            Report(MechanicError.Rule($"Relay {r + 1}", new[] { Self },
                                $"Expected zone {ZoneNames[zone]}, radius {ZoneRadius:0.0}, distance {distance:0.0}.")
                                .WithAttribution(new[] { Self }, "Wrong zone or late arrival."));
                        }
                        else
                        {
                            Hint($"Relay {r + 1}: correct.");
                        }
                    }, "Relay position check");
                }
                timeline.At(RoundCount * interval, Complete, "Relay complete");
                Play(timeline);
            });
        }

        private void Hint(string message)
        {
            _host.LogSim(message);
            try { GameChat.SendEcho(message); }
            catch (Exception ex) { _host.LogWarning("Relay hint failed: " + ex.Message); }
        }
    }
}
