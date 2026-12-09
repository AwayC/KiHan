using UnityEngine;

namespace KiHan.View.Render
{
    /// <summary>
    /// 特效播放请求 (表现层内部数据，由逻辑事件如 HitEvent 转换而来)
    /// </summary>
    public struct EffectData
    {
        /// <summary>
        /// 资源地址 (Resources 相对路径) 或 EffectManager 预加载时登记的别名
        /// </summary>
        public string EffectName;

        /// <summary>
        /// 世界坐标 (已经过 BattleViewSpace 映射)；BindView 不为空时忽略
        /// </summary>
        public Vector3 WorldPos;

        /// <summary>
        /// 屏幕平面内的像素偏移 (面朝右为正，按朝向镜像)
        /// </summary>
        public Vector2 Offset;

        /// <summary>
        /// 是否朝左 (特效整体水平镜像)
        /// </summary>
        public bool IsFacingLeft;

        /// <summary>
        /// 不为空时挂到该角色的 Body 节点上，跟随角色位移与高度
        /// </summary>
        public ActorView BindView;

        /// <summary>
        /// 大于 0 时整个特效改到该图层 (特效叠加层 BattleViewSpace.EffectOverlayLayer)；为 0 时用预制体自身的图层
        /// </summary>
        public int Layer;

        /// <summary>
        /// 绕视线轴 (世界 Z) 的旋转角 (度)：抵消镜头旋转时为镜头当前的 roll，默认 0 (不旋转)
        /// </summary>
        public float Roll;

        /// <summary>
        /// 中段重复：特效时间轴 [RepeatFrom, RepeatTo) 秒这段共播 Repeat 遍 (延长最大状态，生成与消散各一次)；Repeat 小于 2 不重复
        /// </summary>
        public int Repeat;
        public float RepeatFrom;
        public float RepeatTo;
    }
}
