using UnityEngine;

namespace KiHan.View.Effects
{
    /// <summary>
    /// 特效渲染器的动画状态汇总：各动画组件只写入自己的槽位，每帧由本组件合成后一次性写入 MaterialPropertyBlock
    /// (不实例化材质，0 GC)。语义按原版 FXMaker 组件：
    /// - 色调 = (材质色调 + 颜色曲线增量) × 变色；色调属性按材质 Shader 取 _TintColor (粒子) 或 _Color (总 Shader / 双贴图)。
    ///   颜色曲线增量每帧由曲线重新累加 (原版 NcCurveAnimation：色调 = 原值 + (目标 - 原值) × 曲线值，多条曲线相加)
    /// - 网格颜色 _NcMeshColor：网格颜色曲线写入时为曲线给出的颜色，否则为材质值
    /// - 贴图 ST：有 UV 动画时平铺 / 偏移为 UV 动画的值 (原版 NcUvAnimation 直接改材质)，否则为材质 ST；再叠加序列帧切片
    /// </summary>
    [RequireComponent(typeof(Renderer))]
    public sealed class FxRendererState : MonoBehaviour
    {
        private static readonly int TintColorId = Shader.PropertyToID("_TintColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int MeshColorId = Shader.PropertyToID("_NcMeshColor");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int MainTexStId = Shader.PropertyToID("_MainTex_ST");

        /// <summary>
        /// 本帧颜色曲线累加的色调增量 (合成后清零)
        /// </summary>
        public Vector4 CurveColorDelta;

        /// <summary>
        /// 本帧网格颜色曲线给出的颜色 (MeshColorSet 为真时生效，合成后清除)
        /// </summary>
        public Color MeshColor = Color.white;
        public bool MeshColorSet;

        public Color ChangeTint = Color.white;
        public Vector2 SpriteScale = Vector2.one;
        public Vector2 SpriteOffset = Vector2.zero;

        /// <summary>
        /// UV 动画的平铺与偏移 (UvSet 为真时代替材质 ST)
        /// </summary>
        public bool UvSet;
        public Vector2 UvTiling = Vector2.one;
        public Vector2 UvOffset = Vector2.zero;

        /// <summary>
        /// 本节点动画要求隐藏 (序列帧延迟前 / 播完自动销毁)
        /// </summary>
        public bool SelfHidden;

        /// <summary>
        /// 本节点或祖先节点的曲线动画播完自动销毁 (原版销毁整个子树)
        /// </summary>
        public bool Destroyed;

        /// <summary>
        /// 材质 float 属性覆盖 (FxMaterialFloat 写入，如溶解阈值)；槽位固定，不分配
        /// </summary>
        private const int MaxFloats = 4;
        private readonly int[] _floatIds = new int[MaxFloats];
        private readonly float[] _floatValues = new float[MaxFloats];
        private int _floatCount;

        public void SetFloat(int id, float value)
        {
            for (int i = 0; i < _floatCount; i++)
            {
                if (_floatIds[i] != id) continue;
                _floatValues[i] = value;
                return;
            }
            if (_floatCount == MaxFloats) return;
            _floatIds[_floatCount] = id;
            _floatValues[_floatCount++] = value;
        }

        private Renderer _renderer;
        private MaterialPropertyBlock _block;
        private int _tintId = -1;
        private Color _baseTint = Color.white;
        private bool _hasMeshColor;
        private Color _baseMeshColor = Color.white;
        private bool _hasMainSt;
        private Vector4 _baseSt = new Vector4(1f, 1f, 0f, 0f);

        /// <summary>
        /// 材质色调 (颜色曲线的原值)
        /// </summary>
        public Color BaseTint
        {
            get
            {
                Init();
                return _baseTint;
            }
        }

        private void Init()
        {
            if (_renderer != null) return;
            _renderer = GetComponent<Renderer>();
            _block = new MaterialPropertyBlock();
            Material mat = _renderer.sharedMaterial;
            if (mat == null) return;
            _tintId = mat.HasProperty(TintColorId) ? TintColorId : mat.HasProperty(ColorId) ? ColorId : -1;
            if (_tintId != -1) _baseTint = mat.GetColor(_tintId);
            _hasMeshColor = mat.HasProperty(MeshColorId);
            if (_hasMeshColor) _baseMeshColor = mat.GetColor(MeshColorId);
            _hasMainSt = mat.HasProperty(MainTexId);
            if (_hasMainSt)
            {
                Vector2 s = mat.GetTextureScale(MainTexId), o = mat.GetTextureOffset(MainTexId);
                _baseSt = new Vector4(s.x, s.y, o.x, o.y);
            }
        }

        private void OnEnable()
        {
            ResetState();
        }

        internal void ResetState()
        {
            CurveColorDelta = Vector4.zero;
            MeshColor = Color.white;
            MeshColorSet = false;
            ChangeTint = Color.white;
            SpriteScale = Vector2.one;
            SpriteOffset = Vector2.zero;
            UvSet = false;
            UvTiling = Vector2.one;
            UvOffset = Vector2.zero;
            SelfHidden = false;
            Destroyed = false;
            _floatCount = 0;
        }

        private void LateUpdate()
        {
            Apply();
        }

        internal void Apply()
        {
            Init();
            bool hidden = SelfHidden || Destroyed;
            _renderer.enabled = !hidden;
            if (!hidden)
            {
                Vector2 tiling = UvSet ? UvTiling : new Vector2(_baseSt.x, _baseSt.y);
                Vector2 offset = UvSet ? UvOffset : new Vector2(_baseSt.z, _baseSt.w);
                var scale = new Vector2(tiling.x * SpriteScale.x, tiling.y * SpriteScale.y);
                offset += SpriteOffset;
                _renderer.GetPropertyBlock(_block);
                if (_tintId != -1)
                {
                    Color tint = (Color)((Vector4)_baseTint + CurveColorDelta) * ChangeTint;
                    // 同节点多条颜色曲线叠加后，alpha 可能被拉成负数 (如 90081308 hy_huolongjuan03 的两条淡出曲线)。
                    // 原版停在 0；不截断时加色混合的 SrcAlpha 会变成负数，反向扣除背景，留下蓝黑色残影。
                    tint.r = Mathf.Max(0f, tint.r);
                    tint.g = Mathf.Max(0f, tint.g);
                    tint.b = Mathf.Max(0f, tint.b);
                    tint.a = Mathf.Max(0f, tint.a);
                    _block.SetColor(_tintId, tint);
                }
                if (_hasMeshColor) _block.SetColor(MeshColorId, MeshColorSet ? MeshColor : _baseMeshColor);
                if (_hasMainSt) _block.SetVector(MainTexStId, new Vector4(scale.x, scale.y, offset.x, offset.y));
                for (int i = 0; i < _floatCount; i++) _block.SetFloat(_floatIds[i], _floatValues[i]);
                _renderer.SetPropertyBlock(_block);
            }
            // 曲线槽位每帧由曲线重新写入
            CurveColorDelta = Vector4.zero;
            MeshColorSet = false;
        }
    }

    /// <summary>
    /// 原版特效动画组件 (FxCurveAnimation / FxUvAnimation / FxSpriteAnimation / FxBillboard / FxChangeColor) 的基类：
    /// OnEnable 从 0 开始计时 (对象池复用时重播)，Update 累计时间后按该时刻采样；
    /// 特效根节点的 FxTimeWarp 设置了中段重复时按映射后的时间采样 (FollowTimeWarp 为 false 的组件按真实时间)
    /// </summary>
    public abstract class FxAnimatedBase : MonoBehaviour
    {
        private float _time;
        private FxRendererState _state;
        private bool _stateResolved;
        private FxTimeWarp _warp;

        /// <summary>
        /// 本节点的渲染状态 (没有渲染器的节点为 null)；只查找一次 (没有时不再每帧 GetComponent)
        /// </summary>
        protected FxRendererState State
        {
            get
            {
                if (_stateResolved) return _state;
                _stateResolved = true;
                _state = GetComponent<FxRendererState>();
                return _state;
            }
        }

        /// <summary>
        /// 按特效的中段重复映射时间 (默认是；按速度积分的 UV 滚动不跟随，回跳会让贴图跳回起点)
        /// </summary>
        protected virtual bool FollowTimeWarp => true;

        protected virtual void OnEnable()
        {
            _time = 0f;
            Restart();
            Sample(0f);
        }

        private void Update()
        {
            _time += Time.deltaTime;
            if (FollowTimeWarp && _warp == null) _warp = GetComponentInParent<FxTimeWarp>(true);
            Sample(FollowTimeWarp && _warp != null ? _warp.Map(_time) : _time);
        }

        protected virtual void Restart()
        {
        }

        protected abstract void Sample(float time);

        /// <summary>
        /// 把整个特效子树的 Fx* 动画、Animator 片段与粒子同步到指定时刻 (编辑模式预览用；运行时由 Update / Animator 自行推进)。
        /// UV 滚动按速度积分，按 1/60 秒步长从 0 推进到该时刻；嵌套特效 (FxAttachPrefab) 按其激活后经过的时间递归采样
        /// </summary>
        public static void SampleTree(GameObject root, float time)
        {
            const float step = 1f / 60f;
            Transform rootTransform = root.transform;
            var nested = new System.Collections.Generic.List<Transform>();
            FxAttachPrefab[] attaches = root.GetComponentsInChildren<FxAttachPrefab>(true);
            foreach (FxAttachPrefab attach in attaches)
            {
                if (attach.instance != null && attach.instance.transform != rootTransform) nested.Add(attach.instance.transform);
            }

            // 片段先采样：骨骼姿势、节点显隐、材质属性
            foreach (Animator animator in root.GetComponentsInChildren<Animator>(true))
            {
                if (InNested(animator.transform, nested) || animator.runtimeAnimatorController == null) continue;
                AnimationClip[] clips = animator.runtimeAnimatorController.animationClips;
                if (clips.Length > 0) clips[0].SampleAnimation(animator.gameObject, time);
            }

            FxAnimatedBase[] animated = System.Array.FindAll(root.GetComponentsInChildren<FxAnimatedBase>(true), a => !InNested(a.transform, nested));
            FxRendererState[] states = System.Array.FindAll(root.GetComponentsInChildren<FxRendererState>(true), s => !InNested(s.transform, nested));
            foreach (FxAnimatedBase item in animated) item.Restart();
            foreach (FxRendererState state in states) state.ResetState();
            for (float t = Mathf.Min(step, time); ; t = Mathf.Min(t + step, time))
            {
                foreach (FxAnimatedBase item in animated) item.Sample(t);
                foreach (FxRendererState state in states) state.Apply();
                if (t >= time) break;
            }
            foreach (ParticleSystem ps in root.GetComponentsInChildren<ParticleSystem>(true))
            {
                // 只驱动最外层粒子：Simulate(withChildren) 会带上子粒子
                if (InNested(ps.transform, nested)) continue;
                Transform parent = ps.transform.parent;
                if (parent == null || parent.GetComponentInParent<ParticleSystem>(true) == null) ps.Simulate(time, true, true);
            }

            foreach (FxAttachPrefab attach in attaches)
            {
                if (attach.instance == null || InNested(attach.transform, nested) || !attach.instance.activeSelf) continue;
                SampleTree(attach.instance, attach.LocalTime(time));
            }
        }

        /// <summary>
        /// 是否位于某个嵌套特效实例内 (由该实例的递归采样负责)
        /// </summary>
        private static bool InNested(Transform t, System.Collections.Generic.List<Transform> nested)
        {
            foreach (Transform n in nested)
            {
                if (t.IsChildOf(n)) return true;
            }
            return false;
        }
    }
}
