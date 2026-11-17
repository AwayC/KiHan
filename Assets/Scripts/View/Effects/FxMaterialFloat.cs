using System;
using UnityEngine;

namespace KiHan.View.Effects
{
    [Serializable]
    public struct FxFloatCurve
    {
        public string property;
        public AnimationCurve curve;
    }

    /// <summary>
    /// 原版 KHEffectAnimation 的还原：按时间曲线驱动材质 float 属性 (原版都是溶解阈值 _DissInt)，曲线两端外取端点值
    /// </summary>
    public sealed class FxMaterialFloat : FxAnimatedBase
    {
        public FxFloatCurve[] curves = Array.Empty<FxFloatCurve>();

        private int[] _ids;

        protected override void Sample(float time)
        {
            FxRendererState state = State;
            if (state == null) return;
            if (_ids == null || _ids.Length != curves.Length)
            {
                _ids = new int[curves.Length];
                for (int i = 0; i < curves.Length; i++) _ids[i] = Shader.PropertyToID(curves[i].property);
            }
            for (int i = 0; i < curves.Length; i++)
            {
                if (curves[i].curve != null) state.SetFloat(_ids[i], curves[i].curve.Evaluate(time));
            }
        }
    }
}
