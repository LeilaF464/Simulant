// SPDX-License-Identifier: GPL-3.0-only
// Independent original combat training extension for Simulant v0.6.1.0.
// The damage and NPC healing budgets are training values, not retail potencies.
using Simulant.Content.Training.EntityDefs;
using Simulant.Core;
using Simulant.Core.Entity;
using Simulant.Core.Environment;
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
    internal sealed class CombatLoopTraining : SimPresetBase<SimScene>
    {
        public override int TerritoryId => StrikingDummy.ArenaTerritoryId;
        public override string Name => "实战循环训练 V0.7 / Combat Loop";
        public override string Author => "Original training extension";
        public override DateTime LastUpdated => new DateTime(2026,12,27);
        public override PhaseData Phase => PhaseData.TerritoryDefaults;
        public override int Level => 100;
        public override string Description =>
            "原创连续战斗：本人技能命中扣除训练敌方血量，NPC持续输出与治疗，" +
            "仇恨换坦、死亡复活、血量阈值转阶段、限时狂暴。伤害为训练数值，非正式服职业倍率。";
        public override List<SimOptionBase> Options { get; } = new List<SimOptionBase>
        {
            Role8Option(),
            Choice(nameof(BossHealth),"训练敌方血量",600000,(450000,"450,000"),(600000,"600,000"),(750000,"750,000")),
            Choice(nameof(TimeLimit),"狂暴倒计时",120,(90,"90 秒"),(120,"120 秒"),(180,"180 秒")),
            Choice(nameof(CastSeconds),"机制读条",8,(6,"6 秒"),(8,"8 秒"),(10,"10 秒")),
            new CheckBoxOption(nameof(NpcDamageEnabled),"NPC训练输出",true),
            new CheckBoxOption(nameof(NpcHealEnabled),"NPC自动治疗",true),
            new CheckBoxOption(nameof(NpcRaiseEnabled),"NPC自动复活",true),
            new CheckBoxOption(nameof(ShowGround),"显示地面预兆",true),
            new CheckBoxOption(nameof(ShowHints),"显示机制提示",true)
        };
        public int BossHealth { get; set; }
        public int TimeLimit { get; set; }
        public int CastSeconds { get; set; }
        public bool NpcDamageEnabled { get; set; }
        public bool NpcHealEnabled { get; set; }
        public bool NpcRaiseEnabled { get; set; }
        public bool ShowGround { get; set; }
        public bool ShowHints { get; set; }

        private static readonly Vector2 Center=new Vector2(100,100);
        private static readonly ActionDef Attack=new ActionDef(0x9420);
        private readonly object _omenOwner=new object();
        private readonly double[] _deadSince=Enumerable.Repeat(-1d,8).ToArray();
        private readonly int[] _deathsBySlot=new int[8];
        private readonly int[] _checks=new int[4], _selfPass=new int[4], _teamPass=new int[4];
        private SimActor _boss;
        private uint _maxHp;
        private int _phase=1, _seconds, _limit, _playerHits, _autoHits, _raises, _heals;
        private ulong _playerDamage,_npcDamage;
        private double _started,_nextMechanic,_nextDamage,_nextAuto,_nextHeal,_nextRaise,_nextStatus;
        private bool _running,_finished,_enraging,_mechanic,_victory,_gateNotified;

        protected override bool KeepPlayerPosition=>true;
        protected override bool Passed=>_victory && Mistakes==0;
        protected override SimScene CreateScene(SimEntityManager entities)=>new SimScene(_host,entities);
        public override WaymarkLayout Waymarks
        {
            get
            {
                var layout=WaymarkLayout.Center(100,100);
                layout.At("A",0,-10);layout.At("B",10,0);
                layout.At("C",0,10);layout.At("D",-10,0);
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
            _limit=TimeLimit==90 || TimeLimit==180?TimeLimit:120;
            PositionParty(s=>Ring(s*Math.PI/4,4),Center);
            var def=Npcs.羊;
            def.MaxHp=_maxHp;
            _boss=Scene.SpawnEnemy(def,Center,(float)Math.PI,targetable:true);
            StartCombat(()=>{
                _boss.SetPartyEnmity(100,50,10,10,15,15,15,15);
                _boss.FollowTopEnmity=EnmityFollowMode.FacingOnly;
                BeginTimeline();
                _maxHp=_boss.Entity.MaxHp;
                _started=Clock;_running=true;
                _nextMechanic=Clock+4;_nextDamage=Clock+3;
                _nextAuto=Clock+3;_nextHeal=Clock+4;_nextStatus=Clock+15;
                _nextRaise=Clock+6;
                Hint($"P1 开战。训练敌方 HP {_maxHp:N0}，{_limit} 秒狂暴。技能直击 10000，平A 2000（训练值）。");
                Hint("请选择符合游戏内实际职业的职能。MT/ST 可使用挑衅与退避；NPC模拟输出、治疗与复活可分别关闭。");
                Scheduler.ScheduleAfter(.25,Tick,"实战训练循环");
            });
        }

        internal override void OnPlayerAbility(PlayerActionResult result)
        {
            if(!Active || BattleTime>=_limit || !_boss.IsActive || !Alive(Self))return;
            if(result.Source.Id!=Scene.Party[Self].Id ||
               result.PrimaryAttackResolution!=PlayerAbilityResolution.Normal ||
               !result.DamagedTargets.Any(t=>t.Id==_boss.Id))return;
            if(result.IsAutoAttack)_autoHits++;else _playerHits++;
            DamageBoss(result.IsAutoAttack?2000u:10000u,true);
        }

        // One scheduler owns both deadlines and phase changes. Excess damage is
        // discarded at a phase gate, not carried into the next phase.
        private int RequiredChecks=>_phase==2?2:1;
        private uint Floor=>_phase==1?_maxHp*70/100:
            _phase==2?_maxHp*35/100:_checks[3]<RequiredChecks || _mechanic?1u:0u;

        private void DamageBoss(uint amount,bool fromPlayer)
        {
            if(!Active || BattleTime>=_limit || !_boss.IsActive || _boss.Entity.Hp==0)return;
            uint hp=_boss.Entity.Hp, floor=Floor;
            uint loss=_boss.TakeDamage(Math.Min(amount,hp>floor?hp-floor:0u));
            if(fromPlayer)_playerDamage+=loss;else _npcDamage+=loss;
            if(_boss.Entity.Hp>floor)return;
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

        private void Advance()
        {
            if(!Active || _mechanic || _phase>=3 || _checks[_phase]<RequiredChecks ||
                _boss.Entity.Hp>Floor)return;
            _phase++;_gateNotified=false;_nextMechanic=Clock+2;
            Hint($"进入 P{_phase}，敌方 HP {_boss.Entity.Hp:N0}/{_maxHp:N0}；仇恨和全队血量连续保留。");
        }

        private void Tick()
        {
            if(!Active)return;
            ScanDeaths();
            if(!Enumerable.Range(0,8).Any(Alive)){Finish(false,"全队倒地");return;}
            if(BattleTime>=_limit){Enrage();return;}
            if(Clock>=_nextAuto)
            {
                _nextAuto=Clock+3;
                // Do not overwrite the boss's current mechanic cast with an autoattack.
                if(!_mechanic)AutoAttack();
            }
            if(!Active)return;
            if(Clock>=_nextHeal){_nextHeal=Clock+4;if(NpcHealEnabled)HealParty();}
            if(Clock>=_nextRaise){_nextRaise=Clock+2;if(NpcRaiseEnabled)RaiseParty();}
            if(Clock>=_nextDamage)
            {
                _nextDamage=Clock+3;
                if(NpcDamageEnabled)
                {
                    uint budget=0;
                    for(int s=0;s<8;s++)
                    {
                        if(s==Self || !Alive(s) || Vector2.Distance(Scene.Party[s].Pos,Center)>25)continue;
                        budget+=s<2?800u:s<4?500u:1600u;
                    }
                    DamageBoss(budget,false);
                }
            }
            if(!Active)return;
            if(Clock>=_nextStatus)
            {
                _nextStatus=Clock+15;
                Hint($"剩余 {_limit-BattleTime:0} 秒 | P{_phase} | 敌方 HP {_boss.Entity.Hp:N0} | 本人累计 {_playerDamage:N0} | NPC累计 {_npcDamage:N0}");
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

        private void HealParty()
        {
            // The native NPC combat AI plays job actions but does not calculate
            // healing or damage. This optional budget only updates health.
            for(int healer=2;healer<=3;healer++)
            {
                if(healer==Self || !Alive(healer))continue;
                int target=Enumerable.Range(0,8).Where(Alive)
                    .Where(s=>Scene.Party[s].Entity.Hp<(ulong)Scene.Party[s].Entity.MaxHp*70/100)
                    .OrderBy(s=>Scene.Party[s].Entity.Hp/(double)Math.Max(1u,Scene.Party[s].Entity.MaxHp))
                    .DefaultIfEmpty(-1).First();
                if(target<0)continue;
                var entity=Scene.Party[target].Entity;
                PlayerActionRules.RestoreHp(entity,Math.Max(1u,entity.MaxHp*18/100));
                _heals++;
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

        private void RaiseParty()
        {
            if(!Enumerable.Range(2,2).Any(s=>s!=Self && Alive(s)))return;
            int dead=Enumerable.Range(0,8)
                .Where(s=>!Alive(s) && Scene.Party[s].IsActive && _deadSince[s]>=0 && Clock-_deadSince[s]>=5)
                .OrderBy(s=>s>=2 && s<=3?0:1).ThenBy(s=>_deadSince[s]).DefaultIfEmpty(-1).First();
            if(dead<0)return;
            var actor=Scene.Party[dead];
            if(actor.Revive(Math.Max(1u,actor.Entity.MaxHp/4)))
            {
                _raises++;_nextRaise=Clock+6;
                Hint("NPC 自动复活 "+Roles[dead]+"（25% HP）。");
                ScanDeaths();
            }
        }

        private void StartMechanic()
        {
            if(!Active || BattleTime>=_limit)return;
            _mechanic=true;
            if(_phase==1)
            {
                bool donut=Random.Next(2)==0;
                RunAvoid(donut);
            }
            else if(_phase==2)
            {
                if(_checks[2]%2==0)RunTankSwap();
                else RunStack();
            }
            else RunDoubleCircle();
        }

        private void QueueMechanic(string label,Action start,Action resolve,Action middle=null)
        {
            var t=new SimTimeline();
            t.At(0,()=>{if(Active){_boss.BeginCastUntargeted(Attack.Duration(_seconds));start();}},label+" 开始");
            if(middle!=null)t.At(2,()=>{if(Active)middle();},label+" 换坦");
            t.At(_seconds,()=>{if(Active)ClearOmen();},label+" 清除预兆");
            t.At(_seconds+.3,()=>{
                if(!Active)return;
                if(BattleTime>=_limit){Enrage();return;}
                resolve();
                if(!Active)return;
                _mechanic=false;_nextMechanic=Clock+3;
                ScanDeaths();
                if(!Enumerable.Range(0,8).Any(Alive)){Finish(false,"全队倒地");return;}
                Advance();
            },label+" 结算");
            Play(t);
        }

        private int[] Living()=>Enumerable.Range(0,8).Where(Alive).ToArray();
        private HashSet<int> Missing()=>new HashSet<int>(Enumerable.Range(0,8).Where(s=>!Alive(s)));
        private int[] InCircle(Vector2 center,float radius)=>Living()
            .Where(s=>Vector2.Distance(Scene.Party[s].Pos,center)<=radius).ToArray();
        private void RunAvoid(bool donut)
        {
            string label=donut?"P1 圆环":"P1 圆形";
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
            QueueMechanic("P2 换坦重击",()=>{
                original=TopSlot();
                expected=original==0?1:0;
                Hint("P2 换坦重击"+(ShowHints?$"：当前一仇 {(original<0?"无":Roles[original])}，{Roles[expected]} 接仇，原坦可退避。":""));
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
                Judge("P2 换坦重击",wrong);
            },()=>{
                if(expected>=0 && expected!=Self && Alive(expected))
                {
                    Scene.Party[expected].Provoke(_boss);
                    if(original>=0 && original!=Self && original!=expected && Alive(original))
                        Scene.Party[original].Shirk(Scene.Party[expected]);
                }
            });
        }

        private void RunStack()
        {
            QueueMechanic("P2 双组分摊",()=>{
                Hint("P2 双组分摊"+(ShowHints?$"：MT/ST/H1/H2 去 A，D1-D4 去 C，本人去 {(Self<4?"A":"C")}。":""));
                if(ShowGround){Omen("general_1bf",Ring(0,10),3.4f);Omen("general_1bf",Ring(Math.PI,10),3.4f);}
                MoveAll(s=>SimPosition.Ellipse(Ring(s<4?0:Math.PI,10)+
                    new Vector2(s%2==0?-.85f:.85f,s%4<2?-.85f:.85f),.1f),
                    (2,_seconds-.5),_seconds+1,urgent:true);
            },()=>{
                var wrong=Missing();
                for(int g=0;g<2;g++)
                {
                    int[] expected=Enumerable.Range(g*4,4).ToArray();
                    int[] actual=InCircle(Ring(g*Math.PI,10),3.4f);
                    wrong.UnionWith(expected.Except(actual));wrong.UnionWith(actual.Except(expected));
                    // Only actual participants receive this group's shared damage.
                    if(actual.Length>0)HitParty(actual,60.0/actual.Length,false);
                }
                Judge("P2 双组分摊",wrong);
            });
        }

        private void RunDoubleCircle()
        {
            double angle=Random.Next(8)*Math.PI/4;
            Vector2[] centers={Ring(angle,5),Ring(angle+Math.PI,5)};
            var safe=Enumerable.Range(0,16).Select(i=>Ring(i*Math.PI/8,10))
                .Where(p=>centers.All(c=>Vector2.Distance(p,c)>6.7f)).ToArray();
            QueueMechanic("P3 重叠双圈",()=>{
                Hint("P3 重叠双圈"+(ShowHints?"：避开两个半径6米的圆形范围；重叠区受到两次伤害。":""));
                if(ShowGround)foreach(var c in centers)Omen("general_1bf",c,6);
                MoveAll(s=>SimPosition.Ellipse(safe[s%safe.Length],.1f),
                    (2,_seconds-.5),_seconds+1,urgent:true);
            },()=>{
                var wrong=Missing();
                // Snapshot both hit lists before applying either damage wave.
                var a=InCircle(centers[0],6);var b=InCircle(centers[1],6);
                wrong.UnionWith(a);wrong.UnionWith(b);
                HitParty(a,30,false);HitParty(b,30,false);
                Judge("P3 重叠双圈",wrong);
            });
        }

        private void Judge(string label,HashSet<int> wrong)
        {
            _checks[_phase]++;
            if(!wrong.Contains(Self))_selfPass[_phase]++;
            if(wrong.Count==0)_teamPass[_phase]++;
            else Report(MechanicError.Rule(label,wrong,"危险区、分工错误、仇恨不符或队员倒地。").WithAttribution(wrong));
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
            if(!Active)return;
            _enraging=true;ClearOmen();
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
            ClearOmen();
            if(_boss?.IsActive==true)
            {
                _boss.StopCasting();
                _boss.SetTargetable(false);
                _boss.FollowTopEnmity=EnmityFollowMode.Disabled;
            }
            ScanDeaths();
            double elapsed=Math.Max(.25,BattleTime);
            Hint($"{(victory?"通关":"失败")}：{reason} | 用时 {elapsed:0.0} 秒 | 敌方剩余 HP {_boss.Entity.Hp:N0}");
            Hint($"本人有效训练伤害 {_playerDamage:N0}，训练DPS {_playerDamage/elapsed:0}；技能命中 {_playerHits} 次，平A {_autoHits} 次。");
            Hint($"NPC训练伤害 {_npcDamage:N0}，训练DPS {_npcDamage/elapsed:0}；队伍训练DPS {(_playerDamage+_npcDamage)/elapsed:0}。");
            Hint($"本人倒地 {_deathsBySlot[Self]} 次；全队倒地 {_deathsBySlot.Sum()} 次；NPC自动治疗 {_heals} 次、复活 {_raises} 次。");
            for(int p=1;p<=3;p++)
                Hint($"P{p}：本人 {_selfPass[p]}/{_checks[p]}；全队 {_teamPass[p]}/{_checks[p]}。");
            Complete();
        }

        protected override void OnStop()
        {
            _running=false;_finished=true;ClearOmen();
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
