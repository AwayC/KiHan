using UnityEngine;

namespace KiHan.View.Effects
{
    /// <summary>
    /// 特效时间轴的中段重复 (挂在特效根节点，由 EffectView 每次播放时设置)：原版特效多是 生成 → 最大状态 → 消散，
    /// 延长时只重复中间 [From, To) 这段，共播 Count 遍，之后接着播消散。
    /// Fx* 动画按映射后的时间采样 (UV 滚动按真实时间连续推进)；粒子、Animator、Timeline 不受影响
    /// </summary>
    public sealed class FxTimeWarp : MonoBehaviour
    {
        public float From { get; private set; }
        public float To { get; private set; }
        public int Count { get; private set; } = 1;

        public bool Active => Count > 1 && To > From;

        /// <summary>
        /// 比原时间轴多出的秒数
        /// </summary>
        public float Extra => Active ? (Count - 1) * (To - From) : 0f;

        public void Set(float from, float to, int count)
        {
            From = from;
            To = to;
            Count = count;
        }

        /// <summary>
        /// 真实经过时间 -> 特效时间轴上的时间
        /// </summary>
        public float Map(float time)
        {
            if (!Active || time < From) return time;
            float length = To - From;
            float loopEnd = From + Count * length;
            if (time >= loopEnd) return time - (Count - 1) * length;
            return From + Mathf.Repeat(time - From, length);
        }
    }
}
