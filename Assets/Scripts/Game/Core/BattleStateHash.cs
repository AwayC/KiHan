using TrueSync;

namespace KiHan.Logic
{
    /// <summary>
    /// 逻辑状态哈希 (FNV-1a 64)：联机双端与服务器校验器逐帧比对，判定是否不同步。
    ///
    /// 只读逻辑状态，不修改世界、不分配内存；不使用 GetHashCode (跨进程 / 跨平台不稳定)。
    /// 定点数取原始值 (FP.RawValue)，字符串按长度 + UTF-16 码元，整数按小端字节序输入。
    /// 覆盖：帧号、下一个实体编号；对局阶段 / 阶段帧 / 回合 / 双方阵容下标 / 剩余帧 / 回合与整场结果；
    /// 按 EntityId 升序的全部角色与生成物：身份 (实体 / 角色 / 阵营 / 槽位)、位置与速度、血量、查克拉与技能 CD / 换段窗口、
    /// 当前动作与动画帧、受击状态及各计时、朝向、抓取 / 放逐关系、生成物寿命、Buff (id、剩余帧、层编号)。
    /// 新增影响逻辑结果的状态时同步加入这里，并递增 GameConfig.LOGIC_VERSION。
    /// </summary>
    public static class BattleStateHash
    {
        public const ulong OffsetBasis = 14695981039346656037UL;
        public const ulong Prime = 1099511628211UL;

        public static ulong Compute(BattleWorld world, BattleMatch match)
        {
            var h = new Fnv1a64(OffsetBasis);
            if (world == null) return h.Value;

            h.Add(world.FrameId);
            h.Add(world.NextEntityId);

            if (match != null)
            {
                h.Add(1);
                h.Add(match.LineupSize);
                h.Add((int)match.Phase);
                h.Add(match.PhaseTick);
                h.Add(match.Round);
                h.Add(match.RemainingTicks);
                h.Add(match.P1Index);
                h.Add(match.P2Index);
                h.Add((int)match.RoundResult);
                h.Add((int)match.EndReason);
                h.Add((int)match.Result);
            }
            else
            {
                h.Add(0);
            }

            var characters = world.Characters;
            h.Add(characters.Count);
            int previous = int.MinValue;
            for (int i = 0; i < characters.Count; i++)
            {
                CharacterObj cha = characters[i];
                // BattleWorld 按 EntityId 升序插入且 ID 唯一；顺序被破坏说明世界状态已损坏
                if (cha.EntityId <= previous) throw new System.InvalidOperationException($"[BattleStateHash] 角色未按 EntityId 升序: {previous} -> {cha.EntityId}");
                previous = cha.EntityId;
                AddCharacter(ref h, cha);
            }
            return h.Value;
        }

        private static void AddCharacter(ref Fnv1a64 h, CharacterObj cha)
        {
            h.Add(cha.EntityId);
            h.Add(cha.CharacterId);
            h.Add(cha.TeamId);
            h.Add(cha.InputSlot);

            h.Add(cha.motion.Position.x);
            h.Add(cha.motion.Position.y);
            h.Add(cha.motion.Position.z);
            h.Add(cha.motion.VelocityX);
            h.Add(cha.motion.VelocityY);
            h.Add(cha.motion.VelocityZ);
            h.Add(cha.motion.GravityScale);

            h.Add(cha.Hp);
            h.Add(cha.maxHp);
            h.Add(cha.IsDead);

            ActionController action = cha.action;
            if (action != null)
            {
                h.Add(action.CurrentAction.id);
                h.Add(action.ActionSerial);
                h.Add(action.FacingLeft);
                FrameAnimator anim = action.anim;
                if (anim != null)
                {
                    h.Add(anim.CurrentAnimKey);
                    h.Add(anim.ElapsedFrames);
                    h.Add(anim.CurrentStepIndex);
                    h.Add(anim.CurrentStepElapsedTicks);
                    h.Add(anim.Held);
                }
                else
                {
                    h.Add(-1);
                }
            }
            else
            {
                h.Add((string)null);
            }

            h.Add((int)cha.Hurt);
            h.Add(cha.StunTicks);
            h.Add(cha.LieTicks);
            h.Add(cha.InvincibleTicks);
            h.Add(cha.BanishTicks);
            h.Add(cha.IsPhantom);
            h.Add(cha.GrabbedBy != null ? cha.GrabbedBy.EntityId : -1);
            h.Add(cha.GrabTarget != null ? cha.GrabTarget.EntityId : -1);
            h.Add(cha.BanishedBy != null ? cha.BanishedBy.EntityId : -1);

            SkillController skills = cha.Skills;
            if (skills != null)
            {
                h.Add(skills.Count);
                h.Add(skills.Chakra);
                h.Add(skills.ChakraMax);
                h.Add(skills.CastingSkill);
                for (int s = 0; s < skills.Count; s++)
                {
                    h.Add(skills.GetCooldown(s));
                    h.Add(skills.GetWindow(s));
                }
            }
            else
            {
                h.Add(-1);
            }

            if (cha.Spawn != null)
            {
                h.Add(cha.Spawn.id);
                h.Add(cha.LifeTicks);
                h.Add(cha.Despawning);
                h.Add(cha.Owner != null ? cha.Owner.EntityId : -1);
                h.Add(cha.SourceSkill);
            }
            else
            {
                h.Add((string)null);
            }

            BuffController buffs = cha.Buffs;
            h.Add(buffs.Count);
            for (int b = 0; b < buffs.Count; b++)
            {
                BuffInstance buff = buffs[b];
                h.Add(buff.Info != null ? buff.Info.id : null);
                h.Add(buff.RemainingTicks);
                h.Add(buff.Serial);
            }
        }

        /// <summary>FNV-1a 64 累加器 (值类型，按引用传递)</summary>
        private struct Fnv1a64
        {
            public ulong Value;

            public Fnv1a64(ulong seed)
            {
                Value = seed;
            }

            private void Byte(byte b)
            {
                Value ^= b;
                Value *= Prime;
            }

            public void Add(int v) => Add(unchecked((uint)v));

            public void Add(uint v)
            {
                Byte((byte)v);
                Byte((byte)(v >> 8));
                Byte((byte)(v >> 16));
                Byte((byte)(v >> 24));
            }

            public void Add(long v)
            {
                ulong u = unchecked((ulong)v);
                Add((uint)u);
                Add((uint)(u >> 32));
            }

            public void Add(bool v) => Byte(v ? (byte)1 : (byte)0);

            public void Add(FP v) => Add(v.RawValue);

            /// <summary>null 与 "" 区分：null 记长度 -1</summary>
            public void Add(string s)
            {
                if (s == null)
                {
                    Add(-1);
                    return;
                }
                Add(s.Length);
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    Byte((byte)c);
                    Byte((byte)(c >> 8));
                }
            }
        }
    }
}
