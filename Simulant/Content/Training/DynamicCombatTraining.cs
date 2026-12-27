// SPDX-License-Identifier: GPL-3.0-only
// Original dynamic combat drills for Simulant v0.6.1.0.
// Independent V0.5 preset; no existing encounter or preset is replaced.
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
    internal sealed class DynamicCombatTraining : SimPresetBase<SimScene>
    {
        public override int TerritoryId => StrikingDummy.ArenaTerritoryId;
        public override string Name => "动态战斗训练 V0.5 / Dynamic Combat";
        public override string Author => "Original training extension";
        public override DateTime LastUpdated => new DateTime(2026, 12, 27);
        public override PhaseData Phase => PhaseData.TerritoryDefaults;
        public override int Level => 100;
        public override string Description =>
            "原创八人机制：动态距离连线、原生径向击退、双敌重叠攻击、两波换位与连线组合。" +
            "独立模拟伤害，不对未命中攻击的角色额外扣血；连线距离及击退落点失败会受训练惩罚。";
        public override List<SimOptionBase> Options { get; } = new List<SimOptionBase>
        {
            Role8Option(),
            Choice(nameof(Drill), "训练机制", 0,
                (0, "混合：四种机制随机"), (1, "距离连线"), (2, "径向击退"),
                (3, "双敌重叠圆"), (4, "双敌换位＋连线")),
            Choice(nameof(CastSeconds), "每次读条", 10,
                (8, "8 秒"), (10, "10 秒"), (14, "14 秒")),
            Choice(nameof(Cycles), "练习组数", 1,
                (1, "1组 / 4轮"), (2, "2组 / 8轮")),
            Choice(nameof(DamagePercent), "每次受击或失败扣血（当前血量）", 15,
                (10, "10%"), (15, "15%"), (25, "25%")),
            new CheckBoxOption(nameof(ShowGround), "显示地面预兆", true),
            new CheckBoxOption(nameof(ShowHints), "显示详细走位提示", true)
        };
        public int Drill { get; set; }
        public int CastSeconds { get; set; }
        public int Cycles { get; set; }
        public int DamagePercent { get; set; }
        public bool ShowGround { get; set; }
        public bool ShowHints { get; set; }

        private enum Pattern { Tether = 1, Knockback, DoubleCircle, Combined }
        private static readonly Vector2 Center = new Vector2(100,100);
        private const float RingRadius = 10;
        private const float TetherMinimum = 12;
        private const float BlastRadius = 6;
        private const float EnemyOffset = 5;
        private const float KnockDistance = 6;
        private const float KnockDuration = 0.65f;
        private const float KnockStartLimit = 8;
        private const float LandingInner = 8;
        private const float LandingOuter = 12;
        private const float Margin = 0.7f;
        // Generic link visuals previously recognized by the engine. These do not encode
        // a specific encounter; distance checking is entirely our own.
        private const uint NearLink = 1;
        private const uint FarLink = 2;
        private static readonly ActionDef TrainingAttack = new ActionDef(0x9420);
        private static readonly string[] RingNames = { "A", "1", "B", "2", "C", "3", "D", "4" };
        private static readonly MarkerType[] HeadMarks =
        {
            MarkerType.Attack1, MarkerType.Attack2, MarkerType.Attack3, MarkerType.Attack4,
            MarkerType.Attack5, MarkerType.Attack6, MarkerType.Attack7, MarkerType.Attack8
        };
        private readonly object _omenOwner = new object();
        private readonly List<SimTether> _lines = new List<SimTether>();
        private bool _marked, _visualFailure;
        private int _personalPassed, _teamPassed, _checks;

        public override WaymarkLayout Waymarks
        {
            get
            {
                var layout = WaymarkLayout.Center(100,100);
                for (int i = 0; i < 8; i++)
                {
                    var p = RingPoint(i * Math.PI / 4, RingRadius) - Center;
                    layout.At(RingNames[i], p.X, p.Y);
                }
                return layout;
            }
        }
        protected override SimScene CreateScene(SimEntityManager entities) => new SimScene(_host, entities);
        protected override bool KeepPlayerPosition => true;

        private static Vector2 RingPoint(double angle, float radius) =>
            Center + new Vector2((float)Math.Sin(angle), -(float)Math.Cos(angle)) * radius;

        private int[] Assignment()
        {
            var a = Enumerable.Range(0,8).ToArray();
            for (int i = 7; i > 0; i--)
            {
                int j = Random.Next(i + 1);
                int tmp = a[i]; a[i] = a[j]; a[j] = tmp;
            }
            return a;
        }

        private List<Pattern> MakeDeck(int cycles)
        {
            var all = new List<Pattern>();
            for (int c = 0; c < cycles; c++)
            {
                var a = Drill >= 1 && Drill <= 4
                    ? Enumerable.Repeat((Pattern)Drill,4).ToArray()
                    : new[] { Pattern.Tether, Pattern.Knockback, Pattern.DoubleCircle, Pattern.Combined };
                if (Drill < 1 || Drill > 4)
                {
                    for (int i = a.Length-1; i > 0; i--)
                    {
                        int j = Random.Next(i+1);
                        var tmp=a[i]; a[i]=a[j]; a[j]=tmp;
                    }
                    if (all.Count > 0 && all[all.Count-1] == a[0])
                    {
                        var tmp=a[0]; a[0]=a[1]; a[1]=tmp;
                    }
                }
                all.AddRange(a);
            }
            return all;
        }

        // In double-circle mode the centers are opposite at radius 5.
        // Rotation uses four axes. Matched pairs occupy opposite safe ring points.
        private static Vector2[] EnemyCenters(int axis)
        {
            double angle = axis * Math.PI / 4;
            return new[] { RingPoint(angle,EnemyOffset), RingPoint(angle+Math.PI,EnemyOffset) };
        }

        private static Vector2[] SafePairPoints(Vector2[] hazards)
        {
            var result = new List<Vector2>(8);
            foreach (int i in new[] { 0, 2, 4, 6, 1, 3, 5, 7 })
            {
                double angle = i * Math.PI / 8;
                var a = RingPoint(angle,RingRadius);
                var b = RingPoint(angle+Math.PI,RingRadius);
                if (hazards.Any(h => Vector2.Distance(h,a) <= BlastRadius+Margin ||
                                     Vector2.Distance(h,b) <= BlastRadius+Margin))
                    continue;
                result.Add(a); result.Add(b);
                if (result.Count == 8) return result.ToArray();
            }
            throw new InvalidOperationException("找不到四组安全连线站位。");
        }

        private static PartyMemberSnapshot[] Active(PartySnapshot snapshot) =>
            snapshot.Members.Where(m => m.Actor.IsActive && m.Actor.Entity.Hp > 0).ToArray();

        protected override void OnStart()
        {
            int seconds = CastSeconds == 8 || CastSeconds == 14 ? CastSeconds : 10;
            int cycles = Cycles == 2 ? 2 : 1;
            int percent = DamagePercent == 10 || DamagePercent == 25 ? DamagePercent : 15;
            _personalPassed = _teamPassed = _checks = 0;
            _visualFailure = false;
            PositionParty(s => RingPoint(s*Math.PI/4,4), Center);
            var deck = MakeDeck(cycles);
            var main = Scene.SpawnEnemy(Npcs.羊, Center, (float)Math.PI, targetable: true);
            SimActor left = null, right = null;
            if (deck.Any(p => p == Pattern.DoubleCircle || p == Pattern.Combined))
            {
                left = Scene.SpawnEnemy(Npcs.羊, Center + new Vector2(-12,0), 0, targetable: true);
                right = Scene.SpawnEnemy(Npcs.羊, Center + new Vector2(12,0), 0, targetable: true);
            }

            StartCombat(() => { }, () =>
            {
                BeginTimeline();
                Hint("动态战斗训练开始。无需攻击敌人；按本轮提示处理。组合轮有两次判定。");
                var timeline = new SimTimeline();
                double cursor = 2;
                for (int i = 0; i < deck.Count; i++)
                {
                    int round = i + 1;
                    Pattern pattern = deck[i];
                    var assignment = Assignment();
                    double start = cursor;
                    int axis = Random.Next(4);
                    switch (pattern)
                    {
                        case Pattern.Tether:
                            ScheduleWave(timeline, round, 1, start, seconds, percent, main, null, null,
                                assignment, Array.Empty<Vector2>(), true, true, true);
                            cursor += seconds + 4;
                            break;
                        case Pattern.Knockback:
                            ScheduleKnockback(timeline, round, start, seconds, percent, main);
                            cursor += seconds + 4;
                            break;
                        case Pattern.DoubleCircle:
                            ScheduleWave(timeline, round, 1, start, seconds, percent, main, left, right,
                                assignment, EnemyCenters(axis), false, true, true);
                            cursor += seconds + 4;
                            break;
                        case Pattern.Combined:
                            ScheduleWave(timeline, round, 1, start, seconds, percent, main, left, right,
                                assignment, EnemyCenters(axis), true, true, false);
                            ScheduleWave(timeline, round, 2, start+seconds+4, seconds, percent, main, left, right,
                                assignment, EnemyCenters((axis+2)%4), true, false, true);
                            cursor += 2*(seconds+4);
                            break;
                    }
                }
                timeline.At(cursor, () =>
                {
                    ClearOmen();
                    ClearLines();
                    ClearMarks();
                    main.StopCasting();
                    if (left != null) left.StopCasting();
                    if (right != null) right.StopCasting();
                    Hint($"训练结束：本人通过 {_personalPassed}/{_checks} 次判定；全队通过 {_teamPassed}/{_checks} 次。");
                    if (_visualFailure) Hint("本轮存在显示接口异常，请检查 ACT 日志。");
                    Complete();
                }, "动态训练结束");
                Play(timeline);
            });
        }

        private void ScheduleWave(SimTimeline timeline, int round, int wave, double start,
            int seconds, int percent, SimActor main, SimActor left, SimActor right,
            int[] assignment, Vector2[] hazards, bool tether, bool first, bool last)
        {
            var points = SafePairPoints(hazards);
            double hitAt = start + seconds + .3;
            string kind = hazards.Length == 0 ? "距离连线" : tether ? "换位＋连线" : "双敌重叠圆";
            string label = $"第{round}轮 {kind} 第{wave}波";
            timeline.At(start, () =>
            {
                ClearOmen();
                if (first)
                {
                    ClearLines();
                    ClearMarks();
                    if (tether)
                    {
                        CreateLines(assignment);
                    }
                }
                Hint($"{label}：{(tether ? "头标1-2、3-4、5-6、7-8为搭档，连线距离至少12米。" : "")}" +
                     (hazards.Length > 0 ? "两名敌人同步释放圆形攻击，避开两个圆；下一波可能换位。" : ""));
                if (ShowHints || _visualFailure)
                {
                    if (tether)
                    {
                        int mate = Array.IndexOf(assignment, assignment[Self]^1);
                        Hint($"本人搭档 {Roles[mate]}；可去{PointHint(points[assignment[Self]])}，搭档去对应反方向。");
                    }
                    else
                        Hint($"可前往{PointHint(points[assignment[Self]])}附近安全区。");
                }
                if (hazards.Length == 0)
                    main.BeginCastUntargeted(TrainingAttack.Duration(seconds), heading: (float)Math.PI);
                else
                {
                    // Discrete position changes between waves: no interpolation nor fake tracking.
                    left.ActorSetPos(new Vector3(hazards[0], left.Pos3D.Z), (float)Math.PI);
                    right.ActorSetPos(new Vector3(hazards[1], right.Pos3D.Z), (float)Math.PI);
                    left.BeginCastUntargeted(TrainingAttack.Duration(seconds), heading: (float)Math.PI);
                    right.BeginCastUntargeted(TrainingAttack.Duration(seconds), heading: (float)Math.PI);
                    if (ShowGround)
                    {
                        ShowCircle(hazards[0], left.Pos3D.Z, BlastRadius, seconds);
                        ShowCircle(hazards[1], right.Pos3D.Z, BlastRadius, seconds);
                    }
                    if (ShowHints || !ShowGround || _visualFailure)
                        _host.LogSim("双敌危险区中心：" + PointHint(hazards[0]) + " / " + PointHint(hazards[1]));
                    if ((!ShowGround || _visualFailure) && !ShowHints)
                        Hint("预兆关闭/失败，请去" + PointHint(points[assignment[Self]]) + "附近。");
                }

                MoveAll(slot => SimPosition.Ellipse(points[assignment[slot]], .12f),
                    (start+2, hitAt-.8), hitAt+.7, urgent:true);
            }, label + "预告");
            if (first && tether)
                for (int slot=0;slot<8;slot++)
                {
                    int s=slot;
                    timeline.At(start+.25+s*.08, () =>
                    {
                        try { _marked=true; Scene.Mark(HeadMarks[assignment[s]],Scene.Party[s]); }
                        catch (Exception ex)
                        {
                            _visualFailure=true;
                            _host.LogWarning("连线头标失败："+ex.Message);
                            if (s==Self && !ShowHints)
                            {
                                int mate=Array.IndexOf(assignment,assignment[Self]^1);
                                Hint($"本人搭档 {Roles[mate]}；去{PointHint(points[assignment[Self]])}。");
                            }
                        }
                    }, label+"写入头标");
                }
            timeline.At(start+seconds, ClearOmen, label+"预兆结束");
            timeline.At(hitAt, () =>
            {
                var members = Active(Scene.Snapshot());
                var offenders = MissingMembers(members);
                int selfCircleHits = 0;
                // All target lists and tether checks use the single pre-damage snapshot.
                int[] tetherFailures = tether ? CheckPairs(label, assignment, members) : Array.Empty<int>();
                offenders.UnionWith(tetherFailures);
                if (hazards.Length > 0)
                {
                    var hitA = InCircle(members,hazards[0],BlastRadius);
                    var hitB = InCircle(members,hazards[1],BlastRadius);
                    selfCircleHits = (hitA.Any(m => m.Slot == Self) ? 1 : 0)
                        + (hitB.Any(m => m.Slot == Self) ? 1 : 0);
                    ReportCircle(label+" 敌方A",hitA,offenders);
                    ReportCircle(label+" 敌方B",hitB,offenders);
                    // Independent packets and HP updates. An overlapping target is hit twice.
                    Damage(left,hitA,percent);
                    Damage(right,hitB,percent);
                }
                if (tether)
                    Damage(main,members.Where(m=>tetherFailures.Contains(m.Slot)).ToArray(),percent);

                if (last)
                {
                    ClearLines();
                    ClearMarks();
                }
                Score(label,offenders,selfCircleHits);
            }, label+"同时结算");
        }

        private static string PointHint(Vector2 p)
        {
            var d=p-Center;
            if (d.LengthSquared() < 1) return "中心";
            // Coordinates are ACT map-space, not the in-game map UI scale.
            return $"中心偏{(d.X>=0?"东":"西")}{Math.Abs(d.X):0.0}米、{(d.Y>=0?"南":"北")}{Math.Abs(d.Y):0.0}米处";
        }

        private void ScheduleKnockback(SimTimeline timeline, int round, double start,
            int seconds, int percent, SimActor main)
        {
            string label = $"第{round}轮 径向击退";
            double hitAt = start+seconds+.3;
            double landingAt = hitAt+1.55;
            var skipped = new HashSet<int>();
            var immune = new HashSet<int>();
            timeline.At(start, () =>
            {
                ClearLines(); ClearMarks(); ClearOmen();
                Hint(label+"：从中心向外击退6米，落点需距中心8-12米。正常起步距中心约4米；防击退时可直接站在10米标点附近。");
                Hint("保护限制：非免疫且已在8米外时，不再向场外强制移动，直接记录失误。");
                main.BeginCastUntargeted(TrainingAttack.Duration(seconds), heading:(float)Math.PI);
                // Small marker circles show suggested landing points, not attack zones.
                if (ShowGround)
                    for (int j=0;j<8;j++)
                        ShowCircle(RingPoint(j*Math.PI/4,RingRadius),main.Pos3D.Z,1.0f,seconds);
                MoveAll(slot=>SimPosition.Ellipse(RingPoint(slot*Math.PI/4,4),.12f),
                    (start+2,hitAt-.8),hitAt+.1,urgent:true);
            }, label+"预告");
            timeline.At(start+seconds,ClearOmen,label+"落点提示结束");
            timeline.At(hitAt, () =>
            {
                var actors=new List<SimActor>();
                foreach (var member in Active(Scene.Snapshot()))
                {
                    // Immunity and pre-movement radius are read from the live actor,
                    // matching SimKnockback's own live-position movement implementation.
                    bool protectedNow=member.Actor.IsKnockbackImmune;
                    if (protectedNow) immune.Add(member.Slot);
                    float radius=Vector2.Distance(member.Actor.Pos,Center);
                    if (!protectedNow && radius>KnockStartLimit)
                        skipped.Add(member.Slot);
                    else
                        actors.Add(member.Actor);
                }
                SimKnockback.Resolve(Scheduler,actors,
                    KnockbackEffect.Radial(Center,KnockDistance,KnockDuration),
                    suspendFor:1.8,name:label+"实际位移");
                if (immune.Contains(Self)) Hint("本人防击退状态在击退结算时生效。");
            },label+"原生径向击退");
            timeline.At(landingAt, () =>
            {
                var members=Active(Scene.Snapshot());
                var offenders=MissingMembers(members);
                offenders.UnionWith(skipped);
                foreach (var m in members)
                {
                    float r=Vector2.Distance(m.Position,Center);
                    if (r<LandingInner || r>LandingOuter)
                        offenders.Add(m.Slot);
                }
                if (offenders.Count>0)
                    Report(MechanicError.Rule(label,offenders,
                        "落点不在8-12米安全环内、起点超出位移保护范围，或队员缺席。")
                        .WithAttribution(offenders));
                Damage(main,members.Where(m=>offenders.Contains(m.Slot)).ToArray(),percent);
                var self=members.Where(m=>m.Slot==Self).ToArray();
                if (self.Length==1)
                    Hint($"本人结算落点：距中心 {Vector2.Distance(self[0].Position,Center):0.0} 米；防击退 {(immune.Contains(Self)?"生效":"未生效")}。");
                Score(label,offenders,0);
            },label+"落点判定");
        }

        private static HashSet<int> MissingMembers(PartyMemberSnapshot[] members)
        {
            var seen=new HashSet<int>(members.Select(m=>m.Slot));
            return new HashSet<int>(Enumerable.Range(0,8).Where(s=>!seen.Contains(s)));
        }

        private static PartyMemberSnapshot[] InCircle(PartyMemberSnapshot[] members, Vector2 center, float radius)
        {
            var area=ActionArea.Circle(radius);
            return members.Where(m=>area.Contains(m.Position,center,0)).ToArray();
        }

        private int[] CheckPairs(string label,int[] assignment,PartyMemberSnapshot[] members)
        {
            var wrong=new HashSet<int>();
            var details=new List<string>();
            for (int group=0;group<4;group++)
            {
                var slots=Enumerable.Range(0,8).Where(s=>assignment[s]/2==group).ToArray();
                var pair=members.Where(m=>slots.Contains(m.Slot)).ToArray();
                if (pair.Length!=2 || Vector2.Distance(pair[0].Position,pair[1].Position)<TetherMinimum)
                {
                    wrong.UnionWith(slots);
                    details.Add($"{Roles[slots[0]]}/{Roles[slots[1]]} "+
                        (pair.Length==2?$"{Vector2.Distance(pair[0].Position,pair[1].Position):0.0}m":"缺席"));
                }
            }
            if (wrong.Count>0)
                Report(MechanicError.Rule(label+" 连线",wrong,
                    "搭档距离要求至少12米："+string.Join("、",details)).WithAttribution(wrong));
            return wrong.ToArray();
        }

        private void ReportCircle(string label,PartyMemberSnapshot[] hits,HashSet<int> offenders)
        {
            if (hits.Length==0) return;
            int[] slots=hits.Select(m=>m.Slot).ToArray();
            offenders.UnionWith(slots);
            Report(MechanicError.Rule(label,slots,"结算时位于圆形危险区。").WithAttribution(slots));
        }

        private void Score(string label,HashSet<int> offenders,int selfCircleHits)
        {
            _checks++;
            bool selfOk=!offenders.Contains(Self);
            bool teamOk=offenders.Count==0;
            if (selfOk) _personalPassed++;
            if (teamOk) _teamPassed++;
            Hint($"{label}：本人{(selfOk?"通过":"失误")}；全队{(teamOk?"通过":"失误")}；本人圆形命中 {selfCircleHits} 次；失误队员 {offenders.Count} 人。");
        }

        private void Damage(SimActor source,PartyMemberSnapshot[] hits,int percent)
        {
            var packets=new List<(Character Target,List<ActionEffect> Effects)>();
            var damage=new List<(SimActor Actor,uint Amount)>();
            foreach (var h in hits)
            {
                if (!h.Actor.IsActive) continue;
                uint hp=h.Actor.Entity.Hp;
                if (hp<=1) continue;
                uint amount=Math.Min(hp-1,Math.Max(1u,(uint)((ulong)hp*(uint)percent/100)));
                var effects=new List<ActionEffect>(1);
                PlayerActionRules.AddDamage(effects,TrainingAttack.Id,weaponAttackType:3,amount:amount);
                packets.Add((h.Actor.Entity,effects));
                damage.Add((h.Actor,amount));
            }
            Scene.EntityManager.ResolveActionResults(source.Entity,null,
                packets.Count==0?null:packets[0].Target,TrainingAttack.Id,packets,
                animationLockOverride:0,positionOverride:source.Pos3D,facingOverride:(float)Math.PI);
            foreach (var h in damage) h.Actor.TakeDamage(h.Amount);
        }

        private void CreateLines(int[] assignment)
        {
            for (int pair=0;pair<4;pair++)
            {
                int a=Array.IndexOf(assignment,pair*2), b=Array.IndexOf(assignment,pair*2+1);
                var source=Scene.Party[a];
                try
                {
                    // The engine monitors distance and updates native link visuals.
                    _lines.Add(source.DynamicTetherTo(Scene.Party[b],NearLink,FarLink,TetherMinimum));
                }
                catch (Exception ex)
                {
                    _visualFailure=true;
                    _host.LogWarning("动态连线失败："+ex.Message);
                    try { source.CancelTether(); } catch (Exception cleanup)
                    { _host.LogWarning("连线回退清理失败："+cleanup.Message); }
                }
            }
        }

        private void ClearLines()
        {
            foreach (var line in _lines.ToArray())
            {
                try { line.Cancel(); _lines.Remove(line); }
                catch (Exception ex)
                {
                    _visualFailure=true;
                    _host.LogWarning("动态连线清理失败："+ex.Message);
                }
            }
        }

        private void ClearMarks()
        {
            if (!_marked) return;
            bool failure=false;
            foreach (var marker in HeadMarks)
            {
                try { Scene.ClearMark(marker); }
                catch (Exception ex)
                { failure=_visualFailure=true; _host.LogWarning("连线头标清理失败："+ex.Message); }
            }
            _marked=failure;
        }

        private void ShowCircle(Vector2 point,float z,float radius,double duration)
        {
            try
            {
                VfxManager.ShowOmen("general_1bf",new Vector3(point,z),0,
                    new Vector3(radius,radius,1),duration,_omenOwner);
            }
            catch (Exception ex)
            {
                _visualFailure=true;
                _host.LogWarning("动态训练预兆失败："+ex.Message);
            }
        }

        private void ClearOmen()
        {
            try { VfxManager.Remove(_omenOwner); }
            catch (Exception ex)
            { _visualFailure=true; _host.LogWarning("动态训练预兆清理失败："+ex.Message); }
        }

        protected override void OnStop()
        {
            ClearOmen();
            ClearLines(); // SimEntityManager also owns and cleans all tethers.
            _marked=false; // SimSession clears party marks before OnStop.
            base.OnStop();
        }

        private void Hint(string message)
        {
            _host.LogSim(message);
            try { GameChat.SendEcho(message); }
            catch (Exception ex) { _host.LogWarning("Dynamic hint failed: "+ex.Message); }
        }
    }
}
