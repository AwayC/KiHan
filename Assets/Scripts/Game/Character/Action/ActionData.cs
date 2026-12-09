using System;
using System.Collections.Generic;
using TrueSync;
using KiHan.Math;
using UnityEngine;

namespace KiHan.Logic
{
    /// <summary>
    /// Action.json 反序列化专用顶层容器 DTO
    /// </summary>
    [Serializable]
    public class ActionDataContainer
    {
        public ActionData[] data;
    }

    /// <summary>
    /// 动作原始配置 DTO
    /// 关键定点数字段全量支持字符串声明 (如 "0.15", "0.08")，保证 100% 纯整型解析确定性
    /// </summary>
    [Serializable]
    public class ActionData
    {
        public string id;
        public string animKey;
        public string catalog;
        public CancelTag[] cancelTag;
        public BeCancelledTagData[] beCancelledTag;
        public TempBeCancelledTag[] tempBeCancelledTag;
        public ActionCommandData[] commands;
        public MoveInputAcceptanceData[] inputAcceptance;
        public string autoNextActionId;
        public bool keepPlayingAnim;
        public bool autoTerminate;
        public bool inverse;
        public string facing;
        public AttackData[] attacks;
        public AttackBoxTurnOnInfo[] attackPhase;
        public BeHitBoxTurnOnInfo[] defensePhase;
        public RootMotionSegmentData[] rootMotion;
        public int priority;
        public ActionChangeData onLand;
        public ArmorPhaseData[] armorPhase;

        [Tooltip("隐藏本体与脚下阴影的动画帧区间 (闭区间，如原版消失 → 瞬移 → 出现)")]
        public FrameRange[] hidden;

        [Tooltip("动作时间轴事件 (特效 / 生成物 / 镜头)")]
        public ActionEventData[] events;

        [Tooltip("受击中可以凭指令强制进入 (替身术)：忽略被取消窗口，进入后解除受击状态并进入起身无敌")]
        public bool breakHurt;

        [Tooltip("动作指令：按帧 / 命中 / 输入 / 离开触发，带变量条件 (跳转、变量、技能换段、命中记录)")]
        public ActionScriptData[] scripts;

        [Tooltip("浮空受击动作 (float) 专用：空中受击与触地弹起时从第几个切片步 (0 起) 开始播放")]
        public int airHitStep;

        /// <summary>
        /// 全局通用确定性字符串 -> FP 解析器 (纯整型位移，0 浮点乘除法)
        /// </summary>
        public static FP ParseFP(string strVal)
        {
            if (string.IsNullOrEmpty(strVal)) return FP.Zero;
            return FP.Parse(strVal);
        }

        /// <summary>
        /// 字符串 -> 枚举 (按名称解析，忽略大小写)，为空或无法识别时返回默认值
        /// </summary>
        public static T ParseEnum<T>(string strVal, T defaultValue) where T : struct
        {
            if (string.IsNullOrEmpty(strVal)) return defaultValue;
            return Enum.TryParse(strVal, true, out T result) ? result : defaultValue;
        }

        /// <summary>
        /// 转换为逻辑内核运行时纯定点数结构体 (100% 确定性转换，0 跨平台浮点误差)
        /// </summary>
        public ActionInfo ToRuntime()
        {
            ActionInfo info = new ActionInfo();
            info.id = id ?? string.Empty;
            info.animKey = animKey ?? string.Empty;
            info.catalog = catalog ?? string.Empty;
            info.cancelTag = cancelTag ?? Array.Empty<CancelTag>();
            info.tempBeCancelledTag = tempBeCancelledTag ?? Array.Empty<TempBeCancelledTag>();
            info.autoNextActionId = autoNextActionId ?? string.Empty;
            info.keepPlayingAnim = keepPlayingAnim;
            info.autoTerminate = autoTerminate;
            info.inverse = inverse;
            info.facing = facing ?? string.Empty;
            info.attackPhase = attackPhase ?? Array.Empty<AttackBoxTurnOnInfo>();
            info.defensePhase = defensePhase ?? Array.Empty<BeHitBoxTurnOnInfo>();
            if (rootMotion != null)
            {
                info.rootMotion = new RootMotionSegment[rootMotion.Length];
                for (int i = 0; i < rootMotion.Length; i++)
                {
                    info.rootMotion[i] = rootMotion[i].ToRuntime();
                }
            }
            else
            {
                info.rootMotion = Array.Empty<RootMotionSegment>();
            }
            info.priority = priority;
            info.onLand = onLand != null ? onLand.ToRuntime() : default;
            info.breakHurt = breakHurt;
            if (scripts != null)
            {
                if (scripts.Length > ActionController.MaxScriptsPerAction)
                {
                    Debug.LogError($"[ActionData] 动作 {id} 的指令超过 {ActionController.MaxScriptsPerAction} 条，超出部分的 hit / input 指令不会执行");
                }
                info.scripts = new ActionScript[scripts.Length];
                for (int i = 0; i < scripts.Length; i++)
                {
                    info.scripts[i] = scripts[i].ToRuntime();
                }
            }
            else
            {
                info.scripts = Array.Empty<ActionScript>();
            }
            info.airHitStep = airHitStep;

            if (events != null)
            {
                info.events = new ActionEventInfo[events.Length];
                for (int i = 0; i < events.Length; i++)
                {
                    info.events[i] = events[i].ToRuntime();
                }
            }
            else
            {
                info.events = Array.Empty<ActionEventInfo>();
            }

            info.hidden = hidden ?? Array.Empty<FrameRange>();
            if (armorPhase != null)
            {
                info.armorPhase = new ArmorPhaseInfo[armorPhase.Length];
                for (int i = 0; i < armorPhase.Length; i++)
                {
                    info.armorPhase[i] = armorPhase[i].ToRuntime();
                }
            }
            else
            {
                info.armorPhase = Array.Empty<ArmorPhaseInfo>();
            }

            // 1. 转换 BeCancelledTag
            if (beCancelledTag != null)
            {
                info.beCancelledTag = new BeCancelledTag[beCancelledTag.Length];
                for (int i = 0; i < beCancelledTag.Length; i++)
                {
                    info.beCancelledTag[i] = beCancelledTag[i].ToRuntime();
                }
            }
            else
            {
                info.beCancelledTag = Array.Empty<BeCancelledTag>();
            }

            // 2. 转换触发指令 (按键名 -> CommandKey，预输入时长 validInSec -> 逻辑帧)
            if (commands != null)
            {
                info.commands = new ActionCommand[commands.Length];
                for (int i = 0; i < commands.Length; i++)
                {
                    info.commands[i] = commands[i].ToRuntime();
                }
            }
            else
            {
                info.commands = Array.Empty<ActionCommand>();
            }

            // 3. 转换移动速度接受比率 (rate -> FP)
            if (inputAcceptance != null)
            {
                info.inputAcceptance = new MoveInputAcceptance[inputAcceptance.Length];
                for (int i = 0; i < inputAcceptance.Length; i++)
                {
                    info.inputAcceptance[i] = inputAcceptance[i].ToRuntime();
                }
            }
            else
            {
                info.inputAcceptance = Array.Empty<MoveInputAcceptance>();
            }

            // 4. 转换攻击数据 (全量时间字段通过字符串解析为 FP)
            if (attacks != null)
            {
                info.attacks = new AttackInfo[attacks.Length];
                for (int i = 0; i < attacks.Length; i++)
                {
                    info.attacks[i] = attacks[i].ToRuntime();
                }
            }
            else
            {
                info.attacks = Array.Empty<AttackInfo>();
            }

            return info;
        }
    }

    /// <summary>
    /// 被打断窗口配置 DTO
    /// </summary>
    [Serializable]
    public struct BeCancelledTagData
    {
        [Tooltip("允许被打断的动画帧区间 { x: 起始帧, y: 结束帧 }")]
        public FrameRange frameRange;
        public string[] cancelTag;
        public int priority;

        public BeCancelledTag ToRuntime()
        {
            return new BeCancelledTag
            {
                range = new Vector2Int(frameRange.x, frameRange.y),
                cancelTag = cancelTag ?? Array.Empty<string>(),
                priority = priority
            };
        }
    }

    /// <summary>
    /// 动作触发指令配置 DTO：press / hold / release 三组按键名 (CommandKey 名称，忽略大小写) 全部满足才成立
    /// 摇杆状态键 (Move / Up / Down / Forward / Backward) 只能写在 hold 中
    /// </summary>
    [Serializable]
    public struct ActionCommandData
    {
        [Tooltip("在预输入时长内按下过的按钮 (多个即同时按)，如 [\"Attack\"]")]
        public string[] press;

        [Tooltip("当前按住的按钮或摇杆状态，如 [\"Attack\"]、[\"Up\"]、[\"Move\"]")]
        public string[] hold;

        [Tooltip("在预输入时长内松开过的按钮，如 [\"Skill1\"]")]
        public string[] release;

        [Tooltip("press / release 的预输入时长 (字符串秒数，默认 \"0.2\")")]
        public string validInSec;

        public ActionCommand ToRuntime()
        {
            var cmd = new ActionCommand
            {
                press = ParseKeys(press, false),
                hold = ParseKeys(hold, true),
                release = ParseKeys(release, false),
                validTicks = GameConfig.SecondsToTicks(ActionData.ParseFP(validInSec))
            };
            if (cmd.press.Length + cmd.hold.Length + cmd.release.Length == 0)
            {
                Debug.LogError("[ActionData] 指令没有配置任何按键 (press / hold / release 均为空)");
            }
            return cmd;
        }

        /// <summary>
        /// 按键名称 -> CommandKey；无法识别或摇杆键写在 press / release 中时报错并记为 None (None 永远不满足，该指令不会误触发)
        /// </summary>
        private static CommandKey[] ParseKeys(string[] names, bool allowStick)
        {
            if (names == null || names.Length == 0) return Array.Empty<CommandKey>();
            var keys = new CommandKey[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                if (string.IsNullOrEmpty(name) || !Enum.TryParse(name.Trim(), true, out CommandKey key) || !Enum.IsDefined(typeof(CommandKey), key) || key == CommandKey.None)
                {
                    Debug.LogError($"[ActionData] 无法识别的按键名称: \"{name}\"，可选值: {string.Join(", ", Enum.GetNames(typeof(CommandKey)))}");
                    key = CommandKey.None;
                }
                else if (!allowStick && InputToCommand.IsStickKey(key))
                {
                    Debug.LogError($"[ActionData] 摇杆键 {key} 只能写在 hold 中");
                    key = CommandKey.None;
                }
                keys[i] = key;
            }
            return keys;
        }
    }

    /// <summary>
    /// 移动速度接受配置 DTO (采用字符串比率，如 "1.0", "0.5")
    /// </summary>
    [Serializable]
    public struct MoveInputAcceptanceData
    {
        public FrameRange range;

        [Tooltip("横向 (x) 移动速度接受率 (字符串，如 \"1\", \"0.5\")，留空为 0")]
        public string rateX;

        [Tooltip("纵深 (y) 移动速度接受率 (字符串，如 \"1\", \"0.5\")，留空为 0")]
        public string rateY;

        [Tooltip("区间内是否允许随摇杆左右转向")]
        public bool turn;

        public MoveInputAcceptance ToRuntime()
        {
            return new MoveInputAcceptance
            {
                range = new Vector2Int(range.x, range.y),
                rateX = ActionData.ParseFP(rateX),
                rateY = ActionData.ParseFP(rateY),
                turn = turn
            };
        }
    }

    /// <summary>
    /// 攻击数据配置 DTO (时间与倍率全量采用纯字符串配置)
    /// </summary>
    [Serializable]
    public struct AttackData
    {
        public int phase;

        [Tooltip("伤害或伤害倍率 (字符串，如 \"10.0\")")]
        public string attack;

        [Tooltip("地面僵直时长 (字符串秒数，如 \"0.3\")，留空表示不施加僵直")]
        public string hitStun;

        [Tooltip("地面僵直时的平推 (攻击者本地方向)")]
        public PushData push;

        [Tooltip("地面击飞 (配置即击飞，含挑起倒地目标)")]
        public LaunchData launch;

        [Tooltip("命中浮空目标时的速度，留空使用全局默认 (GameConfig.DefaultAirLaunch)")]
        public LaunchData air;

        [Tooltip("破霸等级：None / Skill / Super / KingKong")]
        public string armorBreak;

        [Tooltip("能否命中倒地目标 (扫地)")]
        public bool canHitLying;

        public GrabData grab;
        public SuctionData suction;

        [Tooltip("放逐时长 (字符串秒数)：命中即把目标送走 (隐藏、不可被命中、冻结)，主人的 recall 指令可提前召回 (回来时按本攻击的 launch 击飞，未配置时地面按 hitStun 僵直)；到时按 banishReturn 回来")]
        public string banish;

        [Tooltip("放逐到时 (没被 recall 召回) 回来：放逐者脚底 + offset (像素，x 面朝前方，y 高度) 处出现，按 launch 击飞 (留空用本攻击的 launch)")]
        public BanishReturnData banishReturn;

        public int canHitSameTarget;

        [Tooltip("连击同一目标的冷却间隔 (字符串秒数，如 \"1.0\")")]
        public string hitSameTargetDelay;

        public ActionChangeData selfActionChange;

        [Tooltip("地面受击动作 id (僵直 / 击飞 / 被抓)，留空使用默认受击动作")]
        public string hurtAction;

        public string[] tempBeCancelledTagTurnOn;

        public AttackInfo ToRuntime()
        {
            return new AttackInfo
            {
                phase = phase,
                attack = ActionData.ParseFP(attack),
                push = push.ToRuntime(),
                hitStun = ActionData.ParseFP(hitStun),
                launch = launch.ToRuntime(),
                air = air.ToRuntime(),
                armorBreak = ActionData.ParseEnum(armorBreak, ArmorLevel.None),
                canHitLying = canHitLying,
                grab = grab.ToRuntime(),
                suction = suction.ToRuntime(),
                banishTicks = GameConfig.SecondsToTicks(ActionData.ParseFP(banish)),
                banishReturn = banishReturn.ToRuntime(),
                canHitSameTarget = canHitSameTarget > 0 ? canHitSameTarget : 1,
                hitSameTargetDelay = ActionData.ParseFP(hitSameTargetDelay),
                selfActionChange = selfActionChange != null ? selfActionChange.ToRuntime() : default,
                hurtAction = hurtAction ?? string.Empty,
                tempBeCancelledTagTurnOn = tempBeCancelledTagTurnOn ?? Array.Empty<string>()
            };
        }
    }

    /// <summary>
    /// 放逐到时回来的配置 DTO：offset 像素 (x 放逐者面朝前方，y 高度)，launch 击飞速度 (留空用攻击的 launch)
    /// </summary>
    [Serializable]
    public struct BanishReturnData
    {
        public Vector2Int offset;
        public LaunchData launch;

        public BanishReturnInfo ToRuntime() => new BanishReturnInfo { offset = offset, launch = launch.ToRuntime() };
    }

    /// <summary>
    /// 平推配置 DTO：x 攻击者面朝方向前方, y 纵深 (视觉单位) (字符串，逻辑单位)，inSec 秒内按 tweenMethod 完成
    /// </summary>
    [Serializable]
    public struct PushData
    {
        public string x;
        public string y;

        [Tooltip("持续秒数 (字符串，如 \"0.15\")，留空表示不平推")]
        public string inSec;

        [Tooltip("缓动：Linear / Slowly，留空为 Linear")]
        public string tweenMethod;

        public MoveInfo ToRuntime()
        {
            return new MoveInfo
            {
                moveDistance = new FPVector3(ActionData.ParseFP(x), ActionData.ParseFP(y), FP.Zero),
                inSec = ActionData.ParseFP(inSec),
                tweenMethod = tweenMethod ?? string.Empty
            };
        }
    }

    /// <summary>
    /// 击飞速度配置 DTO：z 竖直初速度, x 攻击者面朝方向前方, y 纵深 (视觉单位) (字符串，单位/秒)；三项都留空表示未配置
    /// </summary>
    [Serializable]
    public struct LaunchData
    {
        public string z;
        public string x;
        public string y;

        public LaunchInfo ToRuntime()
        {
            return new LaunchInfo
            {
                enabled = !string.IsNullOrEmpty(z) || !string.IsNullOrEmpty(x) || !string.IsNullOrEmpty(y),
                z = ActionData.ParseFP(z),
                x = ActionData.ParseFP(x),
                y = ActionData.ParseFP(y)
            };
        }
    }

    /// <summary>
    /// 霸体区间配置 DTO (等级采用名称字符串，如 "Super")
    /// </summary>
    [Serializable]
    public struct ArmorPhaseData
    {
        [Tooltip("生效的动画帧区间 [x, y] (30fps 素材帧，闭区间)")]
        public FrameRange range;

        [Tooltip("霸体等级：None / Skill / Super / KingKong / Invincible")]
        public string level;

        public ArmorPhaseInfo ToRuntime()
        {
            return new ArmorPhaseInfo
            {
                range = range,
                level = ActionData.ParseEnum(level, ArmorLevel.None)
            };
        }
    }

    /// <summary>
    /// 抓取配置 DTO
    /// </summary>
    [Serializable]
    public struct GrabData
    {
        public bool enabled;

        [Tooltip("抓取锚点名称 (帧库 EffectAnchors)，留空使用 \"grab\"")]
        public string anchor;

        public ActionChangeData releaseActionChange;

        [Tooltip("被抓姿势：目标进入的动作、起始切片步 (0 起) 与是否定格；留空使用 hurtAction / grabbed")]
        public GrabPoseData pose;

        public GrabInfo ToRuntime()
        {
            return new GrabInfo
            {
                enabled = enabled,
                anchor = string.IsNullOrEmpty(anchor) ? GrabInfo.DefaultAnchor : anchor,
                releaseActionChange = releaseActionChange != null ? releaseActionChange.ToRuntime() : default,
                pose = new GrabPoseInfo { action = pose.action ?? string.Empty, step = pose.step, hold = pose.hold }
            };
        }
    }

    /// <summary>
    /// 被抓姿势配置 DTO
    /// </summary>
    [Serializable]
    public struct GrabPoseData
    {
        [Tooltip("目标进入的动作 id (如 float)")]
        public string action;

        [Tooltip("起始切片步 (0 起)")]
        public int step;

        [Tooltip("定格在该切片步，直到被释放或换姿势")]
        public bool hold;
    }

    /// <summary>
    /// 吸附配置 DTO
    /// </summary>
    [Serializable]
    public struct SuctionData
    {
        [Tooltip("吸附核心点本地偏移 (字符串，x 前方, y 纵深 (视觉单位))")]
        public string centerX;
        public string centerY;

        [Tooltip("拉扯速度 (字符串，单位/秒)")]
        public string speed;

        [Tooltip("持续时间 (字符串秒数)")]
        public string inSec;

        public SuctionInfo ToRuntime()
        {
            return new SuctionInfo
            {
                center = new FPVector3(ActionData.ParseFP(centerX), ActionData.ParseFP(centerY), FP.Zero),
                speed = ActionData.ParseFP(speed),
                inSec = ActionData.ParseFP(inSec)
            };
        }
    }

    /// <summary>
    /// RootMotion 分段配置 DTO (数值采用字符串，如 "0.6")
    /// </summary>
    [Serializable]
    public struct RootMotionSegmentData
    {
        [Tooltip("生效的动画帧区间 [x, y] (30fps 素材帧，闭区间)")]
        public FrameRange frameRange;

        [Tooltip("本段水平总位移 x (字符串，面朝方向前方为正)")]
        public string moveX;

        [Tooltip("本段水平总位移 y (字符串，纵深，视觉单位)")]
        public string moveY;

        [Tooltip("水平位移缓动：Linear / Slowly，留空为 Linear")]
        public string tweenMethod;

        [Tooltip("在 frameRange.x 帧设置的竖直速度 (字符串，单位/秒)，留空表示不设置")]
        public string velocityZ;

        [Tooltip("区间内附加的竖直加速度 (字符串，单位/秒²，向上为正)")]
        public string accelerationZ;

        [Tooltip("区间内下落时的重力倍率 (字符串，乘在角色重力上，只在竖直速度 ≤ 0 时生效，上升段按正常重力；如 \"0.5\" 滞空、\"2\" 速落)，留空表示 1")]
        public string fallGravityScale;

        [Tooltip("在 frameRange.x 帧把离地高度瞬间设为该值 (字符串，单位) 并清零竖直速度 (瞬移到空中 / 回到地面)，留空表示不设置")]
        public string positionZ;

        [Tooltip("在 frameRange.x 帧瞬移 (闪身)：沿 (blinkTurn 转身后的) 朝向移动 blinkX (字符串，单位)，留空表示不设置")]
        public string blinkX;

        [Tooltip("闪身前先转身 (原版 1028 dirValue = -1)")]
        public bool blinkTurn;

        [Tooltip("闪身以连招目标为基准：横向从目标位置起算、纵深对齐目标 (朝向不自动改变)；没有连招目标 (近 1 秒内命中过的敌人) 时整条跳过")]
        public bool blinkTarget;

        [Tooltip("在 frameRange.x 帧设置的水平惯性速度 x (字符串，单位/秒，面朝方向前方为正)，与 velocityY 都留空表示不设置")]
        public string velocityX;

        [Tooltip("在 frameRange.x 帧设置的水平惯性速度 y (字符串，单位/秒，纵深，视觉单位)")]
        public string velocityY;

        public RootMotionSegment ToRuntime()
        {
            return new RootMotionSegment
            {
                frameRange = frameRange,
                moveX = ActionData.ParseFP(moveX),
                moveY = ActionData.ParseFP(moveY),
                tweenMethod = tweenMethod ?? string.Empty,
                hasVelocityZ = !string.IsNullOrEmpty(velocityZ),
                velocityZ = ActionData.ParseFP(velocityZ),
                accelerationZ = ActionData.ParseFP(accelerationZ),
                hasFallGravityScale = !string.IsNullOrEmpty(fallGravityScale),
                fallGravityScale = ActionData.ParseFP(fallGravityScale),
                hasPositionZ = !string.IsNullOrEmpty(positionZ),
                positionZ = ActionData.ParseFP(positionZ),
                hasBlink = !string.IsNullOrEmpty(blinkX),
                blinkX = ActionData.ParseFP(blinkX),
                blinkTurn = blinkTurn,
                blinkTarget = blinkTarget,
                hasPlanarVelocity = !string.IsNullOrEmpty(velocityX) || !string.IsNullOrEmpty(velocityY),
                velocityX = ActionData.ParseFP(velocityX),
                velocityY = ActionData.ParseFP(velocityY)
            };
        }
    }

    /// <summary>
    /// 动作变化预约配置 DTO
    /// </summary>
    [Serializable]
    public class ActionChangeData
    {
        public int changeType;
        public string param;
        public int priority;
        public int fromFrame;

        [Tooltip("从当前动作的当前帧继续播放 (忽略 fromFrame)")]
        public bool keepFrame;

        public ActionChangeInfo ToRuntime()
        {
            return new ActionChangeInfo
            {
                changeType = (ActionChangeType)changeType,
                param = param ?? string.Empty,
                priority = priority,
                fromFrame = fromFrame,
                keepFrame = keepFrame
            };
        }
    }
}
