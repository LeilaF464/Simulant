// SPDX-License-Identifier: GPL-3.0-only
// Independent original combat training extension for Simulant v0.6.1.0.
// V0.9: allowlisted configurable timeline, mechanism checkpoints, reproducible practice.
// Training damage, healing, raise time, range and cadence are not retail potencies.
using Simulant.Content.Training.EntityDefs;
using Simulant.Core;
using Simulant.Core.Entity;
using Simulant.Core.Environment;
using Simulant.Game.Data;
using Simulant.Game.FFCS.Client.Game.UI;
using Job = Simulant.Game.FFCS.Client.Game.Character.Job;
using ActionRow = Lumina.Excel.Sheets.Action;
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
    internal sealed class ModularCombatTrainingV09 : SimPresetBase<SimScene>
    {
        public override int TerritoryId => StrikingDummy.ArenaTerritoryId;
        public override string Name => "模块化时间轴训练 V0.9 / Modular Timeline";
        public override string Author => "Original training extension";
        public override DateTime LastUpdated => new DateTime(2026,12,27);
        public override PhaseData Phase => PhaseData.TerritoryDefaults;
        public override int Level => 100;
        public override string Description =>
            "原创连续战斗：本人技能命中扣除训练敌方血量，NPC技能结算同步输出、主动治疗与复活，" +
            "可配置机制顺序、读条、间隔、检查点和随机种子。支持实战、顺序练习、单机制重复。均为原创训练机制。";
        public override List<SimOptionBase> Options { get; } = new List<SimOptionBase>
        {
            Role8Option(),
            Choice(nameof(BossHealth),"训练敌方血量",600000,(450000,"450,000"),(600000,"600,000"),(750000,"750,000")),
            Choice(nameof(TimeLimit),"狂暴倒计时（仅实战）",150,(120,"120 秒"),(150,"150 秒"),(180,"180 秒"),(240,"240 秒"),(300,"300 秒")),
            Choice(nameof(RunMode),"训练模式",0,(0,"实战（血量门槛）"),(1,"顺序时间轴（无输出门槛）"),(2,"专项重复（仅所选节点）")),
            Choice(nameof(StartPhase),"起始阶段",1,(1,"P1"),(2,"P2"),(3,"P3")),
            new IntegerOption(nameof(StartStep),"起始节点（从1开始）",1,max:12,min:1),
            new IntegerOption(nameof(RepeatCount),"专项重复次数",3,max:10,min:1),
            new IntegerOption(nameof(MechanicSeed),"机制种子（0=随机）",0,max:999999,min:0),
            new CheckBoxOption(nameof(SameRepeatSeed),"专项重复固定分工",true),
            Choice(nameof(FailureMode),"失败处理",0,(0,"继续训练"),(1,"本人失误即结束"),(2,"任意队员失误即结束")),
            new TextBoxOption(nameof(Phase1Script),"P1 节点","avoid,spread","逗号分隔；名称:读条秒:间隔秒，例如 circle:8:3,spread:10:4"),
            new TextBoxOption(nameof(Phase2Script),"P2 节点","stack,swap","名称：avoid/circle/donut/spread/stack/swap/stackaoe/linkaoe"),
            new TextBoxOption(nameof(Phase3Script),"P3 节点","stackaoe,linkaoe","每阶段1至12项"),
            new IntegerOption(nameof(GapSeconds),"默认机制间隔（秒）",3,max:20,min:2),
            Choice(nameof(CastSeconds),"默认机制读条",8,(6,"6 秒"),(8,"8 秒"),(10,"10 秒")),
            new CheckBoxOption(nameof(NpcDamageEnabled),"NPC主动攻击（动画及伤害）",true),
            new CheckBoxOption(nameof(NpcHealEnabled),"NPC自动治疗",true),
            new CheckBoxOption(nameof(NpcRaiseEnabled),"NPC自动复活",true),
            new CheckBoxOption(nameof(ShowGround),"显示地面预兆",true),
            new CheckBoxOption(nameof(ShowHints),"显示机制提示",true)
        };
        public int BossHealth { get; set; }
        public int TimeLimit { get; set; }
        public int StartPhase { get; set; }
        public int RunMode { get; set; }
        public int StartStep { get; set; }
        public int RepeatCount { get; set; }
        public int MechanicSeed { get; set; }
        public bool SameRepeatSeed { get; set; }
        public int FailureMode { get; set; }
        public string Phase1Script { get; set; }
        public string Phase2Script { get; set; }
        public string Phase3Script { get; set; }
        public int GapSeconds { get; set; }
        public int CastSeconds { get; set; }
        public bool NpcDamageEnabled { get; set; }
        public bool NpcHealEnabled { get; set; }
        public bool NpcRaiseEnabled { get; set; }
        public bool ShowGround { get; set; }
        public bool ShowHints { get; set; }

        private static readonly Vector2 Center=new Vector2(100,100);
        private static readonly ActionDef Attack=new ActionDef(0x9420);
        // Generic client target icons, not static circular ground omens.
        // 62: com_share0c / stack, verified in existing local source.
        // 139: spread, verified in existing local source.
        private const uint StackIcon=62, SpreadIcon=139;
        private const float StackRadius=3.4f, HazardRadius=6f, SpreadRadius=4.5f, LinkMin=12f;
        private static readonly string[] WaymarkNames={"A","1","B","2","C","3","D","4"};
        private static readonly MarkerType[] NumberMarks={
            MarkerType.Attack1,MarkerType.Attack2,MarkerType.Attack3,MarkerType.Attack4,
            MarkerType.Attack5,MarkerType.Attack6,MarkerType.Attack7,MarkerType.Attack8
        };
        private readonly HashSet<MarkerType> _ownedMarks=new HashSet<MarkerType>();
        private readonly List<SimTether> _ownedTethers=new List<SimTether>();
        private int _mechanicToken;
        private int _stackChecks,_spreadChecks,_linkChecks,_hazardChecks;
        private readonly object _omenOwner=new object();
        private readonly double[] _deadSince=Enumerable.Repeat(-1d,8).ToArray();
        private readonly int[] _deathsBySlot=new int[8];
        private readonly int[] _checks=new int[4], _selfPass=new int[4], _teamPass=new int[4];
        private SimActor _boss;
        private uint _maxHp;
        private int _phase=1, _seconds, _limit, _playerHits, _autoHits, _raises, _heals;
        private ulong _playerDamage,_npcDamage;
        private double _started,_nextMechanic,_nextAuto,_nextStatus;
        private readonly NpcCombatState[] _npc=new NpcCombatState[8];
        private int _npcHits,_groupHeals,_interrupted;
        private ulong _npcHealing;
        private bool _npcPrepared;
        private enum NpcSkill { None, Attack, Heal, GroupHeal, Raise }
        private sealed class NpcCombatState
        {
            internal int Slot, Index, Token;
            internal double Next, CastEnds, ResolveAt;
            internal NpcSkill Kind;
            internal int Target=-1;
            internal ActionDef Action;
            internal SimJobActions Rotation;
        }
        private bool DpsGate=>RunMode==0;
        private bool DpsExpired=>DpsGate && BattleTime>=_limit;
        private bool CanSettle=>Active && !DpsExpired;
        // A deliberately small allowlist. Script text is data only: never
        // executes C#, shell, paths, external files, or arbitrary expressions.
        private sealed class ModuleSpec
        {
            internal readonly string Id,Caption;
            internal readonly bool MovesParty;
            internal readonly Action<ModularCombatTrainingV09> Run;
            internal ModuleSpec(string id,string caption,bool moves,Action<ModularCombatTrainingV09> run)
            {Id=id;Caption=caption;MovesParty=moves;Run=run;}
        }
        private static readonly Dictionary<string,ModuleSpec> Catalog=
            new[]{
                new ModuleSpec("avoid","随机圆形/圆环",true,r=>r.RunAvoid(r._moduleRandom.Next(2)==0)),
                new ModuleSpec("circle","圆形",true,r=>r.RunAvoid(false)),
                new ModuleSpec("donut","圆环",true,r=>r.RunAvoid(true)),
                new ModuleSpec("spread","八人分散",true,r=>r.RunSpread()),
                new ModuleSpec("stack","双组分摊",true,r=>r.RunStack(false)),
                new ModuleSpec("swap","换坦重击",false,r=>r.RunTankSwap()),
                new ModuleSpec("stackaoe","分摊＋双圈",true,r=>r.RunStack(true)),
                new ModuleSpec("linkaoe","连线＋双圈",true,r=>r.RunLinkedCircles())
            }.ToDictionary(m=>m.Id,StringComparer.OrdinalIgnoreCase);
        private sealed class TrainingStep
        {
            internal readonly ModuleSpec Module;
            internal readonly int Cast,Gap;
            internal TrainingStep(ModuleSpec module,int cast,int gap){Module=module;Cast=cast;Gap=gap;}
            public override string ToString()=>$"{Module.Id}:{Cast}:{Gap}";
        }
        private sealed class ModuleScore
        {
            internal int Total,Self,Team;
        }
        private readonly TrainingStep[][] _plan=new TrainingStep[4][];
        private readonly int[][] _occurrences=new int[4][];
        private readonly Dictionary<string,ModuleScore> _moduleScores=new Dictionary<string,ModuleScore>();
        private int _cursor,_required,_seed,_practiceDone,_practiceLimit;
        private bool _lastSelfOk,_lastTeamOk;
        private TrainingStep _currentStep;
        private Random _moduleRandom;
        private int RequiredChecks=>_required;
        private bool _running,_finished,_enraging,_mechanic,_victory,_gateNotified;

        protected override bool KeepPlayerPosition=>true;
        protected override bool Passed=>_victory && Mistakes==0;
        protected override SimScene CreateScene(SimEntityManager entities)=>new SimScene(_host,entities);
        public override WaymarkLayout Waymarks
        {
            get
            {
                var layout=WaymarkLayout.Center(100,100);
                for(int i=0;i<8;i++)
                {
                    var offset=Ring(i*Math.PI/4,10)-Center;
                    layout.At(WaymarkNames[i],offset.X,offset.Y);
                }
                return layout;
            }
        }
        private static Vector2 Ring(double angle,float radius)=>Center+
            new Vector2((float)Math.Sin(angle),-(float)Math.Cos(angle))*radius;
        private bool Alive(int slot)=>Scene.Party[slot]?.IsActive==true && Scene.Party[slot].Entity.Hp!=0;
        private bool Active=>_running && !_finished && !_enraging;
        private double Clock=>Scheduler.ElapsedSeconds;
        private double BattleTime=>Math.Max(0,Clock-_started);

        protected override void OnStart()
        {
            _maxHp=(uint)(BossHealth==450000 || BossHealth==750000?BossHealth:600000);
            _seconds=CastSeconds==6 || CastSeconds==10?CastSeconds:8;
            _limit=TimeLimit>=120 && TimeLimit<=300?TimeLimit:150;
            _phase=StartPhase>=1 && StartPhase<=3?StartPhase:1;
            ConfigureTimeline();
            PositionParty(s=>Ring(s*Math.PI/4,4),Center);
            var def=Npcs.羊;
            def.MaxHp=_maxHp;
            _boss=Scene.SpawnEnemy(def,Center,(float)Math.PI,targetable:true);
            StartCombat(()=>{
                // Disable only the built-in decorative attack AI. Preserve
                // its mechanism movement, party combat state and boss enmity.
                for(int s=0;s<8;s++)
                {
                    if(s==Self)continue;
                    var actor=Scene.Party[s];
                    actor.ConfigureBehavior(new SimActorBehaviorOptions
                    {
                        AttackTarget=false, IdleRadius=0
                    });
                    _npc[s]=new NpcCombatState{Slot=s,Rotation=SimJobActions.For(actor.Job)};
                }
                _npcPrepared=true;
                _boss.SetPartyEnmity(100,50,10,10,15,15,15,15);
                _boss.FollowTopEnmity=EnmityFollowMode.FacingOnly;
                BeginTimeline();
                _maxHp=_boss.Entity.MaxHp;
                // A checkpoint changes current HP only, preserving the maximum.
                if(_phase>1)_boss.SetHp(_maxHp*(_phase==2?70u:35u)/100);
                _started=Clock;_running=true;
                _nextMechanic=Clock+4;
                _nextAuto=Clock+3;_nextStatus=Clock+15;
                foreach(var npc in _npc)
                    if(npc!=null)npc.Next=Clock+.5+npc.Slot*.18;
                Hint($"P{_phase} 节点{_cursor+1} 开战。训练敌方 HP {_boss.Entity.Hp:N0}/{_maxHp:N0}，"+
                    (DpsGate?$"{_limit} 秒狂暴。":"练习模式无狂暴，不要求击杀。"));
                Hint($"机制种子 {_seed}；脚本模式 {(RunMode==0?"血量门槛":RunMode==1?"顺序":"专项重复")}。");
                Hint("请选择符合游戏内实际职业的职能。MT/ST 可使用挑衅与退避；NPC模拟输出、治疗与复活可分别关闭。");
                Scheduler.ScheduleAfter(.25,Tick,"实战训练循环");
            });
        }

        internal override void OnPlayerAbility(PlayerActionResult result)
        {
            if(!CanSettle || !_boss.IsActive || !Alive(Self))return;
            if(result.Source.Id!=Scene.Party[Self].Id ||
               result.PrimaryAttackResolution!=PlayerAbilityResolution.Normal ||
               !result.DamagedTargets.Any(t=>t.Id==_boss.Id))return;
            if(result.IsAutoAttack)_autoHits++;else _playerHits++;
            DamageBoss(result.IsAutoAttack?2000u:10000u,true);
        }

        // One scheduler owns both deadlines and phase changes. Excess damage is
        // discarded at a phase gate, not carried into the next phase.
        private uint Floor=>_phase==1?_maxHp*70/100:
            _phase==2?_maxHp*35/100:(!DpsGate || _checks[3]<RequiredChecks || _mechanic?1u:0u);

        private void DamageBoss(uint amount,bool fromPlayer)
        {
            if(!CanSettle || !_boss.IsActive || _boss.Entity.Hp==0)return;
            uint hp=_boss.Entity.Hp, floor=Floor;
            uint loss=_boss.TakeDamage(Math.Min(amount,hp>floor?hp-floor:0u));
            if(fromPlayer)_playerDamage+=loss;else _npcDamage+=loss;
            if(!DpsGate || _boss.Entity.Hp>floor)return;
            if(!_mechanic && _checks[_phase]>=RequiredChecks)
            {
                if(_phase<3)Advance();
                else if(_boss.Entity.Hp==0)Finish(true,"敌方已击败");
            }
            else if(!_gateNotified)
            {
                _gateNotified=true;
                Hint($"P{_phase} 已到达血量门槛，等待必要机制结算。");
            }
        }

        private void Advance(bool sequential=false)
        {
            if(!Active || _mechanic || _phase>=3)return;
            if(!sequential && (!DpsGate || _checks[_phase]<RequiredChecks || _boss.Entity.Hp>Floor))return;
            if(sequential && RunMode!=1)return;
            _phase++;_cursor=0;_required=_plan[_phase].Length;
            _gateNotified=false;
            _nextMechanic=Math.Max(_nextMechanic,Clock+2);
            Hint($"进入 P{_phase}，敌方 HP {_boss.Entity.Hp:N0}/{_maxHp:N0}；仇恨和全队血量连续保留。");
        }

        private void Tick()
        {
            if(!Active)return;
            ScanDeaths();
            if(!Enumerable.Range(0,8).Any(Alive)){Finish(false,"全队倒地");return;}
            if(DpsExpired){Enrage();return;}
            if(Clock>=_nextAuto)
            {
                _nextAuto=Clock+3;
                // Do not overwrite the boss's current mechanic cast with an autoattack.
                if(!_mechanic)AutoAttack();
            }
            if(!Active)return;
            UpdateNpcCombat();
            if(!Active)return;
            if(Clock>=_nextStatus)
            {
                _nextStatus=Clock+15;
                Hint((DpsGate?$"剩余 {_limit-BattleTime:0} 秒":$"已练习 {BattleTime:0} 秒")+
                    $" | P{_phase} 节点{_cursor+1} | 敌方 HP {_boss.Entity.Hp:N0} | 本人累计 {_playerDamage:N0} | NPC累计 {_npcDamage:N0}");
            }
            if(!_mechanic && Clock>=_nextMechanic)StartMechanic();
            if(Active)Scheduler.ScheduleAfter(.25,Tick,"实战训练循环");
        }

        private int TopSlot()
        {
            var top=_boss.GetPartyEnmityOrder().FirstOrDefault();
            if(top!=null)
                for(int s=0;s<8;s++)if(Scene.Party[s]==top && Alive(s))return s;
            return Enumerable.Range(0,8).Where(Alive).DefaultIfEmpty(-1).First();
        }

        private void AutoAttack()
        {
            int s=TopSlot();
            if(s>=0)HitParty(new[]{s},8,false);
        }

        // The built-in SimJobActions provide action IDs and cast overrides.
        // No background damage tick exists: a successful hit is the only NPC
        // attack path into DamageBoss. Heals and raises take the same action slot.
        private void UpdateNpcCombat()
        {
            foreach(var state in _npc)
            {
                if(state==null || !CanSettle)continue;
                var actor=Scene.Party[state.Slot];
                if(!Alive(state.Slot))
                {
                    CancelNpc(state,true);
                    continue;
                }
                if(state.Kind!=NpcSkill.None)
                {
                    bool targetInvalid=state.Kind==NpcSkill.Raise?
                        state.Target<0 || Alive(state.Target) || !Scene.Party[state.Target].IsActive:
                        state.Kind==NpcSkill.Heal && !Alive(state.Target);
                    if(actor.IsMoving || actor.MovementLocked || targetInvalid)
                    {
                        CancelNpc(state,true);
                        continue;
                    }
                    if(state.Kind==NpcSkill.Raise)
                    {
                        // BeginCast is deliberately used for a dead target:
                        // automatic Cast refuses targets with zero HP.
                        if(Clock<state.CastEnds && !actor.HasPendingAction)
                            CancelNpc(state,true);
                        else if(Clock>=state.ResolveAt)
                            FinishRaise(state);
                    }
                    else if(Clock>state.CastEnds+1.0 && !actor.HasPendingAction)
                        CancelNpc(state,true); // no OnHit arrived (cancelled/invalid)
                    continue;
                }
                if(Clock<state.Next || actor.HasPendingAction || actor.Entity.CastingActionId!=0 ||
                   actor.MovementLocked)continue;
                bool healer=state.Slot==2 || state.Slot==3;
                // Critical patients first, then resurrection, then ordinary
                // group/single healing, finally damage if enabled.
                if(healer && !actor.IsMoving)
                {
                    if(NpcHealEnabled && TryHeal(state,true))continue;
                    if(NpcRaiseEnabled && TryRaise(state))continue;
                    if(NpcHealEnabled && TryHeal(state,false))continue;
                }
                if(NpcDamageEnabled)TryNpcAttack(state);
            }
        }

        private void CancelNpc(NpcCombatState state,bool interrupted)
        {
            if(state.Kind==NpcSkill.None)return;
            // Invalidates any callback already queued for this action.
            state.Token++;
            state.Kind=NpcSkill.None;
            state.Target=-1;
            state.Next=Math.Max(state.Next,Clock+.5);
            if(Scene.Party.Count>state.Slot && Scene.Party[state.Slot]?.IsActive==true)
                Scene.Party[state.Slot].StopCasting();
            if(interrupted)_interrupted++;
        }

        private void StopNpcCasts(bool interrupted=false)
        {
            if(!_npcPrepared)return;
            foreach(var state in _npc)
                if(state!=null)CancelNpc(state,interrupted);
        }

        private static bool TryActionRow(ActionDef action,out ActionRow row)
            => GameDataService.Instance.GetSheet<ActionRow>().TryGetRow(action.Id,out row);

        private static float HpRatio(SimActor actor)
            => actor.Entity.Hp/(float)Math.Max(1u,actor.Entity.MaxHp);

        private void TryNpcAttack(NpcCombatState state)
        {
            if(!CanSettle || !NpcDamageEnabled || !_boss.IsActive || _boss.Entity.Hp==0)return;
            var actor=Scene.Party[state.Slot];
            var rotation=state.Rotation;
            if(rotation==null || rotation.Loop.Length==0)return;
            float distance=Math.Max(0,Vector2.Distance(actor.Pos,_boss.Pos)-_boss.Entity.HitboxRadius);
            var step=rotation.Loop[state.Index%rotation.Loop.Length];
            var action=rotation.Melee && distance>3?rotation.DistantAction:step;
            if(actor.IsMoving && rotation.Caster)action=rotation.MovingAction;
            if(action.Id==0 || !TryActionRow(action,out var row))return;
            var range=row.Range>=0?row.Range:rotation.Melee?3:25;
            if(distance>range)return;
            float duration=action.CastTimeOverride??SimActor.CastDuration(row.Cast100ms);
            if(duration>0 && actor.IsMoving)return;
            uint budget=state.Slot<2?800u:state.Slot<4?500u:1600u;
            // If the action is instant, Execute returns the real hit list.
            // For read bars, Cast.OnHit runs only when the native cast settles.
            Action<ActionResult> onHit=result=>{
                if(CanSettle && NpcDamageEnabled && Alive(state.Slot) &&
                   result.HitActors.Contains(_boss))
                {
                    _npcHits++;
                    DamageBoss(budget,false);
                }
            };
            StartNpcAction(state,action,_boss,NpcSkill.Attack,-1,duration,3,onHit,
                allowMoving:duration==0);
            if(action.Id==step.Id)state.Index=(state.Index+1)%rotation.Loop.Length;
        }

        private static (uint Single,uint Group,uint Raise) HealerActions(Job job)
        {
            switch(job)
            {
                case Job.WHM:case Job.CNJ:return (120u,124u,125u);
                case Job.SCH:return (190u,186u,173u);
                case Job.AST:return (3594u,3600u,3603u);
                case Job.SGE:return (24284u,24286u,24287u);
                default:return (0u,0u,0u);
            }
        }

        private bool TryHeal(NpcCombatState state,bool critical)
        {
            var healer=Scene.Party[state.Slot];
            var ids=HealerActions(healer.Job);
            if(ids.Single==0)return false;
            float threshold=critical ? .35f : .70f;
            int[] patients=Living()
                .Where(s=>HpRatio(Scene.Party[s])<threshold &&
                    Vector2.Distance(healer.Pos,Scene.Party[s].Pos)<=30 &&
                    !_npc.Any(other=>other!=null && other!=state &&
                        other.Kind==NpcSkill.Heal && other.Target==s))
                .OrderBy(s=>HpRatio(Scene.Party[s])).ToArray();
            if(patients.Length==0)return false;
            // A group heal only targets nearby living party members.
            var groupPatients=patients.Where(s=>Vector2.Distance(healer.Pos,Scene.Party[s].Pos)<=15).ToArray();
            bool group=groupPatients.Length>=3 && !critical &&
                !_npc.Any(other=>other!=null && other.Kind==NpcSkill.GroupHeal);
            int target=group?state.Slot:patients[0];
            var action=new ActionDef(group?ids.Group:ids.Single,
                targeting:group?ActionTargeting.Auto:ActionTargeting.Single);
            if(group)action.Area=ActionArea.Circle(15);
            if(!TryActionRow(action,out var row))return false;
            float duration=Math.Max(.8f,SimActor.CastDuration(row.Cast100ms));
            action=action.Duration(duration);
            StartNpcAction(state,action,Scene.Party[target],
                group?NpcSkill.GroupHeal:NpcSkill.Heal,target,duration,4,result=>{
                    if(!CanSettle || !NpcHealEnabled || !Alive(state.Slot))return;
                    bool restored=false;
                    foreach(var recipient in result.HitActors.Distinct())
                    {
                        if(recipient==null || !recipient.IsActive || recipient.Entity.Hp==0 ||
                           !Scene.Party.Contains(recipient))continue;
                        if(Vector2.Distance(healer.Pos,recipient.Pos)>(group?15:30))continue;
                        uint before=recipient.Entity.Hp;
                        PlayerActionRules.RestoreHp(recipient.Entity,
                            Math.Max(1u,recipient.Entity.MaxHp*(group?14u:18u)/100));
                        if(recipient.Entity.Hp>before)
                        {
                            _npcHealing+=recipient.Entity.Hp-before;
                            restored=true;
                        }
                    }
                    if(!restored)return;
                    _heals++;
                    if(group)_groupHeals++;
                    _host.LogSim($"{Roles[state.Slot]} 治疗技能 {action.Id} 结算（{(group?"群体":Roles[target])}）。");
                });
            return true;
        }

        // The default auto-cast interface owns cast display and action VFX.
        // OnHit callbacks only apply training values; never emit a second visual.
        private void StartNpcAction(NpcCombatState state,ActionDef action,SimActor target,
            NpcSkill kind,int targetSlot,float duration,double recast,Action<ActionResult> onHit,
            bool allowMoving=false)
        {
            var actor=Scene.Party[state.Slot];
            if(!CanSettle || !Alive(state.Slot) || actor.MovementLocked ||
                (actor.IsMoving && !allowMoving))return;
            state.Next=Clock+Math.Max(recast,duration+.5);
            state.Kind=kind;state.Target=targetSlot;state.CastEnds=Clock+duration;
            int token=++state.Token;

            void Resolve(ActionResult result)
            {
                if(token!=state.Token || state.Kind!=kind)return;
                state.Kind=NpcSkill.None;state.Target=-1;
                if(!CanSettle || !Alive(state.Slot) || actor.MovementLocked ||
                    (actor.IsMoving && !allowMoving))return;
                onHit(result);
            }
            if(duration<=0)
                Resolve(actor.Execute(action,target:target));
            else
            {
                actor.Cast(action,target:target).OnHit(Resolve);
                if(!actor.HasPendingAction)CancelNpc(state,true);
            }
        }

        private bool TryRaise(NpcCombatState state)
        {
            uint id=HealerActions(Scene.Party[state.Slot].Job).Raise;
            if(id==0)return false;
            var healer=Scene.Party[state.Slot];
            int dead=Enumerable.Range(0,8)
                .Where(s=>!Alive(s) && Scene.Party[s].IsActive && _deadSince[s]>=0 &&
                    Clock-_deadSince[s]>=3 &&
                    Vector2.Distance(healer.Pos,Scene.Party[s].Pos)<=30 &&
                    !_npc.Any(other=>other!=null && other.Kind==NpcSkill.Raise && other.Target==s))
                .OrderBy(s=>s==2||s==3?0:1).ThenBy(s=>_deadSince[s])
                .DefaultIfEmpty(-1).First();
            if(dead<0)return false;
            // Shortened 3.5 s training cast, not actual retail cast time.
            var action=new ActionDef(id,targeting:ActionTargeting.Single).Duration(3.5f);
            if(!TryActionRow(action,out _))return false;
            state.Action=action;state.Target=dead;state.Kind=NpcSkill.Raise;
            state.Token++;state.CastEnds=Clock+3.5;state.ResolveAt=Clock+3.8;
            state.Next=Clock+6;
            healer.BeginCast(action,target:Scene.Party[dead]);
            if(!healer.HasPendingAction){CancelNpc(state,true);return false;}
            _host.LogSim($"{Roles[state.Slot]} 开始读条复活 {Roles[dead]}。");
            return true;
        }

        private void FinishRaise(NpcCombatState state)
        {
            int dead=state.Target;
            var healer=Scene.Party[state.Slot];
            if(!CanSettle || !NpcRaiseEnabled || dead<0 || !Alive(state.Slot) ||
                healer.IsMoving || healer.MovementLocked || Alive(dead) ||
                !Scene.Party[dead].IsActive ||
                Vector2.Distance(healer.Pos,Scene.Party[dead].Pos)>30)
            {CancelNpc(state,true);return;}
            var target=Scene.Party[dead];
            state.Kind=NpcSkill.None;state.Target=-1;
            // Explicit targeted effect is needed because automatic Cast refuses
            // to resolve on a dead actor. Revive owns the native rise animation.
            healer.Execute(state.Action,target:target,hits:new[]{target});
            if(target.Revive(Math.Max(1u,target.Entity.MaxHp/4)))
            {
                _raises++;
                Hint($"{Roles[state.Slot]} 读条完成：复活 {Roles[dead]}（25% HP）。");
                ScanDeaths();
            }
        }

        private void ScanDeaths()
        {
            for(int s=0;s<8;s++)
            {
                if(Alive(s))
                {
                    if(_deadSince[s]>=0){_deadSince[s]=-1;Hint(Roles[s]+" 已恢复战斗。");}
                }
                else if(_deadSince[s]<0)
                {
                    _deadSince[s]=Clock;_deathsBySlot[s]++;
                    Hint(Roles[s]+" 倒地。");
                }
            }
        }

        private void ConfigureTimeline()
        {
            if(RunMode<0 || RunMode>2)throw new ArgumentException("无效训练模式。");
            int normalCast=CastSeconds==6 || CastSeconds==10?CastSeconds:8;
            int normalGap=GapSeconds>=2 && GapSeconds<=20?GapSeconds:3;
            string[] texts={null,Phase1Script,Phase2Script,Phase3Script};
            for(int p=1;p<=3;p++)
            {
                _plan[p]=ParsePhase(texts[p],p,normalCast,normalGap);
                _occurrences[p]=new int[_plan[p].Length];
                _host.LogSim($"P{p} 时间轴：{string.Join(", ",_plan[p].Select(node=>node.ToString()))}");
            }
            _cursor=StartStep-1;
            if(_cursor<0 || _cursor>=_plan[_phase].Length)
                throw new ArgumentException($"P{_phase} 只有 {_plan[_phase].Length} 个节点，起始节点 {StartStep} 无效。");
            _required=_plan[_phase].Length-_cursor;
            _practiceLimit=Math.Max(1,Math.Min(10,RepeatCount));
            _seed=MechanicSeed>0?MechanicSeed:Random.Next(1,1000000);
            // Estimates are advisory, not a restriction. HP-gated mode can
            // still run a longer script and enrage normally.
            if(DpsGate)
            {
                double minimum=4;
                for(int p=_phase;p<=3;p++)
                    foreach(var node in _plan[p].Skip(p==_phase?_cursor:0))
                        minimum+=node.Cast+.3+node.Gap;
                minimum-=_plan[3][_plan[3].Length-1].Gap;
                if(minimum>_limit)_host.LogWarning($"时间轴名义长度约 {minimum:0.0} 秒，超过当前狂暴设置；可调长时间或使用顺序练习。");
            }
        }

        private static TrainingStep[] ParsePhase(string text,int phase,int defaultCast,int defaultGap)
        {
            if(string.IsNullOrWhiteSpace(text) || text.Length>512)
                throw new ArgumentException($"P{phase} 时间轴为空或超过512字符。");
            var tokens=text.Replace('，',',').Replace('：',':').Split(',');
            if(tokens.Length>12)
                throw new ArgumentException($"P{phase} 最多12个机制节点。");
            var steps=new List<TrainingStep>(tokens.Length);
            for(int i=0;i<tokens.Length;i++)
            {
                var parts=tokens[i].Split(':').Select(part=>part.Trim()).ToArray();
                if(parts.Length>3 || !Catalog.TryGetValue(parts[0],out var module))
                    throw new ArgumentException($"P{phase} 节点{i+1} 无效：“{tokens[i]}”。只接受名称:读条秒:间隔秒。");
                int cast=defaultCast,gap=defaultGap;
                if(parts.Length>=2 && (!int.TryParse(parts[1],out cast) || cast<6 || cast>20))
                    throw new ArgumentException($"P{phase} 节点{i+1} 读条必须为6至20秒整数。");
                if(parts.Length==3 && (!int.TryParse(parts[2],out gap) || gap<2 || gap>20))
                    throw new ArgumentException($"P{phase} 节点{i+1} 间隔必须为2至20秒整数。");
                steps.Add(new TrainingStep(module,cast,gap));
            }
            return steps.ToArray();
        }

        // Separate draw for every phase/node/occurrence. Replaying a checkpoint
        // with the same seed yields the same first assignment as full combat,
        // regardless of previously executed nodes or NPC behaviour.
        private int NodeSeed(int phase,int index,int occurrence)
        {
            unchecked
            {
                return (_seed*397)^(phase*104729)^((index+1)*7919)^(occurrence*65537);
            }
        }

        private void StartMechanic()
        {
            if(!CanSettle)return;
            _currentStep=_plan[_phase][_cursor];
            int occurrence=_occurrences[_phase][_cursor]++;
            if(RunMode==2 && SameRepeatSeed)occurrence=0;
            int localSeed=NodeSeed(_phase,_cursor,occurrence);
            _moduleRandom=new Random(localSeed);
            _seconds=_currentStep.Cast;
            _lastSelfOk=_lastTeamOk=false;
            _mechanic=true;
            Hint($"P{_phase} · 节点{_cursor+1}/{_plan[_phase].Length} · {_currentStep.Module.Caption}"+
                $" | 读条 {_currentStep.Cast}s | 间隔 {_currentStep.Gap}s | 节点种子 {localSeed}。");
            _currentStep.Module.Run(this);
        }

        private void AfterNode()
        {
            if(!Active)return;
            _mechanic=false;
            _nextMechanic=Clock+_currentStep.Gap;
            ScanDeaths();
            if(!Enumerable.Range(0,8).Any(Alive)){Finish(false,"全队倒地");return;}
            if((FailureMode==1 && !_lastSelfOk)||(FailureMode==2 && !_lastTeamOk))
            {Finish(false,FailureMode==1?"严格模式：本人机制失误":"严格模式：队伍机制失误");return;}

            if(RunMode==2)
            {
                _practiceDone++;
                Hint($"专项进度 {_practiceDone}/{_practiceLimit}。");
                if(_practiceDone>=_practiceLimit)Finish(true,"指定节点重复练习已结束");
                // Cursor deliberately remains at selected node.
                return;
            }
            _cursor++;
            bool end=_cursor>=_plan[_phase].Length;
            if(end)_cursor=0;
            if(RunMode==1)
            {
                if(!end)return;
                if(_phase==3)Finish(true,"所选时间轴全部结算");
                else Advance(sequential:true);
                return;
            }
            // In full combat, repeat the phase's list only while waiting for HP.
            Advance();
        }

        private void QueueMechanic(string label,Action start,Action resolve,Action middle=null,Action icons=null)
        {
            int token=++_mechanicToken;
            var t=new SimTimeline();
            t.At(0,()=>{if(CanSettle && token==_mechanicToken){
                // Movement plans have priority over optional NPC casts.
                if(_currentStep.Module.MovesParty)StopNpcCasts(true);
                _boss.BeginCastUntargeted(Attack.Duration(_seconds));start();
            }},label+" 开始");
            if(middle!=null)t.At(2,()=>{if(CanSettle && token==_mechanicToken)middle();},label+" 换坦");
            // Native target icons self-expire. Display once roughly five seconds
            // before the hit rather than repeatedly stacking lock-on effects.
            if(icons!=null)t.At(Math.Max(0,_seconds-5),()=>{
                if(CanSettle && token==_mechanicToken)icons();
            },label+" 原生头标");
            t.At(_seconds,()=>{if(Active && token==_mechanicToken)ClearOmen();},label+" 清除危险预兆");
            t.At(_seconds+.3,()=>{
                if(!Active || token!=_mechanicToken)return;
                if(DpsExpired){Enrage();return;}
                resolve();
                ClearMechanicVisuals();
                if(!Active)return;
                AfterNode();
            },label+" 结算");
            Play(t);
        }

        private int[] Living()=>Enumerable.Range(0,8).Where(Alive).ToArray();
        private HashSet<int> Missing()=>new HashSet<int>(Enumerable.Range(0,8).Where(s=>!Alive(s)));
        private int[] InCircle(Vector2 center,float radius)=>Living()
            .Where(s=>Vector2.Distance(Scene.Party[s].Pos,center)<=radius).ToArray();
        private void RunAvoid(bool donut)
        {
            string label=$"P{_phase} "+(donut?"圆环":"圆形");
            QueueMechanic(label,()=>{
                Hint(label+(ShowHints?(donut?"：进入中心6米内，或远离12米。":"：离开中心6米。"):""));
                if(ShowGround)Omen(donut?"gl_sircle_2010bf":"general_1bf",Center,donut?12:6);
                MoveAll(s=>SimPosition.Ellipse(Ring(s*Math.PI/4,donut?3.6f:10),.12f),
                    (2,_seconds-.5),_seconds+1,urgent:true);
            },()=>{
                var wrong=Missing();
                var hits=Living().Where(s=>{
                    float d=Vector2.Distance(Scene.Party[s].Pos,Center);
                    return donut?d>=6 && d<=12:d<=6;
                }).ToArray();
                wrong.UnionWith(hits);HitParty(hits,30,false);Judge(label,wrong);
            });
        }

        private void RunTankSwap()
        {
            int original=-1,expected=-1;
            string label=$"P{_phase} 换坦重击";
            QueueMechanic(label,()=>{
                original=TopSlot();
                expected=original==0?1:0;
                Hint(label+(ShowHints?$"：当前一仇 {(original<0?"无":Roles[original])}，{Roles[expected]} 接仇，原坦可退避。":""));
            },()=>{
                int target=TopSlot();
                var wrong=Missing();
                if(target!=expected)
                {
                    if(expected>=0)wrong.Add(expected);
                    if(target>=0)wrong.Add(target);
                }
                if(target>=0)
                {
                    HitParty(new[]{target},45,false);
                    Hint($"重击实际目标：{Roles[target]}。");
                }
                Judge(label,wrong);
            },()=>{
                if(expected>=0 && expected!=Self && Alive(expected))
                {
                    Scene.Party[expected].Provoke(_boss);
                    if(original>=0 && original!=Self && original!=expected && Alive(original))
                        Scene.Party[original].Shirk(Scene.Party[expected]);
                }
            });
        }

        // Each permutation maps slot -> assignment number (0..7).
        private int[] Permutation(int[] slots)
        {
            int[] shuffled=(int[])slots.Clone();
            for(int i=shuffled.Length-1;i>0;i--)
            {
                int j=_moduleRandom.Next(i+1);
                int tmp=shuffled[i];shuffled[i]=shuffled[j];shuffled[j]=tmp;
            }
            return shuffled;
        }
        private int[] NumberBySlot(int[] ordered)
        {
            var result=new int[8];
            for(int n=0;n<ordered.Length;n++)result[ordered[n]]=n;
            return result;
        }
        private void MarkNumbers(int[] number)
        {
            int token=_mechanicToken;
            var t=new SimTimeline();
            for(int slot=0;slot<8;slot++)
            {
                int s=slot;
                t.At(.1+s*.08,()=>{
                    if(!CanSettle || token!=_mechanicToken || !Scene.Party[s].IsActive)return;
                    var marker=NumberMarks[number[s]];
                    try{Scene.Mark(marker,Scene.Party[s]);_ownedMarks.Add(marker);}
                    catch(Exception ex){_host.LogWarning("训练编号标记失败："+ex.Message);if(s==Self)Hint("本人编号："+(number[s]+1));}
                },"编号分工");
            }
            Play(t);
        }
        private void NativeIcon(int slot,uint icon)
        {
            if(!Alive(slot))return;
            try{Icon(slot,icon);}
            catch(Exception ex)
            {
                _host.LogWarning("原生机制头标失败："+ex.Message);
                Hint($"{Roles[slot]}：{(icon==StackIcon?"分摊点名":"分散点名")}（头标接口异常）。");
            }
        }
        private void ClearMechanicVisuals()
        {
            ClearOmen();
            foreach(var tether in _ownedTethers.ToArray())
                try{tether.Cancel();_ownedTethers.Remove(tether);}
                catch(Exception ex){_host.LogWarning("连线回收失败："+ex.Message);}
            foreach(var marker in _ownedMarks.ToArray())
                try{Scene.ClearMark(marker);_ownedMarks.Remove(marker);}
                catch(Exception ex){_host.LogWarning("编号回收失败："+ex.Message);}
            // ActorControl TargetIcon has no documented explicit clear.
            // Native one-shot lock-on effects fade by themselves.
        }

        private void RunSpread()
        {
            int[] order=Permutation(Enumerable.Range(0,8).ToArray());
            int[] number=NumberBySlot(order);
            string label=$"P{_phase} 随机八人分散";
            QueueMechanic(label,()=>{
                Hint(label+"：编号1-8依次对应 A/1/B/2/C/3/D/4，分散头标出现后保持4.5米以上间距。");
                if(ShowHints)Hint("本人分散位置："+WaymarkNames[number[Self]]);
                MarkNumbers(number);
                MoveAll(slot=>SimPosition.Ellipse(Ring(number[slot]*Math.PI/4,10),.12f),
                    (2,_seconds-.5),_seconds+1,urgent:true);
            },()=>{
                _spreadChecks++;
                var wrong=Missing();
                var live=Living();
                var pos=live.ToDictionary(slot=>slot,slot=>Scene.Party[slot].Pos);
                // Every marked living member receives its own targeted hit.
                // Only additional hits from nearby teammates are mistakes.
                var extra=new List<int[]>();
                foreach(int origin in live)
                {
                    int[] overlap=live.Where(s=>s!=origin &&
                        Vector2.Distance(pos[s],pos[origin])<=SpreadRadius).ToArray();
                    if(overlap.Length==0)continue;
                    wrong.Add(origin);wrong.UnionWith(overlap);extra.Add(overlap);
                }
                HitParty(live,10,false);
                foreach(var hit in extra)HitParty(hit,10,false);
                Judge(label,wrong);
            },icons:()=>{
                foreach(int slot in Living())NativeIcon(slot,SpreadIcon);
            });
        }

        private void RunStack(bool combined)
        {
            // Balanced random partition: two supports and two DPS per group.
            int[] support=Permutation(new[]{0,1,2,3}),dps=Permutation(new[]{4,5,6,7});
            int[][] groups={new[]{support[0],support[1],dps[0],dps[1]},
                            new[]{support[2],support[3],dps[2],dps[3]}};
            int[] number=NumberBySlot(groups.SelectMany(g=>g).ToArray());
            int[] carriers={groups[0][_moduleRandom.Next(4)],groups[1][_moduleRandom.Next(4)]};
            int axis=_moduleRandom.Next(2);
            double angle=axis*Math.PI/2;
            Vector2[] pads={Ring(angle,10),Ring(angle+Math.PI,10)};
            Vector2[] hazards=combined?new[]{Ring(angle+Math.PI/2,5),Ring(angle-Math.PI/2,5)}:
                Array.Empty<Vector2>();
            string label=$"P{_phase} "+(combined?"分摊＋双圈":"随机双组分摊");
            string first=WaymarkNames[axis*2],second=WaymarkNames[axis*2+4];
            QueueMechanic(label,()=>{
                Hint($"{label}：1-4号去 {first}，5-8号去 {second}。跟随原生分摊箭头集合。");
                if(combined)Hint("同时躲开两个橙色危险圆；分摊箭头不是危险圈。");
                if(ShowHints)Hint($"本人去 {(number[Self]<4?first:second)}；分摊目标 {Roles[carriers[0]]}/{Roles[carriers[1]]}。"+
                    (carriers.Contains(Self)?" 本人被点名，请把标记带到指定位置。":""));
                MarkNumbers(number);
                // Only hostile circles use the orange ground omen.
                if(ShowGround)foreach(var hazard in hazards)Omen("general_1bf",hazard,HazardRadius);
                MoveAll(slot=>{
                    int group=number[slot]/4;
                    Vector2 offset=slot==carriers[group]?Vector2.Zero:
                        new Vector2(number[slot]%2==0?-.85f:.85f,number[slot]%4<2?-.85f:.85f);
                    return SimPosition.Ellipse(pads[group]+offset,.12f);
                },(2,_seconds-.5),_seconds+1,urgent:true);
            },()=>{
                _stackChecks++;
                if(combined)_hazardChecks++;
                var live=Living();var wrong=Missing();
                var pos=live.ToDictionary(slot=>slot,slot=>Scene.Party[slot].Pos);
                // Snapshot both live target-centered groups and all hazards
                // before reducing anybody's HP.
                var actual=new int[2][];
                for(int g=0;g<2;g++)
                {
                    int leader=carriers[g];
                    actual[g]=pos.ContainsKey(leader)?
                        live.Where(slot=>Vector2.Distance(pos[slot],pos[leader])<=StackRadius).ToArray():
                        Array.Empty<int>();
                    wrong.UnionWith(groups[g].Except(actual[g]));
                    wrong.UnionWith(actual[g].Except(groups[g]));
                    Hint($"{(g==0?first:second)} 组实际分摊 {actual[g].Length}/4 人，目标 {Roles[leader]}。");
                }
                int[][] danger=hazards.Select(h=>live.Where(slot=>
                    Vector2.Distance(pos[slot],h)<=HazardRadius).ToArray()).ToArray();
                foreach(var hits in danger)wrong.UnionWith(hits);
                // Do not damage somebody for merely missing a stack. The pool
                // is shared among actual occupants of that marked target.
                foreach(var hits in actual)
                    if(hits.Length>0)HitParty(hits,60.0/hits.Length,false);
                foreach(var hits in danger)HitParty(hits,30,false);
                Judge(label,wrong);
            },icons:()=>{
                foreach(int carrier in carriers)NativeIcon(carrier,StackIcon);
            });
        }

        private static Vector2[] SafePairPoints(Vector2[] hazards)
        {
            var result=new List<Vector2>();
            // Select opposite positions in pairs. Each endpoint remains
            // outside BOTH dangerous circles by a fixed clearance.
            foreach(int i in new[]{0,2,4,6,1,3,5,7})
            {
                var a=Ring(i*Math.PI/8,10);var b=Ring(i*Math.PI/8+Math.PI,10);
                if(hazards.Any(h=>Vector2.Distance(a,h)<=HazardRadius+.7f ||
                    Vector2.Distance(b,h)<=HazardRadius+.7f))continue;
                result.Add(a);result.Add(b);
                if(result.Count==8)return result.ToArray();
            }
            throw new InvalidOperationException("无法为训练连线分配安全位置。");
        }

        private void RunLinkedCircles()
        {
            double angle=_moduleRandom.Next(8)*Math.PI/4;
            Vector2[] hazards={Ring(angle,5),Ring(angle+Math.PI,5)};
            int[] order=Permutation(Enumerable.Range(0,8).ToArray());
            int[] number=NumberBySlot(order);
            Vector2[] safe=SafePairPoints(hazards);
            string label=$"P{_phase} 随机连线＋双圈";
            QueueMechanic(label,()=>{
                Hint(label+"：1-2、3-4、5-6、7-8为搭档，距离至少12米，同时躲避双圈。");
                if(ShowHints)
                {
                    var d=safe[number[Self]]-Center;
                    Hint($"本人搭档：{Roles[order[number[Self]^1]]}；推荐安全点 X {d.X:0.0} / Y {d.Y:0.0}（相对中心，东/南为正）。");
                }
                MarkNumbers(number);
                for(int pair=0;pair<4;pair++)
                {
                    int a=order[pair*2],b=order[pair*2+1];
                    if(!Alive(a)||!Alive(b))continue;
                    try{_ownedTethers.Add(Scene.Party[a].DynamicTetherTo(Scene.Party[b],1u,2u,LinkMin));}
                    catch(Exception ex)
                    {
                        _host.LogWarning("原生训练连线失败："+ex.Message);
                        try{Scene.Party[a].CancelTether();}catch(Exception err){_host.LogWarning("连线回收失败："+err.Message);}
                    }
                }
                if(ShowGround)foreach(var hazard in hazards)Omen("general_1bf",hazard,HazardRadius);
                MoveAll(slot=>SimPosition.Ellipse(safe[number[slot]],.12f),
                    (2,_seconds-.5),_seconds+1,urgent:true);
            },()=>{
                _linkChecks++;_hazardChecks++;
                var live=Living();var wrong=Missing();var linkWrong=new HashSet<int>();
                var pos=live.ToDictionary(slot=>slot,slot=>Scene.Party[slot].Pos);
                for(int pair=0;pair<4;pair++)
                {
                    int a=order[pair*2],b=order[pair*2+1];
                    if(!pos.ContainsKey(a)||!pos.ContainsKey(b)||Vector2.Distance(pos[a],pos[b])<LinkMin)
                    {linkWrong.Add(a);linkWrong.Add(b);}
                }
                var danger=hazards.Select(h=>live.Where(slot=>
                    Vector2.Distance(pos[slot],h)<=HazardRadius).ToArray()).ToArray();
                wrong.UnionWith(linkWrong);
                foreach(var hits in danger)wrong.UnionWith(hits);
                HitParty(live.Where(linkWrong.Contains).ToArray(),15,false);
                foreach(var hits in danger)HitParty(hits,30,false);
                Judge(label,wrong);
            });
        }

        private void Judge(string label,HashSet<int> wrong)
        {
            _checks[_phase]++;
            _lastSelfOk=!wrong.Contains(Self);
            _lastTeamOk=wrong.Count==0;
            if(_lastSelfOk)_selfPass[_phase]++;
            if(_lastTeamOk)_teamPass[_phase]++;
            var id=_currentStep.Module.Id;
            if(!_moduleScores.TryGetValue(id,out var score))
                _moduleScores[id]=score=new ModuleScore();
            score.Total++;if(_lastSelfOk)score.Self++;if(_lastTeamOk)score.Team++;
            if(!_lastTeamOk)Report(MechanicError.Rule(label,wrong,"危险区、分工错误、仇恨不符或队员倒地。").WithAttribution(wrong));
            Hint($"{label}：本人 {(wrong.Contains(Self)?"失误":"通过")}；全队 {(wrong.Count==0?"通过":"失误")}。");
        }

        // All damage is applied to actors belonging to this local simulation.
        // Retail shields/mitigation are NOT fully reproduced by this budget.
        private void HitParty(IEnumerable<int> slots,double percent,bool force)
        {
            var packets=new List<(Character Target,List<ActionEffect> Effects)>();
            var pending=new List<(SimActor Actor,uint Amount)>();
            foreach(int s in slots.Distinct())
            {
                if(!Alive(s))continue;
                var actor=Scene.Party[s];
                uint amount=force?actor.Entity.Hp:
                    (uint)Math.Max(1d,actor.Entity.MaxHp*percent/100);
                if(!force)
                {
                    if(actor.IsInvulnerable)amount=0;
                    else if(actor.Entity.HasStatus(1191u))amount=(uint)(amount*.8);
                }
                amount=Math.Min(amount,actor.Entity.Hp);
                var effects=new List<ActionEffect>();
                PlayerActionRules.AddDamage(effects,Attack.Id,weaponAttackType:3,amount:amount);
                packets.Add((actor.Entity,effects));pending.Add((actor,amount));
            }
            if(packets.Count==0)return;
            Scene.EntityManager.ResolveActionResults(_boss.Entity,null,packets[0].Target,
                Attack.Id,packets,animationLockOverride:0,positionOverride:_boss.Pos3D);
            foreach(var hit in pending)
                if(hit.Actor.IsActive)hit.Actor.TakeDamage(hit.Amount);
            ScanDeaths();
        }

        private void Omen(string name,Vector2 position,float radius)
        {
            try{VfxManager.ShowOmen(name,new Vector3(position,_boss.Pos3D.Z),0,
                new Vector3(radius,radius,1),_seconds,_omenOwner);}
            catch(Exception ex){_host.LogWarning("实战训练预兆失败："+ex.Message);}
        }
        private void ClearOmen()
        {
            try{VfxManager.Remove(_omenOwner);}
            catch(Exception ex){_host.LogWarning("实战训练清理预兆失败："+ex.Message);}
        }
        private void Enrage()
        {
            if(!Active || !DpsGate)return;
            _enraging=true;_mechanicToken++;StopNpcCasts();ClearMechanicVisuals();
            Scene.SetCombatTarget(null);
            _boss.StopCasting();
            Hint("超时：3秒狂暴，停止输出判定。");
            _boss.BeginCastUntargeted(Attack.Duration(3));
            Scheduler.ScheduleAfter(3.3,()=>{
                if(_finished || !_running)return;
                HitParty(Living(),100,true);
                Finish(false,"限时输出未达标，狂暴团灭");
            },"狂暴结算");
        }

        private void Finish(bool victory,string reason)
        {
            if(_finished)return;
            _finished=true;_running=false;_victory=victory;
            _mechanicToken++;StopNpcCasts();
            ClearMechanicVisuals();
            if(_boss?.IsActive==true)
            {
                _boss.StopCasting();
                _boss.SetTargetable(false);
                _boss.FollowTopEnmity=EnmityFollowMode.Disabled;
            }
            ScanDeaths();
            double elapsed=Math.Max(.25,BattleTime);
            string outcome=victory?(DpsGate?"通关":"练习结束"):"失败";
            Hint($"{outcome}：{reason} | 用时 {elapsed:0.0} 秒 | 敌方剩余 HP {_boss.Entity.Hp:N0}");
            Hint($"复练种子：{_seed} | 起点 P{StartPhase}-{StartStep} | 模式 {RunMode} | 本人机制 {_selfPass.Sum()}/{_checks.Sum()} | 队伍机制 {_teamPass.Sum()}/{_checks.Sum()}。");
            Hint($"本人有效训练伤害 {_playerDamage:N0}，训练DPS {_playerDamage/elapsed:0}；技能命中 {_playerHits} 次，平A {_autoHits} 次。");
            Hint($"NPC训练伤害 {_npcDamage:N0}，训练DPS {_npcDamage/elapsed:0}；队伍训练DPS {(_playerDamage+_npcDamage)/elapsed:0}。");
            Hint($"本人倒地 {_deathsBySlot[Self]} 次；全队倒地 {_deathsBySlot.Sum()} 次；NPC有效攻击 {_npcHits} 次、治疗 {_heals} 次（群疗 {_groupHeals} 次）、复活 {_raises} 次、取消读条 {_interrupted} 次；有效治疗 {_npcHealing:N0}。");
            Hint($"机制结算次数：分摊 {_stackChecks}，分散 {_spreadChecks}，连线 {_linkChecks}，组合危险区 {_hazardChecks}。");
            for(int p=1;p<=3;p++)
                Hint($"P{p}：本人 {_selfPass[p]}/{_checks[p]}；全队 {_teamPass[p]}/{_checks[p]}。");
            foreach(var entry in _moduleScores.OrderBy(e=>e.Key))
                Hint($"模块 {entry.Key}：本人 {entry.Value.Self}/{entry.Value.Total}；全队 {entry.Value.Team}/{entry.Value.Total}。");
            Complete();
        }

        protected override void OnStop()
        {
            _running=false;_finished=true;_mechanicToken++;StopNpcCasts();ClearMechanicVisuals();
            // The simulation session owns and removes actors, marks and statuses.
            base.OnStop();
        }

        private void Hint(string message)
        {
            _host.LogSim(message);
            try{GameChat.SendEcho(message);}
            catch(Exception ex){_host.LogWarning("Combat Loop hint failed: "+ex.Message);}
        }
    }
}
