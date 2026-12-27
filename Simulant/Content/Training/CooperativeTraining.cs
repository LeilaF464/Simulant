// SPDX-License-Identifier: GPL-3.0-only
// Original eight-player cooperation drills for Simulant v0.6.1.0.
// Add to Content/Training alongside V0.1-V0.3. No existing files replaced.
using Simulant.Content.Training.EntityDefs;
using Simulant.Core;
using Simulant.Core.Entity;
using Simulant.Core.Environment;
using Simulant.Game.FFCS.Client.Game.UI;
using Simulant.Simulation;
using Simulant.Simulation.Checks;
using Simulant.Simulation.Geometry;
using Simulant.Simulation.Options;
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
    internal sealed class CooperativeTraining : SimPresetBase<SimScene>
    {
        public override int TerritoryId => StrikingDummy.ArenaTerritoryId;
        public override string Name => "八人协作训练 V0.4 / Cooperative Training";
        public override string Author => "Original training extension";
        public override DateTime LastUpdated => new DateTime(2026, 12, 27);
        public override PhaseData Phase => PhaseData.TerritoryDefaults;
        public override int Level => 100;
        public override string Description =>
            "原创协作练习：双四人分摊、八人分散、四组双人塔及双人搭档。" +
            "头标1至8每轮随机分配，假队员按分工行动，按实际站位结算。";

        public override List<SimOptionBase> Options { get; } = new List<SimOptionBase>
        {
            Role8Option(),
            Choice(nameof(Drill), "训练机制", 0,
                (0, "混合：四种机制随机顺序"), (1, "分摊"), (2, "分散"),
                (3, "踩塔"), (4, "双人搭档")),
            Choice(nameof(CastSeconds), "每轮时间", 10,
                (8, "8 秒"), (10, "10 秒"), (14, "14 秒")),
            Choice(nameof(Cycles), "练习组数", 1,
                (1, "1 组 / 4 轮"), (2, "2 组 / 8 轮")),
            Choice(nameof(PenaltyPercent), "失误扣血（当前血量）", 20,
                (10, "10%"), (20, "20%"), (30, "30%")),
            new CheckBoxOption(nameof(ShowGround), "显示地面预兆", true),
            new CheckBoxOption(nameof(ShowHints), "显示本人分工提示", true)
        };

        public int Drill { get; set; }
        public int CastSeconds { get; set; }
        public int Cycles { get; set; }
        public int PenaltyPercent { get; set; }
        public bool ShowGround { get; set; }
        public bool ShowHints { get; set; }

        private enum Pattern { Stack = 1, Spread, Tower, Partner }
        private static readonly Vector2 Center = new Vector2(100, 100);
        private const float RingRadius = 10;
        private const float StackRadius = 3.4f;
        private const float TowerRadius = 2.6f;
        private const float SpreadRadius = 3;
        private const float PartnerReach = 3;
        private const float OtherPartnerClearance = 4;
        private static readonly string[] CardinalNames = { "A", "B", "C", "D" };
        private static readonly string[] RingNames = { "A", "1", "B", "2", "C", "3", "D", "4" };
        private static readonly MarkerType[] HeadMarks =
        {
            MarkerType.Attack1, MarkerType.Attack2, MarkerType.Attack3, MarkerType.Attack4,
            MarkerType.Attack5, MarkerType.Attack6, MarkerType.Attack7, MarkerType.Attack8
        };
        private static readonly ActionDef TrainingAttack = new ActionDef(0x9420);
        private readonly object _omenOwner = new object();
        private bool _marked;
        private bool _visualFailure;
        private bool _markerFailure;
        private int _selfPassed;
        private int _teamPassed;

        public override WaymarkLayout Waymarks
        {
            get
            {
                var layout = WaymarkLayout.Center(100, 100);
                for (int i = 0; i < 8; i++)
                {
                    var offset = RingPoint(i) - Center;
                    layout.At(RingNames[i], offset.X, offset.Y);
                }
                return layout;
            }
        }

        protected override SimScene CreateScene(SimEntityManager entities) => new SimScene(_host, entities);
        protected override bool KeepPlayerPosition => true;

        private static Vector2 RingPoint(int i)
        {
            double angle = i * Math.PI / 4;
            return Center + new Vector2((float)Math.Sin(angle), -(float)Math.Cos(angle)) * RingRadius;
        }

        private static Vector2 Cardinal(int i) => RingPoint(i * 2);

        // assignment[slot] is the unique zero-based head-mark label.
        private int[] NewAssignment()
        {
            var a = Enumerable.Range(0, 8).ToArray();
            for (int i = a.Length - 1; i > 0; i--)
            {
                int j = Random.Next(i + 1);
                int tmp = a[i]; a[i] = a[j]; a[j] = tmp;
            }
            return a;
        }

        private List<Pattern> MakeDeck(int cycles)
        {
            var result = new List<Pattern>();
            for (int c = 0; c < cycles; c++)
            {
                var a = Drill >= 1 && Drill <= 4
                    ? Enumerable.Repeat((Pattern)Drill, 4).ToArray()
                    : new[] { Pattern.Stack, Pattern.Spread, Pattern.Tower, Pattern.Partner };
                if (Drill < 1 || Drill > 4)
                {
                    for (int i = a.Length - 1; i > 0; i--)
                    {
                        int j = Random.Next(i + 1);
                        var tmp = a[i]; a[i] = a[j]; a[j] = tmp;
                    }
                    if (result.Count > 0 && result[result.Count - 1] == a[0])
                    {
                        var tmp = a[0]; a[0] = a[1]; a[1] = tmp;
                    }
                }
                result.AddRange(a);
            }
            return result;
        }

        protected override void OnStart()
        {
            int seconds = CastSeconds == 8 || CastSeconds == 14 ? CastSeconds : 10;
            int cycles = Cycles == 2 ? 2 : 1;
            int penalty = PenaltyPercent == 10 || PenaltyPercent == 30 ? PenaltyPercent : 20;
            _selfPassed = _teamPassed = 0;
            _visualFailure = _markerFailure = false;

            PositionParty(slot => Center + (RingPoint(slot) - Center) * 0.4f, Center);
            var enemy = Scene.SpawnEnemy(Npcs.羊, Center, (float)Math.PI, targetable: true);
            var deck = MakeDeck(cycles);
            uint referenceHp = Math.Max(1u, Scene.Party[Self].Entity.MaxHp);
            // Per pad, fixed shared pool = 40% of starting reference max HP.
            ulong stackPool = Math.Max(4UL, (ulong)referenceHp * 40UL / 100UL);

            StartCombat(() => { }, () =>
            {
                BeginTimeline();
                Hint("八人协作训练开始。头顶攻击标记1至8每轮重新分配，按本轮规则行动。无需攻击训练敌人。");
                var timeline = new SimTimeline();
                for (int i = 0; i < deck.Count; i++)
                {
                    int round = i + 1;
                    Pattern pattern = deck[i];
                    var assignment = NewAssignment();
                    double start = 2 + i * (seconds + 4);
                    double lockAt = start + seconds - 1.0;
                    double resolve = start + seconds + 0.3;
                    // Spread locks at the explicit snapshot time. Other mechanics
                    // read actual locations at resolution, not at planned destinations.
                    PartySnapshot spreadSnapshot = null;

                    timeline.At(start, () =>
                    {
                        Hint($"[{round}/{deck.Count}] {PatternName(pattern)}：{RuleText(pattern)}");
                        if (ShowHints)
                            PersonalHint(pattern, assignment);
                        if (ShowGround && pattern != Pattern.Spread)
                            ShowPads(pattern, enemy.Pos3D.Z, seconds);
                        enemy.BeginCastUntargeted(TrainingAttack.Duration(seconds), heading: (float)Math.PI);

                        // NPCs arrive >= 1.5s before resolution; the real player is not moved.
                        MoveAll(slot => SimPosition.Ellipse(Destination(pattern, assignment[slot]), 0.12f),
                            (start + 2, lockAt - 0.5), resolve + 0.7, urgent: true);
                    }, "协作读条与分配");

                    // Stagger each native head mark, as the framework's MarkParty does.
                    for (int slot = 0; slot < 8; slot++)
                    {
                        int s = slot;
                        timeline.At(start + 0.25 + s * 0.08, () =>
                        {
                            try
                            {
                                _marked = true;
                                Scene.Mark(HeadMarks[assignment[s]], Scene.Party[s]);
                            }
                            catch (Exception ex)
                            {
                                _markerFailure = true;
                                _host.LogWarning("协作头标失败：" + ex.Message);
                                if (s == Self && !ShowHints)
                                    PersonalHint(pattern, assignment);
                            }
                        }, "写入协作头标");
                    }

                    if (pattern == Pattern.Spread)
                    {
                        timeline.At(lockAt, () =>
                        {
                            spreadSnapshot = Scene.Snapshot();
                            if (ShowGround)
                            {
                                foreach (var member in ActiveMembers(spreadSnapshot))
                                    ShowCircle(member.Position, enemy.Pos3D.Z, SpreadRadius, 1.3);
                            }
                            if (ShowHints)
                                Hint("分散位置已锁定。");
                        }, "分散位置锁定与实际圆形预兆");
                    }

                    timeline.At(start + seconds, ClearOmen, "预兆结束");
                    timeline.At(resolve, () =>
                    {
                        var snapshot = pattern == Pattern.Spread
                            ? spreadSnapshot ?? Scene.Snapshot() : Scene.Snapshot();
                        Evaluate(round, pattern, assignment, snapshot, enemy, stackPool, penalty);
                        ClearMarks();
                    }, "协作判定与扣血");
                }
                timeline.At(2 + deck.Count * (seconds + 4), () =>
                {
                    enemy.StopCasting();
                    ClearOmen();
                    ClearMarks();
                    Hint($"训练结束：本人通过 {_selfPassed}/{deck.Count}，全队通过 {_teamPassed}/{deck.Count}。可以重复上场。");
                    if (_visualFailure || _markerFailure)
                        Hint("本轮存在预兆或头标调用异常，请检查 ACT 运行日志。");
                    Complete();
                }, "协作训练结束");
                Play(timeline);
            });
        }

        private static Vector2 Destination(Pattern pattern, int label)
        {
            if (pattern == Pattern.Spread)
                return RingPoint(label);
            if (pattern == Pattern.Stack)
            {
                var pad = Cardinal(label < 4 ? 0 : 2);
                int k = label % 4;
                return pad + new Vector2(k % 2 == 0 ? -0.85f : 0.85f,
                    k < 2 ? -0.85f : 0.85f);
            }
            // Four groups. Partners stand on either side of their assigned pad.
            return Cardinal(label / 2) + new Vector2(label % 2 == 0 ? -0.8f : 0.8f, 0);
        }

        private static PartyMemberSnapshot[] ActiveMembers(PartySnapshot snapshot) =>
            snapshot.Members.Where(m => m.Actor.IsActive && m.Actor.Entity.Hp > 0).ToArray();

        private void Evaluate(int round, Pattern pattern, int[] assignment,
            PartySnapshot snapshot, SimActor enemy, ulong stackPool, int penalty)
        {
            var members = ActiveMembers(snapshot);
            var active = new HashSet<int>(members.Select(m => m.Slot));
            var offenders = new HashSet<int>(Enumerable.Range(0, 8).Where(s => !active.Contains(s)));
            var baseDamage = new ulong[8];
            var label = $"第{round}轮 {PatternName(pattern)}";

            if (pattern == Pattern.Stack || pattern == Pattern.Tower)
            {
                int groupSize = pattern == Pattern.Stack ? 4 : 2;
                int groups = 8 / groupSize;
                float radius = pattern == Pattern.Stack ? StackRadius : TowerRadius;
                var area = ActionArea.Circle(radius);
                for (int group = 0; group < groups; group++)
                {
                    int pad = pattern == Pattern.Stack ? group * 2 : group;
                    var expected = Enumerable.Range(0, 8).Where(s => assignment[s] / groupSize == group).ToArray();
                    var actual = members.Where(m => area.Contains(m.Position, Cardinal(pad), 0))
                        .Select(m => m.Slot).OrderBy(s => s).ToArray();
                    var wrong = expected.Except(actual).Concat(actual.Except(expected)).Distinct().ToArray();
                    if (wrong.Length > 0)
                    {
                        offenders.UnionWith(wrong);
                        Report(MechanicError.Fixed(label + " " + CardinalNames[pad], expected, actual,
                            $"要求{groupSize}人，实到{actual.Length}人。").WithAttribution(wrong));
                    }
                    if (pattern == Pattern.Stack && actual.Length > 0)
                    {
                        // Divide the fixed total exactly; remainder goes to first sorted slots.
                        ulong share = stackPool / (ulong)actual.Length;
                        ulong remainder = stackPool % (ulong)actual.Length;
                        for (int j = 0; j < actual.Length; j++)
                            baseDamage[actual[j]] += share + ((ulong)j < remainder ? 1UL : 0UL);
                    }
                }
            }
            else if (pattern == Pattern.Spread)
            {
                var pairs = new List<string>();
                var overlapSlots = new HashSet<int>();
                for (int i = 0; i < members.Length; i++)
                    for (int j = i + 1; j < members.Length; j++)
                    {
                        var a = members[i]; var b = members[j];
                        float distance = Vector2.Distance(a.Position, b.Position);
                        if (distance < 2 * SpreadRadius)
                        {
                            overlapSlots.Add(a.Slot); overlapSlots.Add(b.Slot);
                            pairs.Add($"{Roles[a.Slot]}/{Roles[b.Slot]} {distance:0.0}m");
                        }
                    }
                if (overlapSlots.Count > 0)
                {
                    offenders.UnionWith(overlapSlots);
                    Report(MechanicError.Rule(label, overlapSlots,
                        "锁定时圆形范围重叠，中心距须至少6米。" + string.Join("、", pairs))
                        .WithAttribution(overlapSlots));
                }
            }
            else // Partner: distance to assigned partner and separation from other pairs.
            {
                for (int group = 0; group < 4; group++)
                {
                    int[] slots = Enumerable.Range(0, 8).Where(s => assignment[s] / 2 == group).ToArray();
                    var pair = members.Where(m => slots.Contains(m.Slot)).ToArray();
                    if (pair.Length != 2 || Vector2.Distance(pair[0].Position, pair[1].Position) > PartnerReach)
                    {
                        offenders.UnionWith(slots);
                        string reason = pair.Length != 2 ? "搭档缺席。" :
                            $"搭档距离 {Vector2.Distance(pair[0].Position, pair[1].Position):0.0}m，要求不超过3米。";
                        Report(MechanicError.Rule(label + " " + CardinalNames[group], slots, reason)
                            .WithAttribution(slots));
                    }
                }
                var crowd = new HashSet<int>();
                for (int i = 0; i < members.Length; i++)
                    for (int j = i + 1; j < members.Length; j++)
                    {
                        var a = members[i]; var b = members[j];
                        if (assignment[a.Slot] / 2 != assignment[b.Slot] / 2 &&
                            Vector2.Distance(a.Position, b.Position) < OtherPartnerClearance)
                        {
                            crowd.Add(a.Slot); crowd.Add(b.Slot);
                        }
                    }
                if (crowd.Count > 0)
                {
                    offenders.UnionWith(crowd);
                    Report(MechanicError.Rule(label, crowd, "不同搭档之间距离不足4米。").WithAttribution(crowd));
                }
            }

            // Apply one penalty per offender per round; stack damage is independent.
            foreach (var m in members)
                if (offenders.Contains(m.Slot))
                    baseDamage[m.Slot] += Math.Max(1UL, (ulong)m.Actor.Entity.Hp * (ulong)penalty / 100UL);

            ResolveDamage(enemy, members, baseDamage);
            bool selfOk = active.Contains(Self) && !offenders.Contains(Self);
            bool teamOk = offenders.Count == 0;
            if (selfOk) _selfPassed++;
            if (teamOk) _teamPassed++;
            Hint($"{label}：本人{(selfOk ? "通过" : "失误")}；全队{(teamOk ? "通过" : "失误")}；失误队员 {offenders.Count} 人。");
        }

        private void ResolveDamage(SimActor enemy, PartyMemberSnapshot[] members, ulong[] amounts)
        {
            var packets = new List<(Character Target, List<ActionEffect> Effects)>();
            var damage = new List<(SimActor Actor, uint Amount)>();
            foreach (var member in members)
            {
                uint hp = member.Actor.Entity.Hp;
                uint amount = hp <= 1 ? 0u : (uint)Math.Min((ulong)hp - 1UL, amounts[member.Slot]);
                if (amount == 0) continue;
                var effects = new List<ActionEffect>(1);
                PlayerActionRules.AddDamage(effects, TrainingAttack.Id, weaponAttackType: 3, amount: amount);
                packets.Add((member.Actor.Entity, effects));
                damage.Add((member.Actor, amount));
            }
            Scene.EntityManager.ResolveActionResults(enemy.Entity, null,
                packets.Count == 0 ? null : packets[0].Target, TrainingAttack.Id, packets,
                animationLockOverride: 0, positionOverride: enemy.Pos3D, facingOverride: (float)Math.PI);
            foreach (var hit in damage)
                hit.Actor.TakeDamage(hit.Amount);
        }

        private void ShowPads(Pattern pattern, float z, double duration)
        {
            ClearOmen();
            if (pattern == Pattern.Stack)
            {
                ShowCircle(Cardinal(0), z, StackRadius, duration);
                ShowCircle(Cardinal(2), z, StackRadius, duration);
            }
            else
            {
                float radius = pattern == Pattern.Tower ? TowerRadius : PartnerReach;
                for (int i = 0; i < 4; i++)
                    ShowCircle(Cardinal(i), z, radius, duration);
            }
        }

        private void ShowCircle(Vector2 point, float z, float radius, double duration)
        {
            try
            {
                VfxManager.ShowOmen("general_1bf", new Vector3(point, z), 0,
                    new Vector3(radius, radius, 1), duration, _omenOwner);
            }
            catch (Exception ex)
            {
                _visualFailure = true;
                _host.LogWarning("协作预兆失败：" + ex.Message);
            }
        }

        private void ClearOmen()
        {
            try { VfxManager.Remove(_omenOwner); }
            catch (Exception ex)
            {
                _visualFailure = true;
                _host.LogWarning("协作预兆清理失败：" + ex.Message);
            }
        }

        private void ClearMarks()
        {
            if (!_marked) return;
            bool failed = false;
            foreach (var mark in HeadMarks)
            {
                try { Scene.ClearMark(mark); }
                catch (Exception ex)
                {
                    failed = _markerFailure = true;
                    _host.LogWarning("协作头标清理失败：" + ex.Message);
                }
            }
            _marked = failed;
        }

        protected override void OnStop()
        {
            ClearOmen();
            // Session cleans native party marks prior to OnStop, also on interruption.
            _marked = false;
            base.OnStop();
        }

        private static string PatternName(Pattern pattern)
        {
            switch (pattern)
            {
                case Pattern.Stack: return "双组分摊";
                case Pattern.Spread: return "八人分散";
                case Pattern.Tower: return "四座双人塔";
                default: return "双人搭档";
            }
        }

        private static string RuleText(Pattern pattern)
        {
            switch (pattern)
            {
                case Pattern.Stack: return "头标1-4去A、5-8去C，各4人均摊固定伤害池。";
                case Pattern.Spread: return "头标1-8依次去A/1/B/2/C/3/D/4。任意两人中心距至少6米；读条结束前1秒锁定。";
                case Pattern.Tower: return "头标1-2去A、3-4去B、5-6去C、7-8去D，每塔必须为指定两人。";
                default: return "头标1-2、3-4、5-6、7-8为搭档，推荐A/B/C/D。搭档距离不超过3米，不同组距离至少4米。";
            }
        }

        private void PersonalHint(Pattern pattern, int[] assignment)
        {
            int mark = assignment[Self];
            string dest = pattern == Pattern.Spread ? RingNames[mark] :
                pattern == Pattern.Stack ? (mark < 4 ? "A" : "C") : CardinalNames[mark / 2];
            string partner = "";
            if (pattern == Pattern.Partner || pattern == Pattern.Tower)
            {
                int mate = Array.IndexOf(assignment, mark ^ 1);
                partner = $"，搭档 {Roles[mate]}";
            }
            Hint($"本人头标 {mark + 1}，前往 {dest}{partner}。");
        }

        private void Hint(string message)
        {
            _host.LogSim(message);
            try { GameChat.SendEcho(message); }
            catch (Exception ex) { _host.LogWarning("Cooperative hint failed: " + ex.Message); }
        }
    }
}
