using UnityEngine;

namespace KiHan.View.Effects
{
    /// <summary>
    /// 原版 FXMaker NcAttachPrefab (生成类型 Active) 的还原：节点下预先嵌套被引用特效的实例 (导入时生成，初始隐藏)，
    /// 延迟到时激活 (实例内的动画、粒子随 OnEnable 从头播放)；有重复间隔时每次重新激活同一实例 (原版每次新建实例，重叠部分不还原)，
    /// repeatCount 为 0 时无限重复；lifeTime > 0 时每次激活后到时隐藏
    /// </summary>
    public sealed class FxAttachPrefab : FxAnimatedBase
    {
        public GameObject instance;
        public float delay;
        public float repeatTime;
        public int repeatCount;
        public float lifeTime;

        /// <summary>
        /// 当前已激活的次序 (-1 为隐藏)；只在变化时切换实例激活状态
        /// </summary>
        private int _shot = -1;

        protected override void Restart()
        {
            _shot = -1;
            if (instance != null && instance.activeSelf) instance.SetActive(false);
        }

        protected override void Sample(float time)
        {
            if (instance == null) return;
            int shot = ShotAt(time);
            if (shot == _shot) return;
            _shot = shot;
            if (instance.activeSelf) instance.SetActive(false);
            if (shot >= 0) instance.SetActive(true);
        }

        /// <summary>
        /// 该时刻处于第几次激活 (-1 为未到延迟或本次已过 lifeTime)
        /// </summary>
        public int ShotAt(float time)
        {
            if (time < delay) return -1;
            float local = time - delay;
            int shot = 0;
            if (repeatTime > 0f)
            {
                shot = (int)(local / repeatTime);
                if (repeatCount > 0 && shot >= repeatCount) shot = repeatCount - 1;
                local -= shot * repeatTime;
            }
            return lifeTime > 0f && local >= lifeTime ? -1 : shot;
        }

        /// <summary>
        /// 该时刻实例自本次激活起经过的时间 (编辑器预览按它采样嵌套特效)
        /// </summary>
        public float LocalTime(float time)
        {
            int shot = Mathf.Max(0, ShotAt(time));
            return time - delay - shot * repeatTime;
        }
    }
}
