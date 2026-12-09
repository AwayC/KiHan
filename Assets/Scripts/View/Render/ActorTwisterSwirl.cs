using System.Collections.Generic;
using KiHan.Asset;
using KiHan.Logic;
using UnityEngine;

namespace KiHan.View.Render
{
    /// <summary>
    /// 虚化外观 (运行时 ActorTwisterSwirl 与编辑器虚化调试窗口共用同一套换算)：对应原版 VTwisterSwirlAction 下的多个 KHTwisterSwirlUnit，
    /// 每个单元是一块原版椭圆网格 (TwisterSwirlMesh，已归一化为中心在原点的 1×1)。Jump 重新随机每块的位置、大小、是否出现与噪声偏移，
    /// Apply 把参数换算成实际尺寸 (随机数保留，拖动参数时块不会重新洗牌)。
    /// 块内噪声按逻辑单位给出 (densityX / densityY = 每单位的噪声贴图周期数)，第一组 UV 两个方向都变，第二组 (着色器里交换 xy) 只沿高度变
    /// </summary>
    public sealed class TwisterSwirlLook
    {
        public const string MaterialPath = "Render/TwisterSwirl";
        public const string MeshPath = "Render/TwisterSwirlMesh";

        private static readonly int UVST0Id = Shader.PropertyToID("_UVST0");
        private static readonly int UVST1Id = Shader.PropertyToID("_UVST1");
        private static readonly int Strength1Id = Shader.PropertyToID("_Strength1");

        /// <summary>
        /// 原版网格的 UV 跨度 (u 0.01~0.99，v 0.35~0.66)
        /// </summary>
        private const float MeshUvSpanU = 0.98f;
        private const float MeshUvSpanV = 0.31f;

        private struct Unit
        {
            public MeshRenderer Renderer;

            /// <summary>
            /// 0~1 随机数：x 横向位置，y 纵向位置，z 块宽，w 块高
            /// </summary>
            public Vector4 Layout;

            /// <summary>
            /// 两组噪声 UV 偏移 (xy 第一组，zw 第二组)
            /// </summary>
            public Vector4 Noise;
            public bool Shown;
        }

        public Transform Root { get; }

        private readonly Material _material;
        private readonly Mesh _mesh;
        private readonly List<Unit> _units = new List<Unit>();
        private readonly MaterialPropertyBlock _block = new MaterialPropertyBlock();
        private DistortEventInfo _info;
        private float _unit = 1f;

        private TwisterSwirlLook(Transform root, Material material, Mesh mesh)
        {
            Root = root;
            _material = material;
            _mesh = mesh;
        }

        /// <summary>
        /// 显示 / 隐藏全部块
        /// </summary>
        public bool Visible
        {
            get => Root.gameObject.activeSelf;
            set
            {
                if (Root.gameObject.activeSelf != value) Root.gameObject.SetActive(value);
            }
        }

        /// <summary>
        /// 在 parent 下建虚化根节点 (默认不显示)，脚底为原点
        /// </summary>
        public static TwisterSwirlLook Create(Transform parent, Material material, Mesh mesh)
        {
            var go = new GameObject("TwisterSwirl");
            go.transform.SetParent(parent, false);
            go.SetActive(false);
            return new TwisterSwirlLook(go.transform, material, mesh);
        }

        /// <summary>
        /// 位置范围、块大小、强度与噪声密度；unit 为父节点空间里 1 逻辑单位的长度
        /// </summary>
        public void Apply(in DistortEventInfo info, float unit)
        {
            _info = info;
            _unit = unit;
            while (_units.Count < info.count) _units.Add(new Unit { Renderer = CreateRenderer(_units.Count) });
            Layout();
        }

        /// <summary>
        /// 重新随机全部块 (一次错位跳变)
        /// </summary>
        public void Jump()
        {
            float chance = _info.chance.AsFloat();
            for (int i = 0; i < _units.Count; i++)
            {
                Unit u = _units[i];
                u.Layout = new Vector4(Random.value, Random.value, Random.value, Random.value);
                u.Noise = new Vector4(Random.value, Random.value, Random.value, Random.value);
                u.Shown = Random.value < chance;
                _units[i] = u;
            }
            Layout();
        }

        private void Layout()
        {
            float rangeX = _info.width.AsFloat(), rangeY = _info.height.AsFloat();
            float wMin = _info.blobWidthMin.AsFloat(), wMax = _info.blobWidthMax.AsFloat();
            float hMin = _info.blobHeightMin.AsFloat(), hMax = _info.blobHeightMax.AsFloat();
            float densityX = _info.densityX.AsFloat(), densityY = _info.densityY.AsFloat();
            float strength = _info.strength.AsFloat();
            for (int i = 0; i < _units.Count; i++)
            {
                Unit u = _units[i];
                bool on = i < _info.count && u.Shown;
                u.Renderer.enabled = on;
                if (!on) continue;

                float w = Mathf.Lerp(wMin, wMax, u.Layout.z), h = Mathf.Lerp(hMin, hMax, u.Layout.w);
                Transform t = u.Renderer.transform;
                t.localPosition = new Vector3((u.Layout.x - 0.5f) * rangeX * _unit, u.Layout.y * rangeY * _unit, 0f);
                t.localScale = new Vector3(w * _unit, h * _unit, 1f);

                float tileY = densityY * h / MeshUvSpanV;
                u.Renderer.GetPropertyBlock(_block);
                _block.SetFloat(Strength1Id, strength);
                _block.SetVector(UVST0Id, new Vector4(u.Noise.x, u.Noise.y, densityX * w / MeshUvSpanU, tileY));
                _block.SetVector(UVST1Id, new Vector4(u.Noise.z, u.Noise.w, 0f, tileY));
                u.Renderer.SetPropertyBlock(_block);
            }
        }

        private MeshRenderer CreateRenderer(int index)
        {
            var go = new GameObject("Unit" + index);
            go.transform.SetParent(Root, false);
            go.AddComponent<MeshFilter>().sharedMesh = _mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = _material;
            renderer.enabled = false;
            return renderer;
        }
    }

    /// <summary>
    /// 角色虚化 (动作事件 Distort，原版脚本 1162 TwisterSwirl)：在角色 Body 下放一组椭圆折射块 (TwisterSwirlLook)，
    /// 用 KiHan/Effect/TwisterSwirl 把块后面已画好的画面 (角色与背景) 按噪声法线图折射偏移后画出 (不透明)。
    /// 原版 KHTwisterSwirlUnit 的随机方式读不到 (il2cpp)：这里按 frequency 每秒重新随机一次全部块。节点按需创建后复用
    /// </summary>
    public sealed class ActorTwisterSwirl
    {
        private static Material _material;
        private static Mesh _mesh;

        private readonly Transform _body;
        private TwisterSwirlLook _look;

        private DistortEventInfo _info;
        private float _remaining;
        private float _untilJump;
        private int _serial;
        private bool _stopOnActionEnd;

        public ActorTwisterSwirl(Transform body)
        {
            _body = body;
        }

        public bool Active => _remaining > 0f;

        /// <summary>
        /// 开始 (或以新参数重新开始) 虚化；duration 为 0 时立即结束
        /// </summary>
        public void Start(in ViewEvent evt)
        {
            _info = evt.Distort;
            _remaining = evt.Distort.duration.AsFloat();
            _serial = evt.ActionSerial;
            _stopOnActionEnd = evt.StopOnActionEnd;
            _untilJump = 0f;
            if (!Active)
            {
                Stop();
                return;
            }
            if (_look == null && !Build()) return;
            _look.Apply(_info, 100f * BattleViewSpace.PixelToWorld);
        }

        /// <summary>
        /// 推进剩余时间并按频率重新随机折射块；所属动作结束 (stopOnActionEnd) 或时间到即结束，角色隐藏时不画
        /// </summary>
        public void Tick(float dt, int actionSerial, bool hidden)
        {
            if (!Active) return;
            _remaining -= dt;
            if (_remaining <= 0f || (_stopOnActionEnd && actionSerial != _serial))
            {
                Stop();
                return;
            }

            _look.Visible = !hidden;
            _untilJump -= dt;
            if (_untilJump > 0f) return;
            float frequency = _info.frequency.AsFloat();
            _untilJump = frequency > 0f ? 1f / frequency : float.MaxValue;
            _look.Jump();
        }

        public void Stop()
        {
            _remaining = 0f;
            if (_look != null) _look.Visible = false;
        }

        public void Destroy()
        {
            if (_look != null) Object.Destroy(_look.Root.gameObject);
            _look = null;
        }

        private bool Build()
        {
            if (_material == null) _material = AssetManager.Instance.Load<Material>(TwisterSwirlLook.MaterialPath);
            if (_mesh == null) _mesh = AssetManager.Instance.Load<Mesh>(TwisterSwirlLook.MeshPath);
            if (_material == null || _mesh == null) return false;
            _look = TwisterSwirlLook.Create(_body, _material, _mesh);
            return true;
        }
    }
}
