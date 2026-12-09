using System;
using TrueSync;
using KiHan.Math;
using UnityEngine;

namespace KiHan.Logic
{
    /// <summary>
    /// 动作事件类型
    /// - Spawn 影响逻辑：生成投射物 / 分身 (BattleWorld 在本帧末尾统一执行)
    /// - Effect / Camera 只通知表现层 (BattleWorld.ViewEvents)，不影响逻辑状态
    /// - StopEffect 只通知表现层：停止本角色具名 (instance) 的动作特效，instance 为 "*" 时停止本角色全部动作特效 (Buff 特效除外)
    /// - DetachEffect 只通知表现层：具名 (instance) 的动作特效停止跟随本角色，留在当前位置播完
    /// - Sound / Cinematic 只通知表现层
    /// - Afterimage 只通知表现层：在触发者身上留下残影 (当前帧精灵的淡出副本，可按间隔连续留)
    /// - Distort 只通知表现层：触发者身上罩一块折射网格 (虚化，原版 TwisterSwirl)，持续 duration 秒；duration 为 0 时立即结束
    /// - Buff / BuffRemoved 只出现在表现事件中 (Buff 添加 / 移除时播放 / 停止循环特效)；给角色加 Buff 用动作指令 addBuff
    /// </summary>
    public enum ActionEventType
    {
        Effect = 0,
        Spawn = 1,
        Camera = 2,
        Buff = 3,
        BuffRemoved = 4,
        Sound = 5,
        Cinematic = 6,
        StopEffect = 7,
        DetachEffect = 8,
        Afterimage = 9,
        Distort = 10,
    }

    /// <summary>Cinematic 事件的观看者 (按本机槽位过滤，表现层判断)</summary>
    public enum CinematicAudience { All = 0, Self = 1, Others = 2 }

    /// <summary>
    /// 动作时间轴上的事件 (运行时)
    /// 触发规则与判定盒一致：本逻辑帧处理过的动画帧 [TickFromFrame, TickToFrame) 覆盖 frame 时触发一次；
    /// 从中途帧切入动作时，之前帧的事件不补发；循环动作每轮重新触发
    /// </summary>
    [Serializable]
    public struct ActionEventInfo
    {
        public int frame;
        public ActionEventType type;

        /// <summary>
        /// Effect：特效 key (优先在本角色包资源表中查找，找不到按全局 Resources 路径加载)；Camera：镜头效果名 (见 CameraEffects)；
        /// Sound：音效 key (SoundCue 或 AudioClip，优先本角色包)；Cinematic：演出预制体 key (根节点带 PlayableDirector + Timeline)
        /// </summary>
        public string asset;

        /// <summary>
        /// Spawn：生成物 id (spawns.json)
        /// </summary>
        public string spawnId;

        /// <summary>
        /// 帧库锚点名称：为空时以脚底为原点；锚点在事件帧不存在时同样以脚底为原点
        /// </summary>
        public string anchor;

        /// <summary>
        /// 相对锚点的整数像素偏移 (x 前方，y 高度，随朝向镜像)
        /// </summary>
        public Vector2Int offset;

        /// <summary>
        /// Effect：前后层次 (世界 Z 偏移，单位；正值更远、画在触发者身后，负值更近；对应原版 1012 offsetDeep)，纯表现
        /// </summary>
        public FP depth;

        /// <summary>
        /// Effect：放在触发时的画面中心 + offset (像素，x 随朝向镜像)，不按角色位置；用于跟着镜头构图的大招演出层，纯表现
        /// </summary>
        public bool screen;

        /// <summary>
        /// Effect：生成时按当前镜头旋转反向转动特效，使其在画面上保持特效制作时的正立方向 (镜头 roll 中的大招演出用；之后不再随镜头旋转变化)，纯表现
        /// </summary>
        public bool upright;

        /// <summary>
        /// Effect：放在最上层 (特效叠加层，独立相机，画在场景与其他特效之上、界面之下)，不随战斗镜头的移动 / 缩放 / 旋转 / 晃动变化；
        /// 位置为画面中心 + offset (像素，x 随朝向镜像)，bind 时为触发者在画面上的位置 + offset (逐帧跟随)；对应原版 1088 屏幕叠加特效，纯表现
        /// </summary>
        public bool overlay;

        /// <summary>
        /// Effect overlay：叠加层相当于哪个镜头倍率下的画面 (正交尺寸倍率，1 为正常战斗取景，5 为拉远 5 倍)；特效按该倍率下的大小显示，默认 1
        /// </summary>
        public FP overlayZoom;

        /// <summary>
        /// Effect：挂到角色身上跟随移动 (指定锚点时逐帧跟随锚点)；为 false 时留在触发位置，不随角色移动
        /// Camera shot：镜头目标点跟随施法者移动
        /// </summary>
        public bool bind;

        /// <summary>
        /// Effect / Sound / Cinematic / Camera：角色切换到其他动作时立即停止 (如被打断时收回螺旋丸，镜头复位)
        /// </summary>
        public bool stopOnActionEnd;

        /// <summary>
        /// Effect：循环播放，不自动回收 (必须配合 stopOnActionEnd)
        /// </summary>
        public bool loop;

        /// <summary>
        /// Effect：播完不自动回收，也不随动作结束停止，一直保留直到角色离场或显式 StopEffect
        /// </summary>
        public bool persist;

        /// <summary>
        /// Effect：中段重复，特效时间轴 [repeatFrom, repeatTo) 秒这段共播 repeat 遍 (原版特效多是 生成 → 最大状态 → 消散，只延长中间)；
        /// 小于 2 或区间为空时不重复。特效的 Fx* 动画按重复后的时间轴采样，总时长顺延 (repeat - 1) × 段长
        /// </summary>
        public int repeat;
        public FP repeatFrom;
        public FP repeatTo;

        /// <summary>
        /// Effect：实例名 (同一角色内唯一，供 StopEffect 按名停止)；StopEffect：要停止的实例名，"*" 为全部动作特效
        /// </summary>
        public string instance;

        /// <summary>
        /// Cinematic / Camera：谁能看到 (All / Self / Others)
        /// </summary>
        public CinematicAudience audience;

        /// <summary>
        /// 使用 worldPos 作为事件位置 (配置了 worldPos 任一坐标时为 true)
        /// </summary>
        public bool useWorldPos;

        /// <summary>
        /// 指定的逻辑世界坐标 (x 横向, y 纵深, z 高度；不随朝向镜像，忽略 anchor / offset，不跟随角色)
        /// Effect / Spawn / Cinematic / Camera shot 在此位置生成
        /// </summary>
        public FPVector3 worldPos;

        /// <summary>
        /// Camera：指令参数 (见 CameraEffects)
        /// </summary>
        public CameraEventInfo camera;

        /// <summary>
        /// Afterimage：残影参数
        /// </summary>
        public AfterimageEventInfo afterimage;

        /// <summary>
        /// Distort：虚化扭曲参数
        /// </summary>
        public DistortEventInfo distort;
    }

    /// <summary>
    /// 动作事件配置 DTO (类型采用名称字符串，如 "Effect")
    /// </summary>
    [Serializable]
    public struct ActionEventData
    {
        public int frame;

        [Tooltip("Effect / Spawn / Camera / StopEffect / Sound / Cinematic")]
        public string type;

        public string asset;
        public string spawnId;
        public string anchor;
        public Vector2Int offset;

        [Tooltip("Effect：前后层次 (字符串，世界 Z 偏移单位；正值更远、画在触发者身后，负值更近)，留空为 0")]
        public string depth;

        [Tooltip("Effect：放在触发时的画面中心 + offset (x 随朝向镜像)，不按角色位置")]
        public bool screen;

        [Tooltip("Effect：生成时抵消当前镜头旋转，使特效在画面上保持制作时的方向 (镜头 roll 期间播放的演出特效)")]
        public bool upright;

        [Tooltip("Effect：放在最上层 (特效叠加层)，不随镜头移动 / 缩放 / 旋转 / 晃动；位置为画面中心 + offset，bind 时为触发者在画面上的位置 + offset")]
        public bool overlay;

        [Tooltip("Effect overlay：叠加层相当于哪个镜头倍率下的画面 (字符串，1 为正常取景，5 为拉远 5 倍)，留空为 1")]
        public string overlayZoom;
        public bool bind;
        public bool stopOnActionEnd;
        public bool loop;

        [Tooltip("Effect：播完不自动回收、不随动作结束停止，一直保留直到角色离场或显式 StopEffect")]
        public bool persist;

        [Tooltip("Effect：中段重复的遍数 (配合 repeatFrom / repeatTo，只重复特效时间轴的中间一段以延长最大状态)，留空不重复")]
        public int repeat;

        [Tooltip("Effect：中段重复的起点 (字符串秒数，特效自身时间轴)")]
        public string repeatFrom;

        [Tooltip("Effect：中段重复的终点 (字符串秒数，特效自身时间轴)")]
        public string repeatTo;

        [Tooltip("Effect：实例名 (供 StopEffect 停止)；StopEffect：要停止的实例名，\"*\" 为本角色全部动作特效")]
        public string instance;

        [Tooltip("Cinematic：All / Self / Others")]
        public string audience;

        [Tooltip("指定逻辑世界坐标生成 (x 横向, y 纵深, z 高度，字符串)：填任一坐标即生效，忽略 anchor / offset / bind")]
        public EventPositionData worldPos;

        [Tooltip("Camera：shot / shake / pulse / reset 的参数")]
        public CameraEventData camera;

        [Tooltip("Afterimage：残影参数")]
        public AfterimageEventData afterimage;

        [Tooltip("Distort：虚化扭曲参数")]
        public DistortEventData distort;

        public ActionEventInfo ToRuntime()
        {
            bool world = worldPos.IsSet;
            ActionEventType parsed = ActionData.ParseEnum(type, ActionEventType.Effect);
            if (parsed == ActionEventType.Buff || parsed == ActionEventType.BuffRemoved)
            {
                Debug.LogError($"[ActionData] 动作事件不能使用 {parsed} 类型 (第 {frame} 帧)：给角色加 Buff 改用动作指令 addBuff");
            }
            return new ActionEventInfo
            {
                frame = frame,
                type = parsed,
                asset = asset ?? string.Empty,
                spawnId = spawnId ?? string.Empty,
                anchor = anchor ?? string.Empty,
                offset = offset,
                depth = ActionData.ParseFP(depth),
                screen = screen,
                overlay = overlay,
                overlayZoom = ActionData.ParseFP(string.IsNullOrEmpty(overlayZoom) ? "1" : overlayZoom),
                bind = bind && !world,
                stopOnActionEnd = stopOnActionEnd || loop,
                loop = loop,
                persist = persist,
                repeat = repeat,
                repeatFrom = ActionData.ParseFP(repeatFrom),
                repeatTo = ActionData.ParseFP(repeatTo),
                upright = upright,
                instance = instance ?? string.Empty,
                audience = ActionData.ParseEnum(audience, CinematicAudience.All),
                useWorldPos = world,
                worldPos = world ? worldPos.ToRuntime() : FPVector3.zero,
                camera = camera.ToRuntime(asset),
                afterimage = afterimage.ToRuntime(),
                distort = distort.ToRuntime()
            };
        }
    }

    /// <summary>
    /// 残影参数 (运行时，纯表现)：每个残影复制触发者当前帧精灵，颜色 color 起始，
    /// 透明度每秒变化 alphaSpeed、缩放从 scale 起每秒变化 scaleSpeed，duration 秒后消失；
    /// interval > 0 时在 repeatSec 秒内每 interval 秒再留一个，最多 maxCount 个 (含第一个)
    /// </summary>
    [Serializable]
    public struct AfterimageEventInfo
    {
        public Color color;
        public FP scale;
        public FP scaleSpeed;
        public FP alphaSpeed;
        public FP duration;
        public FP interval;
        public FP repeatSec;
        public int maxCount;
    }

    /// <summary>
    /// 残影参数 DTO (定点数字符串，未填取默认)
    /// </summary>
    [Serializable]
    public struct AfterimageEventData
    {
        [Tooltip("起始颜色 (乘在精灵上，a 为起始透明度)，未填为白色不透明")]
        public Color color;

        [Tooltip("起始缩放 (相对角色，默认 1)")]
        public string scale;

        [Tooltip("缩放每秒变化量 (默认 0)")]
        public string scaleSpeed;

        [Tooltip("透明度每秒变化量 (默认 -3，约 0.33 秒淡完)")]
        public string alphaSpeed;

        [Tooltip("每个残影的存在时间 (秒，默认 0.2)")]
        public string duration;

        [Tooltip("连续残影的间隔 (秒)，留空或 0 只留一个")]
        public string interval;

        [Tooltip("连续残影的持续时间 (秒)")]
        public string repeatSec;

        [Tooltip("连续残影最多个数 (含第一个，默认不限)")]
        public int maxCount;

        public AfterimageEventInfo ToRuntime()
        {
            bool colorSet = color.r != 0f || color.g != 0f || color.b != 0f || color.a != 0f;
            return new AfterimageEventInfo
            {
                color = colorSet ? color : Color.white,
                scale = Fp(scale, "1"),
                scaleSpeed = Fp(scaleSpeed, "0"),
                alphaSpeed = Fp(alphaSpeed, "-3"),
                duration = Fp(duration, "0.2"),
                interval = Fp(interval, "0"),
                repeatSec = Fp(repeatSec, "0"),
                maxCount = maxCount > 0 ? maxCount : int.MaxValue
            };
        }

        private static FP Fp(string value, string fallback) => ActionData.ParseFP(string.IsNullOrEmpty(value) ? fallback : value);
    }

    /// <summary>
    /// 虚化参数 (运行时，纯表现，对应原版脚本 1162 TwisterSwirl / KHTwisterSwirlUnit)：每次跳变在身上随机摆 count 个椭圆折射块
    /// (中心横向在 ±width/2、纵向在脚底以上 0~height 内随机，块宽高在各自范围内随机，每块以 chance 概率出现)，
    /// 块内把后面的画面按噪声法线图偏移 strength (屏幕 UV) 画出，每秒跳变 frequency 次
    /// </summary>
    [Serializable]
    public struct DistortEventInfo
    {
        /// <summary>持续秒数；0 表示立即结束当前虚化</summary>
        public FP duration;
        /// <summary>块中心的横向随机范围 (逻辑单位，±width/2，原版 width)</summary>
        public FP width;
        /// <summary>块中心的纵向随机范围 (逻辑单位，脚底以上 0~height，原版 height)</summary>
        public FP height;
        /// <summary>折射块个数</summary>
        public int count;
        /// <summary>每次跳变每块出现的概率 (0~1)</summary>
        public FP chance;
        /// <summary>块宽的随机范围 (逻辑单位)</summary>
        public FP blobWidthMin;
        public FP blobWidthMax;
        /// <summary>块高的随机范围 (逻辑单位)</summary>
        public FP blobHeightMin;
        public FP blobHeightMax;
        /// <summary>折射强度 (屏幕 UV 偏移倍率，原版材质 0.02 × amplify 4)</summary>
        public FP strength;
        /// <summary>每秒随机跳变 (重摆全部块) 的次数</summary>
        public FP frequency;
        /// <summary>横向每逻辑单位的噪声周期数 (越小块内横向越平直)</summary>
        public FP densityX;
        /// <summary>纵向每逻辑单位的噪声周期数 (越小块内纵向越平直)</summary>
        public FP densityY;
    }

    /// <summary>
    /// 虚化参数 DTO (定点数字符串，未填取默认：位置范围取原版 1162 的 width / height，强度取原版 0.02 × amplify 4，其余按原版录像估计)
    /// </summary>
    [Serializable]
    public struct DistortEventData
    {
        [Tooltip("持续秒数 (默认 2)；\"0\" 立即结束当前虚化")]
        public string duration;

        [Tooltip("块中心的横向随机范围 (逻辑单位，±width/2，默认 0.4)")]
        public string width;

        [Tooltip("块中心的纵向随机范围 (逻辑单位，脚底以上 0~height，默认 2.43)")]
        public string height;

        [Tooltip("折射块个数 (默认 8)")]
        public string count;

        [Tooltip("每次跳变每块出现的概率 (0~1，默认 0.92)")]
        public string chance;

        [Tooltip("块宽随机范围下限 (逻辑单位，默认 0.445)")]
        public string blobWidthMin;

        [Tooltip("块宽随机范围上限 (逻辑单位，默认 1.568)")]
        public string blobWidthMax;

        [Tooltip("块高随机范围下限 (逻辑单位，默认 0.115)")]
        public string blobHeightMin;

        [Tooltip("块高随机范围上限 (逻辑单位，默认 0.464)")]
        public string blobHeightMax;

        [Tooltip("折射强度 (屏幕 UV 偏移倍率，默认 0.08)")]
        public string strength;

        [Tooltip("每秒随机跳变的次数 (默认 30)")]
        public string frequency;

        [Tooltip("横向每逻辑单位的噪声周期数 (默认 0.055，越小块内横向越平直)")]
        public string densityX;

        [Tooltip("纵向每逻辑单位的噪声周期数 (默认 0.13，越小块内纵向越平直)")]
        public string densityY;

        public DistortEventInfo ToRuntime()
        {
            return new DistortEventInfo
            {
                duration = Fp(duration, "2"),
                width = Fp(width, "0.4"),
                height = Fp(height, "2.43"),
                count = Fp(count, "8").AsInt(),
                chance = Fp(chance, "0.92"),
                blobWidthMin = Fp(blobWidthMin, "0.445"),
                blobWidthMax = Fp(blobWidthMax, "1.568"),
                blobHeightMin = Fp(blobHeightMin, "0.115"),
                blobHeightMax = Fp(blobHeightMax, "0.464"),
                strength = Fp(strength, "0.08"),
                frequency = Fp(frequency, "30"),
                densityX = Fp(densityX, "0.055"),
                densityY = Fp(densityY, "0.13")
            };
        }

        private static FP Fp(string value, string fallback) => ActionData.ParseFP(string.IsNullOrEmpty(value) ? fallback : value);
    }

    /// <summary>
    /// 事件的逻辑世界坐标 DTO (定点数字符串，缺省为 0；三项都为空表示未指定)
    /// </summary>
    [Serializable]
    public struct EventPositionData
    {
        [Tooltip("横向 (地图中心为 0)")]
        public string x;

        [Tooltip("纵深 (视觉单位，与角色位置的 y 一致)")]
        public string y;

        [Tooltip("高度 (离地)")]
        public string z;

        public bool IsSet => !string.IsNullOrEmpty(x) || !string.IsNullOrEmpty(y) || !string.IsNullOrEmpty(z);

        public FPVector3 ToRuntime() => new FPVector3(ActionData.ParseFP(x), ActionData.ParseFP(y), ActionData.ParseFP(z));
    }

    /// <summary>
    /// 逻辑 -> 表现层的动作事件通知 (纯数据，每帧清空，表现层逐帧消费)
    /// </summary>
    public struct ViewEvent
    {
        public ActionEventType Type;
        public int EntityId;

        /// <summary>
        /// 触发者的角色 ID (生成物为其主人角色)：表现层据此在对应角色包中解析 Asset key
        /// </summary>
        public int CharacterId;

        /// <summary>
        /// 触发时角色的动作序号 (ActionController.ActionSerial)，表现层据此判断动作是否已结束
        /// </summary>
        public int ActionSerial;

        public string Asset;
        public string Anchor;
        public Vector2Int Offset;

        /// <summary>
        /// Effect：前后层次 (世界 Z 偏移，正值更远)
        /// </summary>
        public FP Depth;

        /// <summary>
        /// Effect：放在画面中心 + Offset (见 ActionEventInfo.screen)
        /// </summary>
        public bool Screen;

        /// <summary>
        /// Effect：生成时抵消镜头旋转 (见 ActionEventInfo.upright)
        /// </summary>
        public bool Upright;

        /// <summary>
        /// Effect：放在最上层的特效叠加层 (见 ActionEventInfo.overlay)，OverlayZoom 为叠加层的镜头倍率
        /// </summary>
        public bool Overlay;
        public FP OverlayZoom;
        public bool Bind;
        public bool StopOnActionEnd;
        public bool Loop;
        public bool Persist;

        /// <summary>
        /// Effect：中段重复 (见 ActionEventInfo.repeat / repeatFrom / repeatTo)
        /// </summary>
        public int Repeat;
        public FP RepeatFrom;
        public FP RepeatTo;

        /// <summary>
        /// Effect：实例名；StopEffect：要停止的实例名 ("*" 为全部)
        /// </summary>
        public string Instance;
        public bool FacingLeft;

        /// <summary>
        /// Buff / BuffRemoved：角色内的 Buff 层编号
        /// </summary>
        public int BuffSerial;

        /// <summary>
        /// Buff：只在当前动画帧有 Anchor 锚点时显示 (BuffInfo.anchorOnly)
        /// </summary>
        public bool AnchorOnly;

        /// <summary>
        /// 触发时锚点 (含偏移) 的逻辑坐标 (x 横向, y 纵深, z 高度)，非跟随特效使用
        /// </summary>
        public FPVector3 Position;

        /// <summary>
        /// Cinematic / Camera：谁能看到
        /// </summary>
        public CinematicAudience Audience;

        /// <summary>
        /// 触发者主人的输入槽位 (生成物取主人)，Cinematic / Camera 据此按观看者过滤
        /// </summary>
        public int OwnerSlot;

        /// <summary>
        /// Camera：指令参数
        /// </summary>
        public CameraEventInfo Camera;

        /// <summary>
        /// Afterimage：残影参数
        /// </summary>
        public AfterimageEventInfo Afterimage;

        /// <summary>
        /// Distort：虚化扭曲参数
        /// </summary>
        public DistortEventInfo Distort;
    }
}
