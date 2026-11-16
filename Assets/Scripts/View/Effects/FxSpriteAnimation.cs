using UnityEngine;

namespace KiHan.View.Effects
{
    /// <summary>
    /// 原版 FXMaker NcSpriteAnimation (平铺贴图) 的还原：贴图按 tiles 切成网格 (左上为第 0 帧，逐行)，按 fps 播放；延迟期间隐藏
    /// - frameCount ≤ 0 表示全部格子；startFrame 为起始格
    /// - 循环：从 loopStartFrame 起的 loopFrameCount 帧 (0 = 到末尾) 循环 loopingCount 次 (0 = 无限)，循环结束后播完剩余帧
    /// - 播放模式：0 顺序、1 倒序、2 往返 (3 随机 / 4 指定帧按顺序处理)
    /// 播完 (不循环或循环次数用完) 停在最后一帧，autoDestruct 则隐藏
    /// </summary>
    public sealed class FxSpriteAnimation : FxAnimatedBase
    {
        public float delay;
        public Vector2Int tiles = new Vector2Int(1, 1);
        public int startFrame;
        public int frameCount = 1;
        public float fps = 30f;
        public bool loop;
        public int loopStartFrame;
        public int loopFrameCount;

        [Tooltip("循环次数，0 为无限")]
        public int loopingCount;

        [Tooltip("0 顺序 / 1 倒序 / 2 往返")]
        public int playMode;

        public bool autoDestruct;

        protected override void Sample(float time)
        {
            FxRendererState state = State;
            if (state == null) return;

            float local = time - delay;
            if (local < 0f)
            {
                state.SelfHidden = true;
                return;
            }

            int tx = Mathf.Max(1, tiles.x), ty = Mathf.Max(1, tiles.y);
            int count = frameCount > 0 ? frameCount : tx * ty;
            int seq = Mathf.FloorToInt(local * fps);
            int total = playMode == 2 ? count * 2 - 1 : count;
            bool ended = false;
            int index;
            if (!loop && seq >= total)
            {
                // 原版播完后保留最后显示的那一帧
                ended = true;
                index = FrameOf(total - 1, count);
            }
            else if (loop && playMode == 0)
            {
                index = PartLoopIndex(seq, count, ref ended) % count;
            }
            else
            {
                index = FrameOf(seq, count);
            }
            state.SelfHidden = ended && autoDestruct;

            int frame = index + startFrame;
            int col = frame % tx;
            int row = (frame / tx) % ty;
            state.SpriteScale = new Vector2(1f / tx, 1f / ty);
            state.SpriteOffset = new Vector2((float)col / tx, 1f - (float)(row + 1) / ty);
        }

        private int FrameOf(int seq, int count)
        {
            switch (playMode)
            {
                case 1:
                    return count - seq % count - 1;
                case 2:
                    int period = count * 2 - (seq == 0 ? 1 : 2);
                    int i = period > 0 ? seq % period : 0;
                    return i >= count ? count - i % count - 2 : i;
                default:
                    return seq % count;
            }
        }

        /// <summary>
        /// 原版 GetPartLoopFrameIndex：循环区间之前照常播放，区间内按次数循环，次数用完后接着播剩余帧，超过末帧即结束
        /// </summary>
        private int PartLoopIndex(int seq, int count, ref bool ended)
        {
            int length = loopFrameCount > 0 ? loopFrameCount : count - loopStartFrame;
            if (length <= 0) return 0;
            if (seq < loopStartFrame) return seq;
            int inLoop = seq - loopStartFrame;
            int loops = inLoop / length;
            if (loopingCount == 0 || loops < loopingCount) return inLoop % length + loopStartFrame;
            int index = inLoop - length * (loopingCount - 1) + loopStartFrame;
            if (index < count) return index;
            ended = true;
            return count - 1;
        }
    }
}
