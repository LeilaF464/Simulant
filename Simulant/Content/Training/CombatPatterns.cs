// SPDX-License-Identifier: GPL-3.0-only
// Original combat geometry training preset for Simulant v0.6.1.0.
// Add alongside FourZoneRelay.cs; does not replace existing presets.
using Simulant.Content.Training.EntityDefs;
using Simulant.Core;
using Simulant.Core.Entity;
using Simulant.Core.Environment;
using Simulant.Simulation;
using Simulant.Simulation.Checks;
using Simulant.Simulation.Geometry;
using Simulant.Simulation.Runtime;
using Simulant.Simulation.Runtime.PlayerActions;
using Simulant.Simulation.Timeline;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ActionEffect = Simulant.Game.FFCS.Client.Game.Character.ActionEffectHandler.Effect;

namespace Simulant.Content.Training
{
    // StrikingDummy registers territory 1083. Do not duplicate its attribute.
    internal sealed class CombatPatterns : SimPresetBase<SimScene>
    {
        public override int TerritoryId => StrikingDummy.ArenaTerritoryId;
        public override string Name => "战斗判定训练 V0.2 / Combat Patterns";
        public override string Author => "Original training extension";
        public override DateTime LastUpdated => new DateTime(2026, 12, 27);
        public override PhaseData Phase => PhaseData.TerritoryDefaults;
        public override int Level => 100;
        public override string Description =>
            "原创八人战斗练习：圆形、圆环、扇形、直线随机演出。" +
            "根据聊天提示和方位标点躲避；七名队友自动移动，命中扣血但不致死。暂不提供地面范围特效。";
        public override List<SimOptionBase> Options { get; } = new List<SimOptionBase>
        {
            Role8Option(),
            Choice(nameof(CastSeconds), "每次读条", 9,
                (6, "6 秒"), (9, "9 秒"), (12, "12 秒")),
            Choice(nameof(Cycles), "训练长度", 1,
                (1, "4 次攻击"), (2, "8 次攻击")),
            Choice(nameof(DamagePercent), "失误扣血（当前血量）", 20,
                (10, "10%"), (20, "20%"), (30, "30%"))
        };

        public int CastSeconds { get; set; }
        public int Cycles { get; set; }
        public int DamagePercent { get; set; }

        private static readonly Vector2 Center = new Vector2(100, 100);
        // Reuse the ordinary training actor and action already used by StrikingDummy.
        // The four original geometry rules are independent of the action sheet's area.
        private static readonly ActionDef TrainingAttack = new ActionDef(0x9420);
        private static readonly string[] Directions = { "C / 南", "B / 东", "A / 北", "D / 西" };
        private enum Pattern { Circle, Donut, Cone, Line }

        public override WaymarkLayout Waymarks => WaymarkLayout.Center(100, 100)
            .At("A", 0, -9).At("B", 9, 0).At("C", 0, 9).At("D", -9, 0);

        protected override SimScene CreateScene(SimEntityManager entities) =>
            new SimScene(_host, entities);

        protected override bool KeepPlayerPosition => true;

        protected override void OnStart()
        {
            int castSeconds = CastSeconds == 6 || CastSeconds == 12 ? CastSeconds : 9;
            int cycles = Cycles == 2 ? 2 : 1;
            int percent = DamagePercent == 10 || DamagePercent == 30 ? DamagePercent : 20;

            PositionParty(slot => Center + Polar(4.0f, slot * Math.PI / 4), Center);

            // Do not install automatic pursuit or an autoattack loop. Movement is scripted.
            var enemy = Scene.SpawnEnemy(Npcs.羊, Center, (float)Math.PI, targetable: true);
            var patterns = new List<Pattern>();
            for (int i = 0; i < cycles; i++)
            {
                var deck = new[] { Pattern.Circle, Pattern.Donut, Pattern.Cone, Pattern.Line };
                for (int j = deck.Length - 1; j > 0; j--)
                {
                    int k = Random.Next(j + 1);
                    var temp = deck[j]; deck[j] = deck[k]; deck[k] = temp;
                }
                // Prevent an identical attack on either side of a cycle boundary.
                if (patterns.Count > 0 && patterns[patterns.Count - 1] == deck[0])
                {
                    var temp = deck[0]; deck[0] = deck[1]; deck[1] = temp;
                }
                patterns.AddRange(deck);
            }

            var count = patterns.Count;
            int correct = 0;
            int selfHits = 0;
            int direction = Random.Next(4);
            StartCombat(() => { }, () =>
            {
                BeginTimeline();
                Hint("战斗判定训练开始。A北 B东 C南 D西；只练走位，无需攻击训练敌人。");
                var timeline = new SimTimeline();
                for (int i = 0; i < count; i++)
                {
                    int round = i + 1;
                    var pattern = patterns[i];
                    // Change facing each round, selected in advance for replay stability.
                    direction = (direction + 1 + Random.Next(3)) % 4;
                    int facing = direction;
                    float heading = (float)(facing * Math.PI / 2);
                    var area = Geometry(pattern);
                    var safe = SafePositions(pattern, area, heading);
                    double start = 2 + i * (castSeconds + 3);
                    double resolve = start + castSeconds + 0.3;

                    timeline.At(start, () =>
                    {
                        enemy.ActorSetPos(new Vector3(Center, enemy.Pos3D.Z), heading);
                        Hint($"[{round}/{count}] {castSeconds}秒读条：{Instruction(pattern, facing)}");
                        // Display only; one manual resolution below owns the damage.
                        enemy.BeginCastUntargeted(TrainingAttack.Duration(castSeconds), heading: heading);
                        MoveAll(slot => SimPosition.Ellipse(safe[slot], 0.15f),
                            (start + 2, resolve - 0.8), resolve + 0.6, urgent: true);
                    }, "训练读条与队友导航");

                    timeline.At(resolve, () =>
                    {
                        var snapshot = Scene.Snapshot();
                        var hits = snapshot.InArea(area, Center, heading)
                            .Where(m => m.Actor.IsActive && m.Actor.Entity.Hp > 0).ToArray();
                        ResolveHits(enemy, hits, percent, heading);

                        var hitSlots = hits.Select(m => m.Slot).ToArray();
                        bool selfPresent = snapshot.Members.Any(m => m.Slot == Self && m.Actor.Entity.Hp > 0);
                        if (hitSlots.Contains(Self))
                            selfHits++;
                        else if (selfPresent)
                            correct++;

                        if (hitSlots.Length > 0)
                        {
                            Report(MechanicError.Rule($"第{round}次 {PatternName(pattern)}",
                                hitSlots, "结算时位于危险区。").WithAttribution(hitSlots));
                        }
                        Hint($"[{round}/{count}] " +
                            (!selfPresent ? "本人未参与有效判定" :
                                hitSlots.Contains(Self) ? "本人受击" : "本人躲避成功") +
                            $"；全队受击 {hitSlots.Length} 人。");
                    }, "站位快照、受击和扣血");
                }
                timeline.At(2 + count * (castSeconds + 3), () =>
                {
                    enemy.StopCasting();
                    Hint($"训练结束：本人躲避成功 {correct}/{count}，本人受击 {selfHits} 次。可重复上场。");
                    Complete();
                }, "训练结束");
                Play(timeline);
            });
        }

        private void ResolveHits(SimActor enemy, IReadOnlyList<PartyMemberSnapshot> hits,
            int percent, float heading)
        {
            // The same local native action result + manual HP update path as StrikingDummy.
            // One packet, with at most eight targets; no live-server request is needed.
            var packets = new List<(Character Target, List<ActionEffect> Effects)>();
            var damage = new List<(SimActor Actor, uint Amount)>();
            foreach (var member in hits)
            {
                uint hp = member.Actor.Entity.Hp;
                if (hp <= 1)
                    continue;
                uint amount = Math.Min(hp - 1, Math.Max(1u, (uint)((ulong)hp * (uint)percent / 100)));
                var effects = new List<ActionEffect>(1);
                PlayerActionRules.AddDamage(effects, TrainingAttack.Id, weaponAttackType: 3, amount: amount);
                packets.Add((member.Actor.Entity, effects));
                damage.Add((member.Actor, amount));
            }
            // Also play an untargeted action result on a clean dodge (empty hit list).
            Scene.EntityManager.ResolveActionResults(enemy.Entity, null,
                packets.Count == 0 ? null : packets[0].Target, TrainingAttack.Id, packets,
                animationLockOverride: 0, positionOverride: enemy.Pos3D, facingOverride: heading);
            foreach (var hit in damage)
                hit.Actor.TakeDamage(hit.Amount);
        }

        private static ActionArea Geometry(Pattern pattern)
        {
            switch (pattern)
            {
                case Pattern.Circle: return ActionArea.Circle(6);
                case Pattern.Donut: return ActionArea.Donut(5.5f, 30);
                case Pattern.Cone: return ActionArea.Cone(18, 100);
                case Pattern.Line: return ActionArea.Rectangle(18, 6);
                default: throw new ArgumentOutOfRangeException(nameof(pattern));
            }
        }

        private static string PatternName(Pattern pattern)
        {
            switch (pattern)
            {
                case Pattern.Circle: return "圆形";
                case Pattern.Donut: return "圆环";
                case Pattern.Cone: return "扇形";
                case Pattern.Line: return "直线";
                default: throw new ArgumentOutOfRangeException(nameof(pattern));
            }
        }

        private static string Instruction(Pattern pattern, int direction)
        {
            switch (pattern)
            {
                case Pattern.Circle: return "圆形：离开中心6米，靠近任一字母标点。";
                case Pattern.Donut: return "圆环：进入中心5.5米内。";
                case Pattern.Cone: return $"扇形：敌人朝向 {Directions[direction]}，避开正面100度，优先去反方向。";
                case Pattern.Line: return $"直线：敌人朝向 {Directions[direction]}，避开前方6米宽的直线，向左右侧移动。";
                default: throw new ArgumentOutOfRangeException(nameof(pattern));
            }
        }

        private static Vector2 Polar(float radius, double angle) =>
            new Vector2((float)(radius * Math.Sin(angle)), (float)(radius * Math.Cos(angle)));

        private static Vector2[] SafePositions(Pattern pattern, ActionArea area, float heading)
        {
            // Eight separate, verified legal positions, including a margin for random arrival.
            var safe = new List<Vector2>(8);
            var radii = pattern == Pattern.Donut ? new[] { 3.6f } : new[] { 9.5f, 3.6f };
            foreach (var radius in radii)
            {
                for (int i = 0; i < 16; i++)
                {
                    var candidate = Center + Polar(radius, heading + i * Math.PI / 8);
                    if (area.IntersectsCircle(candidate, 0.8f, Center, heading) ||
                        safe.Any(p => Vector2.Distance(p, candidate) < 1.8f))
                        continue;
                    safe.Add(candidate);
                    if (safe.Count == 8)
                        return safe.ToArray();
                }
            }
            throw new InvalidOperationException("训练配置无法找到八个安全点。");
        }

        private void Hint(string message)
        {
            _host.LogSim(message);
            try { GameChat.SendEcho(message); }
            catch (Exception ex) { _host.LogWarning("Combat Patterns hint failed: " + ex.Message); }
        }
    }
}
