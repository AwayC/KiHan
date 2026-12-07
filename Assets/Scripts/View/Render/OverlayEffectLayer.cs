using System.Collections.Generic;
using Managers;
using UnityEngine;

namespace KiHan.View.Render
{
    /// <summary>
    /// 特效叠加层 (最上层特效，动作特效事件 overlay，对应原版 1088 屏幕叠加特效)：
    /// 叠加层特效放在远离战场的独立区域、图层 BattleViewSpace.EffectOverlayLayer，由该区域的正交相机画在主相机之上 (界面之下，界面为 Screen Space Overlay)；
    /// 不受战斗镜头的跟随 / 推镜 / 缩放 / 旋转 / 晃动影响。
    /// 每个镜头倍率 (overlayZoom) 一个区域与相机：相机正交尺寸 = 正常取景尺寸 × 倍率，特效按该倍率下的画面大小显示；
    /// 位置为画面中心 + 偏移，跟随型 (bind) 为触发者在画面上的位置 + 偏移，逐帧更新
    /// </summary>
    [DefaultExecutionOrder(150)]
    public sealed class OverlayEffectLayer : MonoBehaviour
    {
        /// <summary>
        /// 第一个区域的世界 Y (远离战场与 2D 背景板，主相机即使不剔除图层也看不到)
        /// </summary>
        public const float RegionOriginY = 10000f;

        /// <summary>
        /// 相邻区域的间距 (大于最大倍率下的画面高度)
        /// </summary>
        public const float RegionSpacing = 1000f;

        /// <summary>
        /// 区域相机在特效原点前方的距离：原版前景层可达特效内部 -40 ~ -90，放在相机近裁剪面之后
        /// </summary>
        public const float CameraBack = 100f;

        private sealed class Region
        {
            public int Key;
            public Vector3 Origin;
            public Camera Camera;
            public float Size;
            public int Active;
        }

        private struct Entry
        {
            public int EffectId;
            public Region Region;
            public ActorView Follow;
            public Vector3 Local;
        }

        private Camera _main;
        private float _baseSize;
        private Transform _root;
        private readonly List<Region> _regions = new List<Region>(2);
        private readonly List<Entry> _entries = new List<Entry>(4);

        public void Setup(Camera main, float baseSize)
        {
            _main = main;
            _baseSize = baseSize;
        }

        /// <summary>
        /// 播放叠加层特效：offsetPx 为画面像素偏移 (已按朝向镜像)，depth 为前后层次 (负值更靠前)，follow 不为空时跟随其在画面上的位置；返回句柄 (失败 -1)
        /// </summary>
        public int Play(EffectData data, float zoom, Vector2 offsetPx, float depth, ActorView follow, bool loop)
        {
            Region region = GetRegion(zoom);
            var local = new Vector3(offsetPx.x * BattleViewSpace.PixelToWorld, offsetPx.y * BattleViewSpace.PixelToWorld, depth);
            data.BindView = null;
            data.Offset = Vector2.zero;
            data.Layer = BattleViewSpace.EffectOverlayLayer;
            data.WorldPos = region.Origin + FollowPoint(region, follow) + local;

            int id = EffectManager.Instance.PlayEffect(data, loop);
            if (id < 0) return id;

            _entries.Add(new Entry { EffectId = id, Region = region, Follow = follow, Local = local });
            region.Active++;
            region.Camera.enabled = true;
            return id;
        }

        /// <summary>
        /// 跟随对象在叠加层画面上的位置 (相对区域原点；不跟随时为画面中心)
        /// </summary>
        private Vector3 FollowPoint(Region region, ActorView follow)
        {
            if (follow == null || _main == null) return Vector3.zero;
            Vector3 vp = _main.WorldToViewportPoint(follow.Body.position);
            return new Vector3((vp.x - 0.5f) * 2f * region.Size * _main.aspect, (vp.y - 0.5f) * 2f * region.Size, 0f);
        }

        private Region GetRegion(float zoom)
        {
            int key = Mathf.RoundToInt(zoom * 1000f);
            foreach (Region r in _regions)
            {
                if (r.Key == key) return r;
            }

            if (_root == null) _root = new GameObject("OverlayEffectLayer").transform;
            var origin = new Vector3(0f, RegionOriginY + _regions.Count * RegionSpacing, 0f);
            var go = new GameObject($"OverlayCamera_x{zoom:0.##}");
            go.transform.SetParent(_root, false);
            go.transform.position = origin + Vector3.back * CameraBack;
            var cam = go.AddComponent<Camera>();
            cam.orthographic = true;
            cam.clearFlags = CameraClearFlags.Depth;
            cam.cullingMask = 1 << BattleViewSpace.EffectOverlayLayer;
            cam.depth = _main != null ? _main.depth + 1f : 1f;
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = CameraBack + BattleViewSpace.FarDistance;
            cam.enabled = false;

            var region = new Region { Key = key, Origin = origin, Camera = cam, Size = _baseSize * Mathf.Max(0.01f, zoom) };
            cam.orthographicSize = region.Size;
            _regions.Add(region);
            return region;
        }

        private void LateUpdate()
        {
            if (_entries.Count == 0) return;
            EffectManager effects = EffectManager.Instance;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                Entry entry = _entries[i];
                if (!effects.TryGetEffect(entry.EffectId, out EffectView view))
                {
                    _entries.RemoveAt(i);
                    if (--entry.Region.Active <= 0)
                    {
                        entry.Region.Active = 0;
                        entry.Region.Camera.enabled = false;
                    }
                    continue;
                }
                if (entry.Follow != null) view.transform.position = entry.Region.Origin + FollowPoint(entry.Region, entry.Follow) + entry.Local;
            }
        }

        private void OnDestroy()
        {
            if (_root != null) Destroy(_root.gameObject);
        }
    }
}
