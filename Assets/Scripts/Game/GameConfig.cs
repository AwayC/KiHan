using TrueSync;

namespace KiHan.Logic
{
    public static class GameConfig
    {
        // ----------------- 逻辑层 (30 FPS 纯定点数确定性) -----------------
        public const int LOGIC_FPS = 30;

        /// <summary>
        /// 逻辑版本：任何会改变逻辑结果的改动 (同样的确认帧算出不同状态) 都必须递增。
        /// 联机进房 (2001) 时随数据包哈希一起上报，与服务器校验器加载的逻辑不一致时拒绝进房 (-3005)
        /// </summary>
        public const string LOGIC_VERSION = "1";

        /// <summary>
        /// 纯定点数单逻辑帧时长 (1 / 30 ≈ 0.0333333333 秒，Q32.32 精度，零累积漂移)
        /// </summary>
        public static readonly FP LOGIC_TICK_TIME_FP = FP.One / LOGIC_FPS;

        /// <summary>
        /// 表现层/平滑插值基准浮点时间 (保持兼容老版本与 View 层 Lerp 运算)
        /// 严格使用 1f / LOGIC_FPS，杜绝写死 0.033f 之类近似值导致的累积漂移
        /// </summary>
        public const float LOGIC_TICK_TIME = 1f / LOGIC_FPS;

        // ----------------- 渲染层 (60 FPS 自由帧率插值；逻辑与动画素材仍为 30 FPS) -----------------
        public const int RENDER_FPS = 60;
        public const float RENDER_TICK_TIME = 1f / RENDER_FPS;

        // 渲染帧与逻辑帧的比率 (只用于补帧显示，不参与逻辑或动画推进)
        public const int RENDER_LOGIC_RATIO = RENDER_FPS / LOGIC_FPS;

        // 动画素材帧率与逻辑帧率绑定，不随渲染补帧变化：每个逻辑帧仍精准推进 1 个 30fps 动画帧 (33.33ms)
        public const int ANIM_FPS = 30;
        public const float ANIM_TICK_TIME = 1f / ANIM_FPS;
        public const int ANIM_FRAMES_PER_TICK = ANIM_FPS / LOGIC_FPS;

        // ----------------- 判定盒像素单位换算 -----------------
        /// <summary>
        /// 判定盒/帧库像素 -> 逻辑单位 (100 像素 = 1 逻辑单位)
        /// </summary>
        public const int PIXELS_PER_UNIT = 100;

        public static FP PixelToUnit(int px) => FP.FromInt(px) / PIXELS_PER_UNIT;

        /// <summary>
        /// 定点数秒 -> 逻辑帧数 (向上取整，不足一帧按一帧计)
        /// </summary>
        public static int SecondsToTicks(FP seconds) => seconds > FP.Zero ? (int)FP.Ceiling(seconds * LOGIC_FPS) : 0;

        // ----------------- 战斗 -----------------
        /// <summary>
        /// 命中浮空目标的默认速度 (攻击未配置 air 时使用)：竖直 5、向前 1 (单位/秒)
        /// </summary>
        public static readonly LaunchInfo DefaultAirLaunch = new LaunchInfo { enabled = true, z = FP.Parse("5"), x = FP.Parse("1"), y = FP.Zero };
    }
}
