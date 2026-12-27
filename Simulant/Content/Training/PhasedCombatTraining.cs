// SPDX-License-Identifier: GPL-3.0-only
// Original phased combat training for Simulant v0.6.1.0.
// Adds an independent V0.6 preset. No existing encounter is reproduced.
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
    internal sealed class PhasedCombatTraining : SimPresetBase<SimScene>
    {
        public override int TerritoryId => StrikingDummy.ArenaTerritoryId;
        public override string Name => "三阶段战斗训练 V0.6 / Phased Combat";
        public override string Author => "Original training extension";
        public override DateTime LastUpdated => new DateTime(2026,12,27);
        public override PhaseData Phase => PhaseData.TerritoryDefaults;
        public override int Level => 100;
        public override string Description =>
            "原创三阶段连续练习：基础攻击、分摊/分散、塔、连线、击退、双敌组合。" +
            "支持阶段检查点、根据结果分支、严格或持续训练、跨阶段保留血量与训练状态。";
        public override List<SimOptionBase> Options { get; } = new List<SimOptionBase>
        {
            Role8Option(),
            Choice(nameof(StartStage), "阶段检查点", 1,
                (1,"P1 基础"), (2,"P2 协作"), (3,"P3 双敌组合")),
            new CheckBoxOption(nameof(OnlyStage),"仅练所选阶段",false),
            Choice(nameof(FailureMode), "失败处理", 0,
                (0,"继续训练"), (1,"本人失误即结束"), (2,"任意队员失误即结束")),
            Choice(nameof(CastSeconds),"读条时间",10,(8,"8 秒"),(10,"10 秒"),(14,"14 秒")),
            Choice(nameof(DamagePercent),"攻击/距离失误扣血（当前血量）",15,
                (10,"10%"),(15,"15%"),(25,"25%")),
            new CheckBoxOption(nameof(CarryStatuses),"跨阶段训练状态",true),
            new CheckBoxOption(nameof(ShowGround),"显示地面预兆",true),
            new CheckBoxOption(nameof(ShowHints),"显示本人分工",true)
        };

        public int StartStage { get; set; }
        public bool OnlyStage { get; set; }
        public int FailureMode { get; set; }
        public int CastSeconds { get; set; }
        public int DamagePercent { get; set; }
        public bool CarryStatuses { get; set; }
        public bool ShowGround { get; set; }
        public bool ShowHints { get; set; }

        private const ushort GuardId = 1191;
        private const ushort HeavyId = 14;
        private const uint NearLink=1, FarLink=2;
        private const float LinkDistance=12, BlastRadius=6, RingRadius=10;
        private static readonly Vector2 Center=new Vector2(100,100);
        private static readonly string[] RingNames={"A","1","B","2","C","3","D","4"};
        private static readonly string[] CardinalNames={"A","B","C","D"};
        private static readonly MarkerType[] Marks=
        {
            MarkerType.Attack1, MarkerType.Attack2, MarkerType.Attack3, MarkerType.Attack4,
            MarkerType.Attack5, MarkerType.Attack6, MarkerType.Attack7, MarkerType.Attack8
        };
        private static readonly ActionDef TrainingAttack=new ActionDef(0x9420);
        private readonly object _omenOwner=new object();
        private readonly List<SimTether> _lines=new List<SimTether>();
        private readonly HashSet<(int Slot,ushort Status)> _statusKeys=new HashSet<(int,ushort)>();
        private readonly StageScore[] _stats={null,new StageScore(),new StageScore(),new StageScore()};
        private SimActor[] _enemies=Array.Empty<SimActor>();
        private int _phase,_seconds,_percent;
        private uint _referenceHp;
        private bool _finished,_marked,_visualFailure;
        private int _spawnGeneration;

        private sealed class StageScore
        {
            internal bool Started, Finished;
            internal int Checks, SelfPass, TeamPass;
            internal readonly HashSet<int> Wrong=new HashSet<int>();
        }

        public override WaymarkLayout Waymarks
        {
            get
            {
                var layout=WaymarkLayout.Center(100,100);
                for(int i=0;i<8;i++)
                {
                    var d=Ring(i*Math.PI/4,RingRadius)-Center;
                    layout.At(RingNames[i],d.X,d.Y);
                }
                return layout;
            }
        }

        protected override SimScene CreateScene(SimEntityManager entities)=>new SimScene(_host,entities);
        protected override bool KeepPlayerPosition=>true;

        private static Vector2 Ring(double angle,float radius)=>
            Center+new Vector2((float)Math.Sin(angle),-(float)Math.Cos(angle))*radius;
        private static Vector2 Cardinal(int index)=>Ring(index*Math.PI/2,RingRadius);
        private static Vector2[] EnemyPositions(int phase)=>phase==3
            ? new[]{Center+new Vector2(-5,0),Center+new Vector2(5,0)}
            : new[]{Center};

        protected override void OnStart()
        {
            _phase=StartStage>=1 && StartStage<=3?StartStage:1;
            _seconds=CastSeconds==8 || CastSeconds==14?CastSeconds:10;
            _percent=DamagePercent==10 || DamagePercent==25?DamagePercent:15;
            _referenceHp=Math.Max(1u,Scene.Party[Self].Entity.MaxHp);
            _finished=_marked=_visualFailure=false;
            PositionParty(slot=>Ring(slot*Math.PI/4,4),Center);
            // Initial enemies are prepared before combat. Later waves use asynchronous
            // SpawnNetworkBNpc, never the opening-only PrepareNpcs on a live timeline.
            _enemies=EnemyPositions(_phase).Select(p=>Scene.SpawnEnemy(Npcs.羊,p,(float)Math.PI,targetable:true)).ToArray();
            StartCombat(()=>{},()=>{
                BeginTimeline();
                Hint("三阶段练习开始：只需处理机制，不需要攻击训练敌人。阶段按时间轴切换；血量不会自动重置。");
                EnterStage(_phase);
            });
        }

        private void EnterStage(int phase)
        {
            if(_finished) return;
            _phase=phase;
            _stats[phase].Started=true;
            Hint($"进入 P{phase}。本人当前血量 {Scene.Party[Self].Entity.Hp}。"+
                (HasGuard(Self)?"保护状态仍生效。":""));
            if(phase==1)
            {
                // First randomly chosen generic shape, then branch from observed team result.
                bool donut=Random.Next(2)==0;
                RunAvoid(donut, result=>{
                    if(result) { Hint("P1 分支：全队成功 → 双组分摊。"); RunPads(true,_=>EndStage()); }
                    else { Hint("P1 分支：出现失误 → 分散补练。"); RunSpread(_=>EndStage()); }
                });
            }
            else if(phase==2)
            {
                RunPads(false,result=>{
                    if(result)
                    {
                        Hint("P2 分支：塔成功 → 距离连线。");
                        RunLink(false,0,NewAssignment(),true,true,linkResult=>RunKnockback(knockResult=>EndStage()));
                    }
                    else
                    {
                        Hint("P2 分支：塔失误 → 重新分组补塔。");
                        RunPads(false,towerResult=>RunKnockback(knockResult=>EndStage()));
                    }
                });
            }
            else
            {
                int axis=Random.Next(4);
                var assignment=NewAssignment();
                RunLink(true,axis,assignment,true,false,result=>{
                    // Carry the original assignment and native tethers on success.
                    // On failure, remove them for a simpler second wave.
                    Hint(result?"P3 分支：保持原连线，双敌换位。":"P3 分支：取消连线，补练换位双圈。");
                    if(!result){ClearLines();ClearMarks();}
                    RunLink(true,(axis+2)%4,result?assignment:NewAssignment(),false,true,_=>EndStage(),
                        useTether:result);
                });
            }
        }

        // Each check queues only its own nodes. Its result decides the next check.
        // Strict failure cannot leave already queued future stages behind.
        private void QueueCheck(string label,Action start,Action hit, double delay=3)
        {
            var t=new SimTimeline();
            t.At(0,()=>{if(!_finished)start();},label+"开始");
            t.At(_seconds,ClearOmen,label+"预兆结束");
            t.At(_seconds+.3,()=>{if(!_finished)hit();},label+"结算");
            Play(t,delay);
        }

        private void EndStage()
        {
            if(_finished)return;
            var stats=_stats[_phase];
            stats.Finished=true;
            Hint($"P{_phase} 完成：本人 {stats.SelfPass}/{stats.Checks}，全队 {stats.TeamPass}/{stats.Checks}。"+
                $"当前血量 {Scene.Party[Self].Entity.Hp}。");
            ClearOmen();ClearLines();ClearMarks();
            if(OnlyStage || _phase==3)
            {
                Finish(false);
                return;
            }

            // Use a persistent party-member source, not an enemy that will be deleted.
            // Existing training Heavy may also remain active across the transition.
            if(CarryStatuses)
                for(int s=0;s<8;s++)
                    if(!stats.Wrong.Contains(s) && Scene.Party[s].IsActive && Scene.Party[s].Entity.Hp>0)
                        ApplyStatus(s,GuardId,35);
            Hint($"P{_phase} → P{_phase+1}：旧敌方退场，新敌方生成。保留现有血量。");
            int next=_phase+1;
            var t=new SimTimeline();
            t.At(2,()=>Transition(next),"阶段敌方更换");
            Play(t);
        }

        private void Transition(int next)
        {
            if(_finished)return;
            ClearLines();ClearMarks();ClearOmen();
            foreach(var actor in _enemies)
            {
                actor.StopCasting();
                Scene.EntityManager.Delete(actor);
            }
            var positions=EnemyPositions(next);
            _enemies=new SimActor[positions.Length];
            int generation=++_spawnGeneration;
            int ready=0;
            for(int i=0;i<positions.Length;i++)
            {
                int index=i;
                Scene.EntityManager.SpawnNetworkBNpc(Npcs.羊.At(positions[index],(float)Math.PI,targetable:true),actor=>{
                    if(_finished || generation!=_spawnGeneration)return;
                    _enemies[index]=actor;
                    ready++;
                    if(ready==positions.Length)
                    {
                        Hint($"P{next}：{ready} 名训练敌方实体就绪。");
                        EnterStage(next);
                    }
                });
            }
        }

        private int[] NewAssignment()
        {
            var a=Enumerable.Range(0,8).ToArray();
            for(int i=7;i>0;i--)
            {
                int j=Random.Next(i+1);
                int tmp=a[i];a[i]=a[j];a[j]=tmp;
            }
            return a;
        }

        private static PartyMemberSnapshot[] Active(PartySnapshot snapshot)=>
            snapshot.Members.Where(m=>m.Actor.IsActive && m.Actor.Entity.Hp>0).ToArray();

        private static HashSet<int> Missing(PartyMemberSnapshot[] members)=>
            new HashSet<int>(Enumerable.Range(0,8).Except(members.Select(m=>m.Slot)));

        private static PartyMemberSnapshot[] InArea(PartyMemberSnapshot[] members,ActionArea area,Vector2 center)=>
            members.Where(m=>area.Contains(m.Position,center,0)).ToArray();

        private void RunAvoid(bool donut,Action<bool> next)
        {
            string label=donut?"P1 圆环躲避":"P1 圆形躲避";
            ActionArea area=donut?ActionArea.Donut(6,12):ActionArea.Circle(6);
            QueueCheck(label,()=>{
                Hint(label+"："+(donut?"进入中心6米内或离开外圈12米。":"离开中心6米范围。"));
                Cast(_enemies[0]);
                if(ShowGround)ShowOmen(donut?"gl_sircle_2010bf":"general_1bf",Center,donut?12:6,_seconds);
                MoveAll(s=>SimPosition.Ellipse(Ring(s*Math.PI/4,donut?3.6f:10),.12f),
                    (2,_seconds-.5),_seconds+1,urgent:true);
            },()=>{
                var members=Active(Scene.Snapshot());
                var hits=InArea(members,area,Center);
                var wrong=Missing(members);
                wrong.UnionWith(hits.Select(m=>m.Slot));
                DamagePercentTo(_enemies[0],hits,_percent,true);
                Judge(label,wrong,"结算时位于危险区或队员缺席。",next);
            });
        }

        private void RunPads(bool stack,Action<bool> next)
        {
            int[] assignment=NewAssignment();
            int groupSize=stack?4:2;
            float radius=stack?3.4f:2.6f;
            string label=stack?"P1 双组分摊":"P2 双人塔";
            QueueCheck(label,()=>{
                Hint(label+"："+(stack?"头标1-4去A，5-8去C，各4人分摊。":"头标1-2去A，3-4去B，5-6去C，7-8去D。"));
                MarkAssignments(assignment);
                if(ShowHints || !ShowGround)Hint("本人前往 "+CardinalNames[stack?(assignment[Self]/4)*2:assignment[Self]/2]+"。");
                Cast(_enemies[0]);
                for(int g=0;g<8/groupSize;g++)
                    if(ShowGround)ShowOmen("general_1bf",Cardinal(stack?g*2:g),radius,_seconds);
                MoveAll(s=>{
                    int n=assignment[s], group=n/groupSize, k=n%groupSize;
                    var pad=Cardinal(stack?group*2:group);
                    var offset=stack?new Vector2(k%2==0?-.85f:.85f,k<2?-.85f:.85f)
                        :new Vector2(k==0?-.8f:.8f,0);
                    return SimPosition.Ellipse(pad+offset,.12f);
                },(2,_seconds-.5),_seconds+1,urgent:true);
            },()=>{
                var members=Active(Scene.Snapshot());
                var wrong=Missing(members);
                var amounts=new ulong[8];
                var details=new List<string>();
                ulong pool=Math.Max(4UL,(ulong)_referenceHp*40UL/100UL);
                for(int g=0;g<8/groupSize;g++)
                {
                    int group=g;
                    int pad=stack?g*2:g;
                    int[] expected=Enumerable.Range(0,8).Where(s=>assignment[s]/groupSize==group).ToArray();
                    var actual=InArea(members,ActionArea.Circle(radius),Cardinal(pad)).OrderBy(m=>m.Slot).ToArray();
                    var slots=actual.Select(m=>m.Slot).ToArray();
                    var mismatches=expected.Except(slots).Concat(slots.Except(expected)).Distinct().ToArray();
                    if(mismatches.Length>0)
                    {
                        wrong.UnionWith(mismatches);
                        details.Add(CardinalNames[pad]+$" {slots.Length}/{groupSize}人，分工错误："+
                            string.Join("、",mismatches.Select(s=>Roles[s])));
                    }
                    if(stack && actual.Length>0)
                    {
                        ulong share=pool/(ulong)actual.Length, rem=pool%(ulong)actual.Length;
                        for(int j=0;j<actual.Length;j++) amounts[actual[j].Slot]+=share+((ulong)j<rem?1UL:0UL);
                    }
                    else if(!stack)
                        foreach(var m in actual)amounts[m.Slot]+=Math.Max(1UL,(ulong)m.Actor.Entity.Hp*10UL/100UL);
                }
                // V0.4.1 rule: wrong/missing occupants affect scoring, not damage outside the circle.
                Damage(_enemies[0],members,amounts,false);
                ClearMarks();
                Judge(label,wrong,string.Join("；",details),next);
            });
        }

        private void RunSpread(Action<bool> next)
        {
            var assignment=NewAssignment();
            PartySnapshot locked=null;
            string label="P1 分散补练";
            var t=new SimTimeline();
            t.At(0,()=>{
                Hint(label+"：头标1-8去A/1/B/2/C/3/D/4，中心距至少6米，读条结束前1秒锁定。");
                MarkAssignments(assignment);
                if(ShowHints || !ShowGround)Hint("本人前往 "+RingNames[assignment[Self]]+"。");
                Cast(_enemies[0]);
                MoveAll(s=>SimPosition.Ellipse(Ring(assignment[s]*Math.PI/4,10),.12f),
                    (2,_seconds-1.5),_seconds+1,urgent:true);
            },label+"开始");
            t.At(_seconds-1,()=>{
                locked=Scene.Snapshot();
                if(ShowGround)
                    foreach(var m in Active(locked))ShowOmen("general_1bf",m.Position,3,1.3);
            },label+"锁定");
            t.At(_seconds,ClearOmen,label+"预兆结束");
            t.At(_seconds+.3,()=>{
                if(_finished)return;
                var members=Active(locked??Scene.Snapshot());
                var wrong=Missing(members);
                var hit=new HashSet<int>();
                for(int i=0;i<members.Length;i++)
                    for(int j=i+1;j<members.Length;j++)
                        if(Vector2.Distance(members[i].Position,members[j].Position)<6)
                        {hit.Add(members[i].Slot);hit.Add(members[j].Slot);}
                wrong.UnionWith(hit);
                DamagePercentTo(_enemies[0],members.Where(m=>hit.Contains(m.Slot)).ToArray(),_percent,true);
                ClearMarks();
                Judge(label,wrong,"分散范围重叠或队员缺席。",next);
            },label+"结算");
            Play(t,3);
        }

        private static Vector2[] DoubleCenters(int axis)=>
            new[]{Ring(axis*Math.PI/4,5),Ring(axis*Math.PI/4+Math.PI,5)};
        private static Vector2[] SafePairPoints(Vector2[] hazards)
        {
            var result=new List<Vector2>();
            foreach(int i in new[]{0,2,4,6,1,3,5,7})
            {
                var a=Ring(i*Math.PI/8,RingRadius);
                var b=Ring(i*Math.PI/8+Math.PI,RingRadius);
                if(hazards.Any(h=>Vector2.Distance(a,h)<=BlastRadius+.7f ||
                                  Vector2.Distance(b,h)<=BlastRadius+.7f))continue;
                result.Add(a);result.Add(b);
                if(result.Count==8)return result.ToArray();
            }
            throw new InvalidOperationException("无法分配四组安全站位。");
        }

        private void RunLink(bool doubleCircle,int axis,int[] assignment,bool first,bool last,
            Action<bool> next,bool useTether=true)
        {
            string label=doubleCircle?(first?"P3 初次双敌组合":"P3 换位第二波"):"P2 距离连线";
            var hazards=doubleCircle?DoubleCenters(axis):Array.Empty<Vector2>();
            var points=SafePairPoints(hazards);
            QueueCheck(label,()=>{
                Hint(label+"："+(useTether?"1-2、3-4、5-6、7-8搭档距离至少12米。":"本波无连线。")+
                    (doubleCircle?"躲避两个敌方圆形攻击。":""));
                if(first && useTether){MarkAssignments(assignment);CreateLines(assignment);}
                if(ShowHints || !ShowGround || _visualFailure)
                {
                    var d=points[assignment[Self]]-Center;
                    Hint($"本人推荐安全点：中心偏移 X {d.X:0.0}，Y {d.Y:0.0} 米（+X东，+Y南）。");
                }
                if(doubleCircle)
                {
                    for(int i=0;i<2;i++)
                    {
                        _enemies[i].ActorSetPos(new Vector3(hazards[i],_enemies[i].Pos3D.Z),(float)Math.PI);
                        Cast(_enemies[i]);
                        if(ShowGround)ShowOmen("general_1bf",hazards[i],BlastRadius,_seconds);
                    }
                }
                else Cast(_enemies[0]);
                MoveAll(s=>SimPosition.Ellipse(points[assignment[s]],.12f),
                    (2,_seconds-.5),_seconds+1,urgent:true);
            },()=>{
                var members=Active(Scene.Snapshot());
                var wrong=Missing(members);
                var linkWrong=new HashSet<int>();
                var details=new List<string>();
                if(useTether)
                    for(int pair=0;pair<4;pair++)
                    {
                        int group=pair;
                        var slots=Enumerable.Range(0,8).Where(s=>assignment[s]/2==group).ToArray();
                        var pts=members.Where(m=>slots.Contains(m.Slot)).ToArray();
                        if(pts.Length!=2 || Vector2.Distance(pts[0].Position,pts[1].Position)<LinkDistance)
                        {
                            linkWrong.UnionWith(slots);
                            details.Add($"搭档 {Roles[slots[0]]}/{Roles[slots[1]]} 距离不足或缺席");
                        }
                    }
                wrong.UnionWith(linkWrong);
                if(doubleCircle)
                {
                    // Both circles use the same snapshot; apply independent damage packets.
                    for(int i=0;i<2;i++)
                    {
                        var hits=InArea(members,ActionArea.Circle(BlastRadius),hazards[i]);
                        wrong.UnionWith(hits.Select(m=>m.Slot));
                        if(hits.Length>0)details.Add($"敌方{i+1} 命中 {string.Join("、",hits.Select(m=>Roles[m.Slot]))}");
                        DamagePercentTo(_enemies[i],hits,_percent,true);
                    }
                }
                if(useTether)DamagePercentTo(_enemies[0],members.Where(m=>linkWrong.Contains(m.Slot)).ToArray(),
                    _percent,true);
                if(last){ClearLines();ClearMarks();}
                Judge(label,wrong,string.Join("；",details),next);
            });
        }

        private void RunKnockback(Action<bool> next)
        {
            string label="P2 径向击退";
            double hitAt=_seconds+.3;
            var skipped=new HashSet<int>();
            var immune=new HashSet<int>();
            var t=new SimTimeline();
            t.At(0,()=>{
                Hint(label+"：向外击退6米，落点距中心8-12米；推荐起点4米，使用防击退则站10米标点。非免疫且超过8米起点直接记失误，不强制推向场外。");
                Cast(_enemies[0]);
                if(ShowGround)for(int s=0;s<8;s++)ShowOmen("general_1bf",Ring(s*Math.PI/4,10),1,_seconds);
                MoveAll(s=>SimPosition.Ellipse(Ring(s*Math.PI/4,4),.12f),(2,_seconds-.5),hitAt+.1,urgent:true);
            },label+"开始");
            t.At(_seconds,ClearOmen,label+"预兆结束");
            t.At(hitAt,()=>{
                var included=new List<SimActor>();
                foreach(var m in Active(Scene.Snapshot()))
                {
                    bool guard=m.Actor.IsKnockbackImmune;
                    if(guard)immune.Add(m.Slot);
                    if(!guard && Vector2.Distance(m.Actor.Pos,Center)>8)skipped.Add(m.Slot);
                    else included.Add(m.Actor);
                }
                SimKnockback.Resolve(Scheduler,included,KnockbackEffect.Radial(Center,6,.65f),suspendFor:1.8,name:label);
            },label+"位移");
            t.At(hitAt+1.55,()=>{
                var members=Active(Scene.Snapshot());var wrong=Missing(members);
                wrong.UnionWith(skipped);
                foreach(var m in members)
                {
                    float d=Vector2.Distance(m.Position,Center);
                    if(d<8 || d>12)wrong.Add(m.Slot);
                }
                var self=members.Where(m=>m.Slot==Self).ToArray();
                if(self.Length>0)Hint($"本人落点 {Vector2.Distance(self[0].Position,Center):0.0} 米，防击退 {(immune.Contains(Self)?"生效":"未生效")}。");
                DamagePercentTo(_enemies[0],members.Where(m=>wrong.Contains(m.Slot)).ToArray(),_percent,true);
                Judge(label,wrong,"落点超出安全环、击退起点保护限制或队员缺席。",next);
            },label+"落点判定");
            Play(t,3);
        }

        private void Judge(string label,HashSet<int> wrong,string reason,Action<bool> next)
        {
            var score=_stats[_phase];score.Checks++;
            bool teamOk=wrong.Count==0,selfOk=!wrong.Contains(Self);
            if(teamOk)score.TeamPass++;
            if(selfOk)score.SelfPass++;
            score.Wrong.UnionWith(wrong);
            if(!teamOk)Report(MechanicError.Rule(label,wrong,
                string.IsNullOrEmpty(reason)?"站位或人员分工错误。":reason).WithAttribution(wrong));
            Hint($"{label}：本人{(selfOk?"通过":"失误")}，全队{(teamOk?"通过":"失误")}；当前血量 {Scene.Party[Self].Entity.Hp}。");
            if((FailureMode==1 && !selfOk)||(FailureMode==2 && !teamOk))
            {
                Finish(true);
                return;
            }
            next(teamOk);
        }

        private void Cast(SimActor actor)=>actor.BeginCastUntargeted(TrainingAttack.Duration(_seconds),heading:(float)Math.PI);

        private void DamagePercentTo(SimActor actor,PartyMemberSnapshot[] hits,int percent,bool heavy)
        {
            var amounts=new ulong[8];
            foreach(var hit in hits)
                amounts[hit.Slot]=Math.Max(1UL,(ulong)hit.Actor.Entity.Hp*(ulong)percent/100UL);
            Damage(actor,hits,amounts,heavy);
        }

        private void Damage(SimActor actor,PartyMemberSnapshot[] members,ulong[] amounts,bool heavy)
        {
            var packets=new List<(Character Target,List<ActionEffect> Effects)>();
            var damage=new List<(int Slot,SimActor Actor,uint Amount)>();
            foreach(var m in members)
            {
                if(!m.Actor.IsActive)continue;
                uint hp=m.Actor.Entity.Hp;
                ulong raw=amounts[m.Slot];
                if(raw==0 || hp<=1)continue;
                if(HasGuard(m.Slot))raw=Math.Max(1UL,raw*80UL/100UL);
                uint amount=(uint)Math.Min((ulong)hp-1,raw);
                var effects=new List<ActionEffect>(1);
                PlayerActionRules.AddDamage(effects,TrainingAttack.Id,weaponAttackType:3,amount:amount);
                packets.Add((m.Actor.Entity,effects));
                damage.Add((m.Slot,m.Actor,amount));
            }
            Scene.EntityManager.ResolveActionResults(actor.Entity,null,packets.Count==0?null:packets[0].Target,
                TrainingAttack.Id,packets,animationLockOverride:0,positionOverride:actor.Pos3D,facingOverride:(float)Math.PI);
            foreach(var h in damage)
            {
                h.Actor.TakeDamage(h.Amount);
                if(heavy && CarryStatuses)ApplyStatus(h.Slot,HeavyId,8,40);
            }
        }

        private SimActor StatusSource(int slot)=>Scene.Party[(slot+1)%8];
        private bool HasGuard(int slot)=>CarryStatuses && Scene.Party[slot].IsActive &&
            Scene.Party[slot].Entity.TryGetStatus(GuardId,out _,StatusSource(slot).Id);
        private void ApplyStatus(int slot,ushort id,float seconds,ushort param=0)
        {
            try
            {
                Scene.Party[slot].SetStatus(id,seconds,param: param,source:StatusSource(slot));
                _statusKeys.Add((slot,id));
            }
            catch(Exception ex){_visualFailure=true;_host.LogWarning("训练状态施加失败："+ex.Message);}
        }
        private void ClearTrainingStatuses()
        {
            foreach(var k in _statusKeys.ToArray())
            {
                try
                {
                    if(Scene.Party[k.Slot].IsActive)
                        Scene.Party[k.Slot].RemoveStatus(k.Status,StatusSource(k.Slot));
                    _statusKeys.Remove(k);
                }
                catch(Exception ex){_host.LogWarning("训练状态清理失败："+ex.Message);}
            }
        }

        private void MarkAssignments(int[] assignment)
        {
            // Scope each native mark to a short staggered sub-timeline.
            var t=new SimTimeline();
            for(int slot=0;slot<8;slot++)
            {
                int s=slot;
                t.At(.25+s*.08,()=>{
                    try{_marked=true;Scene.Mark(Marks[assignment[s]],Scene.Party[s]);}
                    catch(Exception ex){_visualFailure=true;_host.LogWarning("阶段头标失败："+ex.Message);}
                },"写入头标");
            }
            Play(t);
        }
        private void ClearMarks()
        {
            if(!_marked)return;
            bool failed=false;
            foreach(var m in Marks)
                try{Scene.ClearMark(m);}
                catch(Exception ex){failed=_visualFailure=true;_host.LogWarning("头标清理失败："+ex.Message);}
            _marked=failed;
        }
        private void CreateLines(int[] assignment)
        {
            ClearLines();
            for(int g=0;g<4;g++)
            {
                int a=Array.IndexOf(assignment,g*2),b=Array.IndexOf(assignment,g*2+1);
                var source=Scene.Party[a];
                try{_lines.Add(source.DynamicTetherTo(Scene.Party[b],NearLink,FarLink,LinkDistance));}
                catch(Exception ex)
                {
                    _visualFailure=true;_host.LogWarning("阶段连线失败："+ex.Message);
                    try{source.CancelTether();}catch(Exception error){_host.LogWarning("连线回收失败："+error.Message);}
                }
            }
        }
        private void ClearLines()
        {
            foreach(var t in _lines.ToArray())
                try{t.Cancel();_lines.Remove(t);}
                catch(Exception ex){_visualFailure=true;_host.LogWarning("连线清理失败："+ex.Message);}
        }
        private void ShowOmen(string name,Vector2 pos,float radius,double duration)
        {
            try{VfxManager.ShowOmen(name,new Vector3(pos,_enemies[0].Pos3D.Z),0,new Vector3(radius,radius,1),duration,_omenOwner);}
            catch(Exception ex){_visualFailure=true;_host.LogWarning("阶段预兆失败："+ex.Message);}
        }
        private void ClearOmen()
        {
            try{VfxManager.Remove(_omenOwner);}
            catch(Exception ex){_visualFailure=true;_host.LogWarning("阶段预兆清理失败："+ex.Message);}
        }
        private void Finish(bool aborted)
        {
            if(_finished)return;
            _finished=true;_spawnGeneration++;
            ClearOmen();ClearMarks();ClearLines();ClearTrainingStatuses();
            foreach(var enemy in _enemies)
                if(enemy?.IsActive==true)enemy.StopCasting();
            Hint(aborted?"严格模式：已停止后续机制，保留当前成绩。":"阶段训练结束。");
            for(int p=1;p<=3;p++)
            {
                var score=_stats[p];
                if(!score.Started){Hint($"P{p} 未开始。");continue;}
                Hint($"P{p} {(score.Finished?"完成":"中止")}：本人 {score.SelfPass}/{score.Checks}；全队 {score.TeamPass}/{score.Checks}。");
            }
            if(_visualFailure)Hint("有预兆、状态或头标接口异常，详情见ACT日志。");
            Complete();
        }

        protected override void OnStop()
        {
            _finished=true;_spawnGeneration++;
            ClearOmen();ClearLines();
            // Session owns native markers, remaining statuses and spawned actors.
            _marked=false;
            base.OnStop();
        }

        private void Hint(string message)
        {
            _host.LogSim(message);
            try{GameChat.SendEcho(message);}
            catch(Exception ex){_host.LogWarning("Phased hint failed: "+ex.Message);}
        }
    }
}
