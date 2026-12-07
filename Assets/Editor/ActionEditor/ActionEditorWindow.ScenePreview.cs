using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using KiHan.Asset;
using KiHan.Config;
using KiHan.Logic;
using KiHan.View.Cinematic;
using KiHan.View.Effects;
using KiHan.View.Render;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Playables;
using Object = UnityEngine.Object;

namespace KiHan.Editor
{
    /// <summary>
    /// 动作编辑器的场景预览 (编辑模式，不进 Play)：
    /// - 在当前场景生成不保存的临时角色 (帧库精灵或 3D 模型) 与本动作已触发的特效，按时间轴当前帧采样 (FxAnimatedBase.SampleTree)；
    ///   编辑器预览区用专用相机渲染这些对象 (只拍预览图层)，Scene 窗口里同样可见
    /// - 特效位置与运行时一致：跟随 (bind) 挂在角色身上对齐锚点；独立特效放在触发帧的锚点 + offset；画面特效 (screen) 放在触发时的镜头中心 + offset；worldPos 按逻辑世界坐标
    /// - 黄框为该帧的战斗镜头取景 (按本动作的 shot / roll 指令推算，忽略晃动与取景边界，近似)
    /// - 预览区或 Scene 窗口里点特效圆点选中对应事件，拖动改 offset / worldPos；从 Project 拖特效 prefab 到预览区、Scene 窗口或时间轴事件轨，在当前帧 / 落点帧新增特效事件
    /// 角色固定在场地原点、不播放位移 (rootMotion)，跨动作延续的特效 (上一动作触发的) 不显示
    /// </summary>
    public partial class ActionEditorWindow
    {
        private const string PreviewRootName = "[动作编辑器预览]";
        private const string SpriteMaterialPath = "Render/SpriteZWriteAlphaTest";

        /// <summary>
        /// 战斗相机默认正交尺寸 (CameraControllor.Awake)
        /// </summary>
        private const float BaseOrthoSize = 2.8f * BattleViewSpace.MapScale;

        /// <summary>
        /// 自动检测时长的特效最长存活时间 (EffectView.MaxLifetime)
        /// </summary>
        private const float MaxEffectLifetime = 5f;

        /// <summary>
        /// 预览对象所在的图层 (项目未使用的 31 号)：预览区相机只拍这一层，不拍场景里的其他东西
        /// </summary>
        private const int PreviewLayer = 31;

        private static readonly int PaneControlHint = "KiHan.ActionEditor.ScenePane".GetHashCode();

        private sealed class PreviewEffect
        {
            public string Asset;
            public GameObject Prefab;
            public GameObject Instance;
            public PlayableDirector[] Directors;
            public float Lifetime;
            public bool Visible;

            /// <summary>
            /// 叠加层特效所在的区域 (普通特效为 null)
            /// </summary>
            public PreviewOverlayRegion Region;
        }

        /// <summary>
        /// 预览中的特效叠加层区域 (同 OverlayEffectLayer：每个镜头倍率一个区域与相机，远离战场)
        /// </summary>
        private sealed class PreviewOverlayRegion
        {
            public int Key;
            public Vector3 Origin;
            public Camera Camera;
            public float Size;
        }

        private readonly List<PreviewOverlayRegion> _previewRegions = new List<PreviewOverlayRegion>();

        private struct PreviewCamera
        {
            public Vector2 Center;
            public float Size;
            public float Roll;
            public bool Blackout;
        }

        [SerializeField] private bool _scenePreview;
        [SerializeField] private bool _previewFacingLeft;
        [SerializeField] private bool _sceneFollowCamera;

        private GameObject _previewRoot;
        private Transform _previewBody;
        private SpriteRenderer _previewSprite;
        private readonly List<SpriteRenderer> _previewLayers = new List<SpriteRenderer>();
        private ActorModel _previewModel;
        private readonly Dictionary<int, PreviewEffect> _previewEffects = new Dictionary<int, PreviewEffect>();
        private int _previewAction = -1;
        private string _previewSignature;
        private bool _frameSceneOnce;
        private PreviewCamera _previewCam;
        private int _sceneDragGroup = -1;
        private float _sceneOrthoRatio;

        [SerializeField] private float _paneZoom = 1f;
        [SerializeField] private Vector2 _panePan;
        private Camera _paneCamera;
        private RenderTexture _paneTexture;
        private int _paneDragIndex = -1;

        private float PreviewSign => _previewFacingLeft ? -1f : 1f;

        #region 生命周期

        partial void OnEnableScenePreview()
        {
            SceneView.duringSceneGui += OnPreviewSceneGUI;
            EditorApplication.playModeStateChanged += OnPreviewPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += DestroyPreview;
            EditorSceneManager.sceneClosing += OnPreviewSceneClosing;
            // 域重载前未清理掉的临时对象 (不保存，但仍留在已打开的场景里)：延后到本次重载结束后再删，不在 OnEnable 里销毁场景对象
            EditorApplication.delayCall += DestroyLeftoverPreviews;
        }

        partial void OnDisableScenePreview()
        {
            SceneView.duringSceneGui -= OnPreviewSceneGUI;
            EditorApplication.playModeStateChanged -= OnPreviewPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= DestroyPreview;
            EditorSceneManager.sceneClosing -= OnPreviewSceneClosing;
            EditorApplication.delayCall -= DestroyLeftoverPreviews;
            DestroyPreview();
        }

        partial void OnCharacterLoadedScenePreview()
        {
            // 换角色：模型与特效都要按新角色包重建
            DestroyPreview();
        }

        private void DestroyLeftoverPreviews()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            foreach (GameObject go in Resources.FindObjectsOfTypeAll<GameObject>())
            {
                if (go != null && go != _previewRoot && go.name == PreviewRootName && go.transform.parent == null && !EditorUtility.IsPersistent(go)) DestroyImmediate(go);
            }
        }

        /// <summary>
        /// 进入 / 退出 Play 时都销毁预览：场景在这两个时刻被备份 / 重新加载，临时对象留在里面会和场景数据错位；退出后下一次绘制自动重建
        /// </summary>
        private void OnPreviewPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode || change == PlayModeStateChange.ExitingPlayMode) DestroyPreview();
        }

        private void OnPreviewSceneClosing(UnityEngine.SceneManagement.Scene scene, bool removingScene) => DestroyPreview();

        private void DestroyPreview()
        {
            if (_previewRoot != null) DestroyImmediate(_previewRoot);
            _previewRoot = null;
            _previewBody = null;
            _previewSprite = null;
            _previewLayers.Clear();
            _previewModel = null;
            _previewEffects.Clear();
            _previewRegions.Clear();
            _previewAction = -1;
            _previewSignature = null;
            _paneCamera = null;
            if (_paneTexture != null)
            {
                _paneTexture.Release();
                DestroyImmediate(_paneTexture);
                _paneTexture = null;
            }
            SceneView.RepaintAll();
        }

        private void EnsurePreviewRoot()
        {
            if (_previewRoot != null) return;

            _previewRoot = NewPreviewObject(PreviewRootName, null);
            Transform actor = NewPreviewObject("Actor", _previewRoot.transform).transform;
            actor.position = BattleViewSpace.GroundToWorld(0f, 0f);
            _previewBody = NewPreviewObject("Body", actor).transform;
            _previewBody.localScale = Vector3.one * BattleViewSpace.CharacterScale;

            _previewSprite = NewPreviewObject("Sprite", _previewBody).AddComponent<SpriteRenderer>();
            // 编辑器预览直接读资源库：AssetManager 是运行时单例，退出 Play 后可能已销毁
            Material material = AssetDatabase.LoadAssetAtPath<Material>($"{AssetAddress.ResRoot}{SpriteMaterialPath}.mat");
            if (material != null) _previewSprite.sharedMaterial = material;

            if (_manifest != null && _manifest.model != null)
            {
                GameObject model = Instantiate(_manifest.model, _previewBody, false);
                SetPreviewFlags(model);
                _previewModel = model.GetComponent<ActorModel>();
                if (_previewModel == null) DestroyImmediate(model);
            }

            _paneCamera = NewPreviewObject("PaneCamera", _previewRoot.transform).AddComponent<Camera>();
            _paneCamera.enabled = false;
            _paneCamera.orthographic = true;
            _paneCamera.cullingMask = 1 << PreviewLayer;
            _paneCamera.clearFlags = CameraClearFlags.SolidColor;
            _paneCamera.backgroundColor = new Color(0.16f, 0.16f, 0.18f);
            _paneCamera.nearClipPlane = 0.01f;
            _paneCamera.farClipPlane = BattleViewSpace.FarDistance + BattleViewSpace.CameraDistance;

            // 不调用 SceneVisibilityManager.DisablePicking：对预览这类 DontSave 临时对象调用会在编辑器底层崩溃 (SceneDataContainer::ResetFlagInChildren)
        }

        private static GameObject NewPreviewObject(string name, Transform parent)
        {
            var go = new GameObject(name) { hideFlags = HideFlags.DontSave, layer = PreviewLayer };
            if (parent != null) go.transform.SetParent(parent, false);
            return go;
        }

        private static void SetPreviewFlags(GameObject root)
        {
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                t.gameObject.hideFlags = HideFlags.DontSave;
                t.gameObject.layer = PreviewLayer;
            }
        }

        #endregion

        #region 同步

        partial void DrawScenePreviewTransport(ActionData a)
        {
            bool on = GUILayout.Toggle(_scenePreview, new GUIContent("场景预览", "在 Scene 窗口预览本动作的角色、特效与镜头取景，可拖动特效位置"), "Button", GUILayout.Width(64));
            if (on != _scenePreview)
            {
                _scenePreview = on;
                if (on)
                {
                    _frameSceneOnce = true;
                    _previewSignature = null;
                }
                else
                {
                    DestroyPreview();
                }
            }

            if (_scenePreview)
            {
                bool left = GUILayout.Toggle(_previewFacingLeft, "朝左", "Button", GUILayout.Width(40));
                if (left != _previewFacingLeft)
                {
                    _previewFacingLeft = left;
                    _previewSignature = null;
                }
                _sceneFollowCamera = GUILayout.Toggle(_sceneFollowCamera, new GUIContent("跟随镜头", "Scene 窗口每帧对准战斗镜头取景"), "Button", GUILayout.Width(64));
                if (GUILayout.Button(new GUIContent("对准", "预览区与 Scene 窗口对准当前帧的战斗镜头取景"), GUILayout.Width(40)))
                {
                    _frameSceneOnce = true;
                    _previewSignature = null;
                    _paneZoom = 1f;
                    _panePan = Vector2.zero;
                }
            }

            if (Event.current.type == EventType.Layout) SyncPreview(a);
        }

        /// <summary>
        /// 动作、帧、朝向或配置变化时重新摆放并采样 (采样代价随特效时长增长，不在每次重绘时做)
        /// </summary>
        private void SyncPreview(ActionData a)
        {
            // Play 切换、编译、导入资源期间不动场景对象 (场景与资源处于中间状态)
            if (!_scenePreview || a == null || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating) return;

            string signature = $"{_selected}|{_frame}|{_previewFacingLeft}|{JsonUtility.ToJson(a)}";
            if (signature == _previewSignature && _previewRoot != null) return;

            EnsurePreviewRoot();
            if (_previewAction != _selected)
            {
                foreach (PreviewEffect effect in _previewEffects.Values)
                {
                    if (effect.Instance != null) DestroyImmediate(effect.Instance);
                }
                _previewEffects.Clear();
                _previewAction = _selected;
            }

            AnimationFrameData anim = CurrentAnim(a);
            _previewCam = EvaluateCamera(a, anim, _frame);
            RenderPreviewBody(a, anim, _frame);
            RenderPreviewEffects(a, anim, _frame);

            if (_sceneFollowCamera || _frameSceneOnce) FrameSceneView(_previewCam);
            _frameSceneOnce = false;
            SceneView.RepaintAll();
            // 全部摆放完才记下签名：中途出错时下次绘制重试，不会停在半成品状态
            _previewSignature = signature;
        }

        private bool ModelAnim(AnimationFrameData anim) =>
            anim != null && !string.IsNullOrEmpty(anim.ModelClip) && _previewModel != null;

        private void RenderPreviewBody(ActionData a, AnimationFrameData anim, int frame)
        {
            bool hidden = InRanges(a.hidden, frame);
            bool flip = _previewFacingLeft;
            float sign = PreviewSign;

            if (ModelAnim(anim))
            {
                _previewSprite.enabled = false;
                SetPreviewLayers(0);
                GameObject model = _previewModel.gameObject;
                if (model.activeSelf == hidden) model.SetActive(!hidden);
                Vector2 offset = _manifest.modelOffset;
                float scale = _manifest.modelScale > 0f ? _manifest.modelScale : 1f;
                model.transform.localPosition = new Vector3(sign * offset.x, offset.y, 0f) * BattleViewSpace.PixelToWorld;
                model.transform.localScale = new Vector3(sign * scale, scale, scale);
                AnimationClip clip = FindModelClip(anim.ModelClip);
                if (clip != null && _previewModel.animator != null)
                {
                    float time = Mathf.Clamp((anim.ModelClipStartFrame + frame) * GameConfig.RENDER_TICK_TIME, 0f, clip.length);
                    clip.SampleAnimation(_previewModel.animator.gameObject, time);
                }
                ApplyModelLight(_previewModel);
                return;
            }

            if (_previewModel != null && _previewModel.gameObject.activeSelf) _previewModel.gameObject.SetActive(false);
            SpriteFrameData data = anim != null && anim.Steps.Count > 0 ? anim.GetCurrentFrameData(StepIndexOfFrame(anim, frame)) : null;
            if (hidden || data == null || data.Sprite == null)
            {
                _previewSprite.enabled = false;
                SetPreviewLayers(0);
                return;
            }

            _previewSprite.enabled = true;
            _previewSprite.sprite = data.Sprite;
            _previewSprite.flipX = flip;
            _previewSprite.transform.localPosition = new Vector3(sign * data.Offset.x, data.Offset.y, 0f) * BattleViewSpace.PixelToWorld;

            int count = data.ExtraLayers != null ? data.ExtraLayers.Count : 0;
            SetPreviewLayers(count);
            for (int i = 0; i < count; i++)
            {
                EffectLayerInfo layer = data.ExtraLayers[i];
                SpriteRenderer sr = _previewLayers[i];
                sr.sprite = layer.Sprite;
                sr.color = layer.TintColor;
                sr.flipX = flip;
                // 与 ActorView 一致：额外图层按顺序朝相机微移
                sr.transform.localPosition = new Vector3(sign * layer.Offset.x * BattleViewSpace.PixelToWorld, layer.Offset.y * BattleViewSpace.PixelToWorld, -layer.OrderOffset * 0.001f);
            }
        }

        /// <summary>
        /// 显示前 count 个额外图层渲染器 (不够时补建)，其余隐藏
        /// </summary>
        private void SetPreviewLayers(int count)
        {
            while (_previewLayers.Count < count)
            {
                var sr = NewPreviewObject($"ExtraLayer_{_previewLayers.Count}", _previewSprite.transform).AddComponent<SpriteRenderer>();
                sr.sharedMaterial = _previewSprite.sharedMaterial;
                _previewLayers.Add(sr);
            }
            for (int i = 0; i < _previewLayers.Count; i++) _previewLayers[i].enabled = i < count;
        }

        private AnimationClip FindModelClip(string name)
        {
            foreach (ActorModel.ClipEntry entry in _previewModel.clips)
            {
                if (entry.clip != null && string.Equals(entry.name, name, StringComparison.OrdinalIgnoreCase)) return entry.clip;
            }
            return null;
        }

        /// <summary>
        /// 编辑模式下 FxLight 不运行：按模型内方向光写入卡通 Shader 的全局光照 (同 ActorModelEditor)
        /// </summary>
        private static void ApplyModelLight(ActorModel model)
        {
            FxLight light = model.GetComponentInChildren<FxLight>(true);
            if (light == null) return;
            Vector3 dir = light.transform.forward;
            Shader.SetGlobalVector("_FxLightDir", new Vector4(dir.x, dir.y, dir.z, 1f));
            Shader.SetGlobalVector("_FxLightColor", (Vector4)(light.color * light.intensity));
        }

        private void RenderPreviewEffects(ActionData a, AnimationFrameData anim, int frame)
        {
            foreach (PreviewEffect effect in _previewEffects.Values) effect.Visible = false;

            ActionEventData[] events = a.events ?? Array.Empty<ActionEventData>();
            for (int i = 0; i < events.Length; i++)
            {
                ActionEventData ev = events[i];
                if (ev.frame > frame || ParseEventType(ev) != ActionEventType.Effect || string.IsNullOrEmpty(ev.asset)) continue;
                if (StoppedBy(events, i, frame)) continue;

                PreviewEffect effect = GetPreviewEffect(i, ev.asset);
                if (effect == null) continue;
                float time = (frame - ev.frame) * GameConfig.RENDER_TICK_TIME;
                if (!ev.loop && !ev.persist && time > effect.Lifetime) continue;

                effect.Visible = true;
                PlacePreviewEffect(a, anim, effect, ev, frame);
                if (!effect.Instance.activeSelf) effect.Instance.SetActive(true);
                FxAnimatedBase.SampleTree(effect.Instance, time);
                foreach (PlayableDirector director in effect.Directors)
                {
                    if (director == null || director.playableAsset == null) continue;
                    director.time = time;
                    director.Evaluate();
                }
            }

            foreach (PreviewEffect effect in _previewEffects.Values)
            {
                if (!effect.Visible && effect.Instance != null && effect.Instance.activeSelf) effect.Instance.SetActive(false);
            }
        }

        private static ActionEventType ParseEventType(in ActionEventData ev) => ActionData.ParseEnum(ev.type, ActionEventType.Effect);

        /// <summary>
        /// 第 index 个特效事件在 frame (含) 之前是否已被 StopEffect 停止 (同帧的停止事件排在它之后才算)
        /// </summary>
        private static bool StoppedBy(ActionEventData[] events, int index, int frame)
        {
            ActionEventData ev = events[index];
            for (int j = 0; j < events.Length; j++)
            {
                ActionEventData stop = events[j];
                if (ParseEventType(stop) != ActionEventType.StopEffect || stop.frame > frame) continue;
                if (stop.frame < ev.frame || (stop.frame == ev.frame && j < index)) continue;
                if (stop.instance == "*" || (!string.IsNullOrEmpty(stop.instance) && stop.instance == ev.instance)) return true;
            }
            return false;
        }

        private PreviewEffect GetPreviewEffect(int index, string asset)
        {
            if (_previewEffects.TryGetValue(index, out PreviewEffect effect))
            {
                if (effect.Asset == asset && effect.Instance != null) return effect;
                if (effect.Instance != null) DestroyImmediate(effect.Instance);
                _previewEffects.Remove(index);
            }

            GameObject prefab = ResolveEffectPrefab(asset);
            if (prefab == null) return null;
            GameObject instance = Instantiate(prefab, _previewRoot.transform, false);
            instance.name = $"#{index} {asset}";
            SetPreviewFlags(instance);
            effect = new PreviewEffect
            {
                Asset = asset,
                Prefab = prefab,
                Instance = instance,
                Directors = instance.GetComponentsInChildren<PlayableDirector>(true),
                Lifetime = EffectLifetime(prefab)
            };
            _previewEffects[index] = effect;
            return effect;
        }

        private GameObject ResolveEffectPrefab(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            GameObject prefab = _manifest != null ? _manifest.FindResource<GameObject>(key) : null;
            return prefab != null ? prefab : AssetDatabase.LoadAssetAtPath<GameObject>($"{AssetAddress.ResRoot}{key}.prefab");
        }

        /// <summary>
        /// 特效存活时间：EffectView 填了保底时间按它，否则按粒子 / 动画 / Timeline 时长估算 (运行时自动检测，最长 MaxEffectLifetime 秒)
        /// </summary>
        private static float EffectLifetime(GameObject prefab)
        {
            var view = prefab.GetComponent<EffectView>();
            if (view != null)
            {
                float fallback = new SerializedObject(view).FindProperty("fallbackDuration").floatValue;
                if (fallback > 0f) return fallback;
            }

            float max = 0.15f;
            foreach (ParticleSystem ps in prefab.GetComponentsInChildren<ParticleSystem>(true))
            {
                ParticleSystem.MainModule main = ps.main;
                if (main.loop) return MaxEffectLifetime;
                max = Mathf.Max(max, main.startDelay.constantMax + main.duration + main.startLifetime.constantMax);
            }
            foreach (Animator animator in prefab.GetComponentsInChildren<Animator>(true))
            {
                if (animator.runtimeAnimatorController == null) continue;
                foreach (AnimationClip clip in animator.runtimeAnimatorController.animationClips) max = Mathf.Max(max, clip.length);
            }
            foreach (PlayableDirector director in prefab.GetComponentsInChildren<PlayableDirector>(true))
            {
                if (director.playableAsset != null) max = Mathf.Max(max, (float)director.playableAsset.duration);
            }
            return Mathf.Min(max, MaxEffectLifetime);
        }

        #endregion

        #region 位置换算

        /// <summary>
        /// 帧上的锚点 (像素)
        /// </summary>
        private static bool TryAnchor(AnimationFrameData anim, int frame, string name, out Vector2Int px)
        {
            px = Vector2Int.zero;
            if (anim == null || string.IsNullOrEmpty(name) || anim.Steps.Count == 0) return false;
            SpriteFrameData data = anim.GetCurrentFrameData(StepIndexOfFrame(anim, frame));
            if (data == null || data.EffectAnchors == null) return false;
            foreach (EffectAnchorInfo anchor in data.EffectAnchors)
            {
                if (anchor == null || anchor.Name != name) continue;
                px = anchor.Position;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 跟随特效在 frame 帧对齐的锚点：最近一个有该锚点的帧 (运行时锚点缺失时沿用上次位置)，从未出现为脚底
        /// </summary>
        private static Vector2Int FollowAnchor(AnimationFrameData anim, string name, int fromFrame, int frame)
        {
            for (int f = frame; f >= fromFrame; f--)
            {
                if (TryAnchor(anim, f, name, out Vector2Int px)) return px;
            }
            return Vector2Int.zero;
        }

        private static bool IsFollow(in ActionEventData ev) => ev.bind && !ev.screen && !ev.overlay && !ev.worldPos.IsSet;

        private static float OverlayZoomOf(in ActionEventData ev) =>
            Mathf.Max(0.01f, ActionData.ParseFP(string.IsNullOrEmpty(ev.overlayZoom) ? "1" : ev.overlayZoom).AsFloat());

        private PreviewOverlayRegion GetPreviewRegion(float zoom)
        {
            int key = Mathf.RoundToInt(zoom * 1000f);
            foreach (PreviewOverlayRegion r in _previewRegions)
            {
                if (r.Key == key) return r;
            }

            var origin = new Vector3(0f, OverlayEffectLayer.RegionOriginY + _previewRegions.Count * OverlayEffectLayer.RegionSpacing, 0f);
            Camera cam = NewPreviewObject($"OverlayCamera_x{zoom:0.##}", _previewRoot.transform).AddComponent<Camera>();
            cam.enabled = false;
            cam.orthographic = true;
            cam.clearFlags = CameraClearFlags.Depth;
            cam.cullingMask = 1 << PreviewLayer;
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = OverlayEffectLayer.CameraBack + BattleViewSpace.FarDistance;
            var region = new PreviewOverlayRegion { Key = key, Origin = origin, Camera = cam, Size = BaseOrthoSize * zoom };
            _previewRegions.Add(region);
            return region;
        }

        /// <summary>
        /// 叠加层特效的跟随点：bind 时为角色脚底在战斗画面上的位置换算到叠加层 (同 OverlayEffectLayer.FollowPoint)，否则为画面中心
        /// </summary>
        private Vector3 OverlayFollowPoint(PreviewOverlayRegion region, in ActionEventData ev)
        {
            if (!ev.bind || _previewCam.Size <= 0f) return Vector3.zero;
            Vector3 feet = _previewBody != null ? _previewBody.position : BattleViewSpace.GroundToWorld(0f, 0f);
            Vector3 d = Quaternion.Euler(0f, 0f, -_previewCam.Roll) * new Vector3(feet.x - _previewCam.Center.x, feet.y - _previewCam.Center.y, 0f);
            return d * (region.Size / _previewCam.Size);
        }

        /// <summary>
        /// 独立特效 (不跟随) 的世界坐标 (未加前后层次)：与 SceneManager.PlayActionEffect 一致
        /// </summary>
        private Vector3 EffectWorldPos(ActionData a, AnimationFrameData anim, in ActionEventData ev)
        {
            if (ev.worldPos.IsSet) return BattleViewSpace.ToWorld(ev.worldPos.ToRuntime());

            float sign = PreviewSign;
            Vector2Int px = ev.offset;
            if (TryAnchor(anim, ev.frame, ev.anchor, out Vector2Int anchor)) px += anchor;
            Vector3 pos = BattleViewSpace.ToWorld(sign * px.x * BattleViewSpace.PixelToWorld, 0f, px.y * BattleViewSpace.PixelToWorld);
            if (ev.screen)
            {
                PreviewCamera cam = EvaluateCamera(a, anim, ev.frame);
                Vector3 offset = Quaternion.Euler(0f, 0f, cam.Roll) * new Vector3(sign * ev.offset.x, ev.offset.y, 0f) * BattleViewSpace.PixelToWorld;
                pos.x = cam.Center.x + offset.x;
                pos.y = cam.Center.y + offset.y;
            }
            return pos;
        }

        private void PlacePreviewEffect(ActionData a, AnimationFrameData anim, PreviewEffect effect, in ActionEventData ev, int frame)
        {
            float sign = PreviewSign;
            float depth = ActionData.ParseFP(ev.depth).AsFloat() - BattleViewSpace.ActionEffectOffset;
            Transform t = effect.Instance.transform;
            Vector3 scale = effect.Prefab.transform.localScale;
            scale.x = Mathf.Abs(scale.x) * sign;

            if (ev.overlay)
            {
                PreviewOverlayRegion region = GetPreviewRegion(OverlayZoomOf(ev));
                effect.Region = region;
                t.SetParent(_previewRoot.transform, false);
                t.position = region.Origin + OverlayFollowPoint(region, ev) +
                             new Vector3(sign * ev.offset.x * BattleViewSpace.PixelToWorld, ev.offset.y * BattleViewSpace.PixelToWorld, ActionData.ParseFP(ev.depth).AsFloat());
                t.rotation = Quaternion.identity;
                t.localScale = scale;
                return;
            }

            effect.Region = null;
            if (IsFollow(ev))
            {
                t.SetParent(_previewBody, false);
                Vector2Int px = FollowAnchor(anim, ev.anchor, ev.frame, frame) + ev.offset;
                float baseZ = _previewBody.position.z;
                depth = Mathf.Clamp(baseZ + depth, BattleViewSpace.EffectNearestZ, BattleViewSpace.EffectFarthestZ) - baseZ;
                t.localPosition = new Vector3(sign * px.x * BattleViewSpace.PixelToWorld, px.y * BattleViewSpace.PixelToWorld, depth / BattleViewSpace.CharacterScale);
            }
            else
            {
                t.SetParent(_previewRoot.transform, false);
                Vector3 pos = EffectWorldPos(a, anim, ev);
                pos.z = Mathf.Clamp(pos.z + depth, BattleViewSpace.EffectNearestZ, BattleViewSpace.EffectFarthestZ);
                t.position = pos;
            }
            // upright：转到触发帧的镜头旋转 (同 SceneManager.PlayActionEffect)，画面上保持制作时的方向
            t.rotation = ev.upright ? Quaternion.Euler(0f, 0f, EvaluateCamera(a, anim, ev.frame).Roll) : Quaternion.identity;
            t.localScale = scale;
        }

        /// <summary>
        /// 把拖到 world 的特效位置写回事件：跟随 / 独立特效改 offset (像素，扣除锚点，按朝向镜像)，画面特效改相对镜头中心的 offset，worldPos 特效改横向与高度
        /// </summary>
        private void ApplyEffectPosition(ActionData a, int index, Vector3 world)
        {
            ActionEventData ev = a.events[index];
            AnimationFrameData anim = CurrentAnim(a);
            float sign = PreviewSign;

            if (ev.overlay)
            {
                PreviewOverlayRegion region = GetPreviewRegion(OverlayZoomOf(ev));
                Vector3 local = (world - region.Origin - OverlayFollowPoint(region, ev)) / BattleViewSpace.PixelToWorld;
                ev.offset = new Vector2Int(Mathf.RoundToInt(local.x * sign), Mathf.RoundToInt(local.y));
            }
            else if (ev.worldPos.IsSet)
            {
                float depthY = ActionData.ParseFP(ev.worldPos.y).AsFloat();
                ev.worldPos.x = FormatNumber(world.x);
                ev.worldPos.z = FormatNumber(world.y - depthY);
            }
            else if (ev.screen)
            {
                PreviewCamera cam = EvaluateCamera(a, anim, ev.frame);
                Vector3 local = Quaternion.Euler(0f, 0f, -cam.Roll) * (world - new Vector3(cam.Center.x, cam.Center.y, world.z)) / BattleViewSpace.PixelToWorld;
                ev.offset = new Vector2Int(Mathf.RoundToInt(local.x * sign), Mathf.RoundToInt(local.y));
            }
            else
            {
                Vector2Int anchor = IsFollow(ev)
                    ? FollowAnchor(anim, ev.anchor, ev.frame, _frame)
                    : TryAnchor(anim, ev.frame, ev.anchor, out Vector2Int px) ? px : Vector2Int.zero;
                Vector3 feet = BattleViewSpace.GroundToWorld(0f, 0f);
                Vector2 local = new Vector2(world.x - feet.x, world.y - feet.y) / BattleViewSpace.PixelToWorld;
                ev.offset = new Vector2Int(Mathf.RoundToInt(local.x * sign) - anchor.x, Mathf.RoundToInt(local.y) - anchor.y);
            }

            if (_sceneDragGroup < 0) _sceneDragGroup = Undo.GetCurrentGroup();
            Undo.RecordObject(_state, "移动特效");
            a.events[index] = ev;
            Undo.CollapseUndoOperations(_sceneDragGroup);
            MarkDirty();
            Repaint();
        }

        private static string FormatNumber(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);

        #endregion

        #region 镜头

        /// <summary>
        /// 推算 frame 帧的战斗镜头取景：正常取景 (体型取景拉远时画面下沿不动) 与本动作 shot / roll / blackout 指令按运行时的进入 → 保持 → 复位曲线叠加；
        /// 不含晃动、脉冲与取景边界夹取 (角色在场地中央时边界不起作用)
        /// </summary>
        private PreviewCamera EvaluateCamera(ActionData a, AnimationFrameData anim, int frame)
        {
            float fit = ModelAnim(anim) && _manifest != null ? Mathf.Max(1f, _manifest.cameraZoomOut) : 1f;
            float original = BaseOrthoSize * fit;
            float yOffset = 1.47f * BattleViewSpace.MapScale;
            CameraControllor controllor = Object.FindObjectOfType<CameraControllor>();
            if (controllor != null) yOffset = controllor.yOffset;
            Vector2 follow = new Vector2(0f, yOffset + original - BaseOrthoSize);
            float sign = PreviewSign;
            const float dt = GameConfig.RENDER_TICK_TIME;

            // shot 状态 (同 CameraEventPlayer)
            int phase = 0; // 0 无 1 进入 2 保持 3 复位
            float time = 0f;
            Vector2 target = follow, fromCenter = follow, center = follow;
            float zoom = 1f, roll = 0f, inSec = 0f, holdSec = 0f, outSec = 0f;
            float fromZoom = 1f, fromRoll = 0f, fromWeight = 0f;
            float curZoom = 1f, curRoll = 0f, weight = 0f;
            bool free = false, holdUntilEnd = false;
            CameraEase ease = CameraEase.EaseOut;

            // roll 层
            bool rolling = false;
            float rollAngle = 0f, rollIn = 0f, rollHold = 0f, rollOut = 0f, rollTime = 0f;
            CameraEase rollEase = CameraEase.EaseOut;
            float blackoutEnd = -1f;

            ActionEventData[] events = a.events ?? Array.Empty<ActionEventData>();
            for (int g = 0; g <= frame; g++)
            {
                foreach (ActionEventData ev in events)
                {
                    if (ev.frame != g || ParseEventType(ev) != ActionEventType.Camera) continue;
                    CameraEventInfo p = ev.camera.ToRuntime(ev.asset);
                    switch (ev.asset)
                    {
                        case CameraEffects.Shot:
                            free = p.free;
                            if (free)
                            {
                                target = follow + new Vector2(sign * ev.offset.x, ev.offset.y) * BattleViewSpace.PixelToWorld;
                            }
                            else if (ev.worldPos.IsSet)
                            {
                                target = BattleViewSpace.ToWorld(ev.worldPos.ToRuntime());
                            }
                            else
                            {
                                Vector2Int px = ev.offset;
                                if (TryAnchor(anim, g, ev.anchor, out Vector2Int anchorPx)) px += anchorPx;
                                target = BattleViewSpace.ToWorld(sign * px.x * BattleViewSpace.PixelToWorld, 0f, Mathf.Max(0f, px.y * BattleViewSpace.PixelToWorld));
                            }
                            zoom = p.zoom.AsFloat();
                            roll = p.roll.AsFloat() * sign;
                            inSec = Mathf.Max(0f, p.inSec.AsFloat());
                            holdSec = Mathf.Max(0f, p.holdSec.AsFloat());
                            outSec = Mathf.Max(0f, p.outSec.AsFloat());
                            ease = p.ease;
                            holdUntilEnd = p.holdUntilActionEnd;
                            if (phase == 0 || weight <= 0f)
                            {
                                fromCenter = target;
                                fromZoom = 1f;
                                fromRoll = 0f;
                                fromWeight = 0f;
                            }
                            else
                            {
                                fromCenter = center;
                                fromZoom = curZoom;
                                fromRoll = curRoll;
                                fromWeight = weight;
                            }
                            phase = 1;
                            time = 0f;
                            break;
                        case CameraEffects.Roll:
                            rolling = true;
                            rollAngle = p.roll.AsFloat() * sign;
                            rollIn = p.inSec.AsFloat();
                            rollHold = p.holdSec.AsFloat();
                            rollOut = p.outSec.AsFloat();
                            rollEase = p.ease;
                            rollTime = 0f;
                            break;
                        case CameraEffects.Blackout:
                            blackoutEnd = Mathf.Max(blackoutEnd, g * dt + p.holdSec.AsFloat());
                            break;
                        case CameraEffects.Reset:
                            if (phase == 1 || phase == 2)
                            {
                                fromCenter = center;
                                fromZoom = curZoom;
                                fromRoll = curRoll;
                                fromWeight = weight;
                                outSec = Mathf.Max(0f, p.outSec.AsFloat());
                                ease = p.ease;
                                phase = 3;
                                time = 0f;
                            }
                            break;
                    }
                }

                // 推进一帧 (LateUpdate)
                if (phase != 0)
                {
                    time += dt;
                    if (phase == 1)
                    {
                        float t = inSec > 0f ? time / inSec : 1f;
                        float e = CameraEasing.Evaluate(ease, t);
                        center = Vector2.LerpUnclamped(fromCenter, target, e);
                        curZoom = Mathf.LerpUnclamped(fromZoom, zoom, e);
                        curRoll = Mathf.LerpUnclamped(fromRoll, roll, e);
                        weight = Mathf.Clamp01(Mathf.Lerp(fromWeight, 1f, e));
                        if (t >= 1f)
                        {
                            phase = 2;
                            time = 0f;
                        }
                    }
                    else if (phase == 2)
                    {
                        center = target;
                        curZoom = zoom;
                        curRoll = roll;
                        weight = 1f;
                        if (!holdUntilEnd && time >= holdSec)
                        {
                            fromCenter = center;
                            fromZoom = curZoom;
                            fromRoll = curRoll;
                            fromWeight = weight;
                            phase = 3;
                            time = 0f;
                        }
                    }
                    else
                    {
                        float t = outSec > 0f ? time / outSec : 1f;
                        if (t >= 1f)
                        {
                            phase = 0;
                            weight = 0f;
                            curZoom = 1f;
                            curRoll = 0f;
                            free = false;
                        }
                        else
                        {
                            center = fromCenter;
                            curZoom = fromZoom;
                            curRoll = fromRoll;
                            weight = Mathf.Clamp01(Mathf.LerpUnclamped(fromWeight, 0f, CameraEasing.Evaluate(ease, t)));
                        }
                    }
                }

                if (rolling)
                {
                    rollTime += dt;
                    if (rollTime >= rollIn + rollHold + rollOut) rolling = false;
                }
            }

            float rollLayer = 0f;
            if (rolling)
            {
                float t = rollTime;
                if (t < rollIn) rollLayer = rollAngle * CameraEasing.Evaluate(rollEase, t / rollIn);
                else if ((t -= rollIn) < rollHold) rollLayer = rollAngle;
                else rollLayer = rollAngle * (1f - CameraEasing.Evaluate(rollEase, (t - rollHold) / rollOut));
            }

            float rawZoom = Mathf.Clamp(Mathf.Lerp(1f, curZoom, weight), CameraControllor.MinZoom, CameraControllor.MaxFreeZoomOut);
            float limited = Mathf.Min(rawZoom, CameraControllor.MaxZoomOut);
            float finalZoom = free ? Mathf.Lerp(limited, rawZoom, weight) : limited;
            return new PreviewCamera
            {
                Center = Vector2.Lerp(follow, center, weight),
                Size = original * finalZoom,
                Roll = curRoll * weight + rollLayer,
                Blackout = frame * dt < blackoutEnd
            };
        }

        private static float GameAspect()
        {
            Vector2 size = Handles.GetMainGameViewSize();
            return size.y > 0f ? size.x / size.y : 16f / 9f;
        }

        /// <summary>
        /// Scene 窗口切到正交正视，对准镜头取景 (略放大留边)
        /// </summary>
        private void FrameSceneView(PreviewCamera cam)
        {
            SceneView view = SceneView.lastActiveSceneView;
            if (view == null) return;
            view.in2DMode = false;
            SceneView.CameraSettings settings = view.cameraSettings;
            settings.dynamicClip = false;
            settings.nearClip = 0.01f;
            settings.farClip = 2000f;
            view.cameraSettings = settings;

            // SceneView.size 与正交尺寸的比例取决于窗口宽高比：用上次实测的比例换算 (首次按 1，下一次同步即修正)
            Camera sceneCam = view.camera;
            if (view.orthographic && sceneCam != null && sceneCam.orthographic && view.size > 0f)
            {
                _sceneOrthoRatio = sceneCam.orthographicSize / view.size;
            }
            float ratio = _sceneOrthoRatio > 0f ? _sceneOrthoRatio : 1f;
            float size = cam.Size * 1.15f / ratio;
            // 正交 Scene 相机位于 pivot 前方 2 × size 处：pivot 往后放，使相机退到最近的特效层 (EffectNearestZ) 之前，近景特效不被裁掉
            float pivotZ = Mathf.Min(0f, 2f * size - (BattleViewSpace.CameraDistance + 5f));
            view.LookAt(new Vector3(cam.Center.x, cam.Center.y, pivotZ), Quaternion.identity, size, true, true);
        }

        #endregion

        #region 预览区 (编辑器窗口内)

        /// <summary>
        /// 预览区相机：以战斗镜头取景为基准 (完整装下取景框)，可滚轮缩放、右键 / 中键平移；随镜头旋转
        /// </summary>
        private void PlacePaneCamera(Rect rect)
        {
            float paneAspect = rect.height > 0f ? rect.width / rect.height : 1f;
            float size = _previewCam.Size * Mathf.Max(1f, GameAspect() / paneAspect) * 1.08f / Mathf.Max(0.05f, _paneZoom);
            Transform t = _paneCamera.transform;
            t.rotation = Quaternion.Euler(0f, 0f, _previewCam.Roll);
            Vector3 pan = t.rotation * new Vector3(_panePan.x, _panePan.y, 0f);
            t.position = new Vector3(_previewCam.Center.x + pan.x, _previewCam.Center.y + pan.y, -(BattleViewSpace.CameraDistance + 1f));
            _paneCamera.orthographicSize = size;
            _paneCamera.aspect = paneAspect;

            // 叠加层相机按同样的取景换算到各自区域：战斗画面 (黄框) 对应叠加层的整幅画面，预览区的缩放 / 平移同比例带过去，不随镜头旋转
            foreach (PreviewOverlayRegion region in _previewRegions)
            {
                float k = _previewCam.Size > 0f ? region.Size / _previewCam.Size : 1f;
                region.Camera.transform.SetPositionAndRotation(region.Origin + new Vector3(_panePan.x * k, _panePan.y * k, -OverlayEffectLayer.CameraBack), Quaternion.identity);
                region.Camera.orthographicSize = size * k;
                region.Camera.aspect = paneAspect;
            }
        }

        private Vector2 WorldToPane(Rect rect, Vector3 world, Camera cam = null)
        {
            Vector3 vp = (cam != null ? cam : _paneCamera).WorldToViewportPoint(world);
            return new Vector2(rect.x + vp.x * rect.width, rect.y + (1f - vp.y) * rect.height);
        }

        /// <summary>
        /// 预览区坐标 -> 世界坐标 (z 取 worldZ 平面)；cam 为叠加层区域相机时换算到该区域
        /// </summary>
        private Vector3 PaneToWorld(Rect rect, Vector2 point, float worldZ, Camera cam = null)
        {
            Camera c = cam != null ? cam : _paneCamera;
            var vp = new Vector3((point.x - rect.x) / rect.width, 1f - (point.y - rect.y) / rect.height, worldZ - c.transform.position.z);
            Vector3 world = c.ViewportToWorldPoint(vp);
            world.z = worldZ;
            return world;
        }

        private void DrawScenePreviewPane(ActionData a, Rect rect)
        {
            Event e = Event.current;
            if (e.type == EventType.Layout) SyncPreview(a);
            if (_previewRoot == null || _paneCamera == null || rect.width < 4f || rect.height < 4f)
            {
                GUI.Label(rect, EditorApplication.isPlayingOrWillChangePlaymode ? "Play 模式下不预览" : "场景预览准备中…", EditorStyles.centeredGreyMiniLabel);
                return;
            }

            PlacePaneCamera(rect);
            HandlePaneInput(a, rect, e);
            if (e.type != EventType.Repaint) return;

            float ppp = EditorGUIUtility.pixelsPerPoint;
            int width = Mathf.Max(1, Mathf.RoundToInt(rect.width * ppp));
            int height = Mathf.Max(1, Mathf.RoundToInt(rect.height * ppp));
            if (_paneTexture == null || _paneTexture.width != width || _paneTexture.height != height)
            {
                if (_paneTexture != null)
                {
                    _paneTexture.Release();
                    DestroyImmediate(_paneTexture);
                }
                _paneTexture = new RenderTexture(width, height, 24) { hideFlags = HideFlags.DontSave, antiAliasing = 2 };
            }
            _paneCamera.targetTexture = _paneTexture;
            _paneCamera.Render();
            _paneCamera.targetTexture = null;
            foreach (PreviewOverlayRegion region in _previewRegions)
            {
                bool used = false;
                foreach (PreviewEffect effect in _previewEffects.Values) used |= effect.Visible && effect.Region == region;
                if (!used) continue;
                region.Camera.targetTexture = _paneTexture;
                region.Camera.Render();
                region.Camera.targetTexture = null;
            }
            GUI.DrawTexture(rect, _paneTexture, ScaleMode.StretchToFill, false);

            GUI.BeginClip(rect);
            DrawPaneOverlay(a, new Rect(0f, 0f, rect.width, rect.height));
            GUI.EndClip();
        }

        private void DrawPaneOverlay(ActionData a, Rect rect)
        {
            // 镜头取景框
            float halfH = _previewCam.Size;
            float halfW = halfH * GameAspect();
            Quaternion rot = Quaternion.Euler(0f, 0f, _previewCam.Roll);
            var c = new Vector3(_previewCam.Center.x, _previewCam.Center.y, 0f);
            Vector2[] dirs = { new Vector2(-1f, -1f), new Vector2(1f, -1f), new Vector2(1f, 1f), new Vector2(-1f, 1f), new Vector2(-1f, -1f) };
            var corners = new Vector3[dirs.Length];
            for (int i = 0; i < dirs.Length; i++)
            {
                Vector2 p = WorldToPane(rect, c + rot * new Vector3(dirs[i].x * halfW, dirs[i].y * halfH, 0f));
                corners[i] = new Vector3(p.x, p.y, 0f);
            }
            Handles.color = new Color(1f, 0.85f, 0.2f, 0.9f);
            Handles.DrawAAPolyLine(2f, corners);

            // 地面线
            Handles.color = new Color(1f, 1f, 1f, 0.2f);
            Handles.DrawLine(WorldToPane(rect, new Vector3(-16f, 0f, 0f)), WorldToPane(rect, new Vector3(16f, 0f, 0f)));

            if (_previewCam.Blackout) GUI.Label(new Rect(6f, 4f, 200f, 18f), "黑屏中 (地图隐藏)", EditorStyles.whiteMiniLabel);

            // 特效圆点 (选中的为黄色，可拖动)
            ActionEventData[] events = a.events ?? Array.Empty<ActionEventData>();
            bool selectedEvent = SelectionValid() && _selection.Kind == TrackKind.Event;
            foreach (KeyValuePair<int, PreviewEffect> pair in _previewEffects)
            {
                if (!pair.Value.Visible || pair.Value.Instance == null || pair.Key >= events.Length) continue;
                Vector2 p = WorldToPane(rect, pair.Value.Instance.transform.position, pair.Value.Region?.Camera);
                bool selected = selectedEvent && _selection.Index == pair.Key;
                Handles.color = Color.black;
                Handles.DrawSolidDisc(p, Vector3.forward, selected ? 7f : 5f);
                Handles.color = selected ? new Color(1f, 0.85f, 0.2f) : new Color(0.4f, 0.9f, 1f);
                Handles.DrawSolidDisc(p, Vector3.forward, selected ? 5.5f : 3.5f);
                GUI.Label(new Rect(p.x + 7f, p.y - 8f, 160f, 16f), $"#{pair.Key} {Path.GetFileName(events[pair.Key].asset)}", EditorStyles.whiteMiniLabel);
            }
        }

        /// <summary>
        /// 预览区交互：左键点特效圆点选中并拖动改位置；右键 / 中键平移、滚轮缩放；接受特效 prefab 拖入 (在当前帧新增，落点为位置)
        /// </summary>
        private void HandlePaneInput(ActionData a, Rect rect, Event e)
        {
            int id = GUIUtility.GetControlID(PaneControlHint, FocusType.Passive, rect);
            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseDown:
                    if (!rect.Contains(e.mousePosition)) return;
                    if (e.button == 0)
                    {
                        int hit = HitPaneEffect(a, rect, e.mousePosition);
                        if (hit < 0) return;
                        _selection = new ItemRef { Valid = true, Kind = TrackKind.Event, Index = hit };
                        _paneDragIndex = hit;
                        GUIUtility.hotControl = id;
                        GUI.FocusControl(null);
                        e.Use();
                    }
                    else if (e.button == 1 || e.button == 2)
                    {
                        _paneDragIndex = -1;
                        GUIUtility.hotControl = id;
                        e.Use();
                    }
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != id) return;
                    if (_paneDragIndex >= 0)
                    {
                        if (a.events != null && _paneDragIndex < a.events.Length &&
                            _previewEffects.TryGetValue(_paneDragIndex, out PreviewEffect effect) && effect.Instance != null)
                        {
                            ApplyEffectPosition(a, _paneDragIndex, PaneToWorld(rect, e.mousePosition, effect.Instance.transform.position.z, effect.Region?.Camera));
                        }
                    }
                    else
                    {
                        float unitsPerPoint = _paneCamera.orthographicSize * 2f / rect.height;
                        _panePan += new Vector2(-e.delta.x, e.delta.y) * unitsPerPoint;
                    }
                    e.Use();
                    Repaint();
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl != id) return;
                    GUIUtility.hotControl = 0;
                    _paneDragIndex = -1;
                    _sceneDragGroup = -1;
                    e.Use();
                    break;
                case EventType.ScrollWheel:
                    if (!rect.Contains(e.mousePosition)) return;
                    _paneZoom = Mathf.Clamp(_paneZoom * (1f - e.delta.y * 0.05f), 0.1f, 10f);
                    e.Use();
                    Repaint();
                    break;
                case EventType.DragUpdated:
                case EventType.DragPerform:
                    if (!rect.Contains(e.mousePosition)) return;
                    List<GameObject> prefabs = DraggedPrefabs();
                    if (prefabs.Count == 0) return;
                    DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
                    if (e.type == EventType.DragPerform)
                    {
                        DragAndDrop.AcceptDrag();
                        Vector3 point = PaneToWorld(rect, e.mousePosition, 0f);
                        Vector3 feet = BattleViewSpace.GroundToWorld(0f, 0f);
                        var offset = new Vector2Int(Mathf.RoundToInt((point.x - feet.x) / BattleViewSpace.PixelToWorld * PreviewSign), Mathf.RoundToInt((point.y - feet.y) / BattleViewSpace.PixelToWorld));
                        AddEffectEvents(a, prefabs, _frame, offset);
                    }
                    e.Use();
                    break;
            }
        }

        /// <summary>
        /// 预览区坐标下最近的可见特效圆点 (10 像素内)，没有返回 -1
        /// </summary>
        private int HitPaneEffect(ActionData a, Rect rect, Vector2 mouse)
        {
            int best = -1;
            float bestDist = 10f;
            int count = a.events?.Length ?? 0;
            foreach (KeyValuePair<int, PreviewEffect> pair in _previewEffects)
            {
                if (!pair.Value.Visible || pair.Value.Instance == null || pair.Key >= count) continue;
                float d = Vector2.Distance(WorldToPane(rect, pair.Value.Instance.transform.position, pair.Value.Region?.Camera), mouse);
                if (d >= bestDist) continue;
                bestDist = d;
                best = pair.Key;
            }
            return best;
        }

        #endregion

        #region Scene 窗口交互

        private void OnPreviewSceneGUI(SceneView view)
        {
            if (!_scenePreview || _previewRoot == null) return;
            ActionData a = Current;
            if (a == null) return;

            Event e = Event.current;
            if (e.rawType == EventType.MouseUp) _sceneDragGroup = -1;

            DrawCameraFrame(_previewCam);
            Handles.color = new Color(1f, 1f, 1f, 0.25f);
            Handles.DrawLine(new Vector3(-16f, 0f, 0f), new Vector3(16f, 0f, 0f));

            ActionEventData[] events = a.events ?? Array.Empty<ActionEventData>();
            bool selectedEvent = SelectionValid() && _selection.Kind == TrackKind.Event;
            foreach (KeyValuePair<int, PreviewEffect> pair in _previewEffects)
            {
                int index = pair.Key;
                PreviewEffect effect = pair.Value;
                if (!effect.Visible || effect.Instance == null || index >= events.Length) continue;

                Vector3 pos = effect.Instance.transform.position;
                float size = HandleUtility.GetHandleSize(pos) * 0.09f;
                bool selected = selectedEvent && _selection.Index == index;
                Handles.color = selected ? new Color(1f, 0.85f, 0.2f) : new Color(0.4f, 0.9f, 1f);
                Handles.Label(pos + Vector3.up * size * 1.5f, $"#{index} {Path.GetFileName(events[index].asset)}", EditorStyles.whiteMiniLabel);

                if (selected)
                {
                    EditorGUI.BeginChangeCheck();
                    Vector3 moved = Handles.Slider2D(pos, Vector3.forward, Vector3.right, Vector3.up, size * 1.4f, Handles.CircleHandleCap, Vector2.zero);
                    if (EditorGUI.EndChangeCheck()) ApplyEffectPosition(a, index, moved);
                }
                else if (Handles.Button(pos, Quaternion.identity, size, size * 1.2f, Handles.DotHandleCap))
                {
                    _selection = new ItemRef { Valid = true, Kind = TrackKind.Event, Index = index };
                    Repaint();
                }
            }

            HandleSceneDragAndDrop(a, e);
        }

        private void DrawCameraFrame(PreviewCamera cam)
        {
            float halfH = cam.Size;
            float halfW = cam.Size * GameAspect();
            Quaternion rot = Quaternion.Euler(0f, 0f, cam.Roll);
            Vector3 c = new Vector3(cam.Center.x, cam.Center.y, 0f);
            Vector3[] corners =
            {
                c + rot * new Vector3(-halfW, -halfH, 0f),
                c + rot * new Vector3(halfW, -halfH, 0f),
                c + rot * new Vector3(halfW, halfH, 0f),
                c + rot * new Vector3(-halfW, halfH, 0f),
                c + rot * new Vector3(-halfW, -halfH, 0f),
            };
            Handles.color = new Color(1f, 0.85f, 0.2f, 0.9f);
            Handles.DrawAAPolyLine(3f, corners);
            string label = cam.Blackout ? $"镜头 (近似) 第 {_frame} 帧 · 黑屏中" : $"镜头 (近似) 第 {_frame} 帧";
            Handles.Label(corners[3], label, EditorStyles.whiteBoldLabel);
        }

        private static List<GameObject> DraggedPrefabs()
        {
            var prefabs = new List<GameObject>();
            foreach (Object obj in DragAndDrop.objectReferences)
            {
                if (obj is GameObject go && EditorUtility.IsPersistent(go)) prefabs.Add(go);
            }
            return prefabs;
        }

        /// <summary>
        /// 从 Project 拖特效 prefab 到 Scene 窗口：在当前帧新增独立特效，位置为落点 (相对脚底的像素偏移)
        /// </summary>
        private void HandleSceneDragAndDrop(ActionData a, Event e)
        {
            if (e.type != EventType.DragUpdated && e.type != EventType.DragPerform) return;
            List<GameObject> prefabs = DraggedPrefabs();
            if (prefabs.Count == 0) return;

            DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
            if (e.type == EventType.DragPerform)
            {
                DragAndDrop.AcceptDrag();
                Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
                Vector3 point = Mathf.Abs(ray.direction.z) > 1e-5f ? ray.origin + ray.direction * (-ray.origin.z / ray.direction.z) : ray.origin;
                var offset = new Vector2Int(Mathf.RoundToInt(point.x / BattleViewSpace.PixelToWorld * PreviewSign), Mathf.RoundToInt(point.y / BattleViewSpace.PixelToWorld));
                AddEffectEvents(a, prefabs, _frame, offset);
            }
            e.Use();
        }

        partial void HandleEventTrackDragAndDrop(Rect eventTrackRect, int total)
        {
            Event e = Event.current;
            if ((e.type != EventType.DragUpdated && e.type != EventType.DragPerform) || !eventTrackRect.Contains(e.mousePosition)) return;
            List<GameObject> prefabs = DraggedPrefabs();
            ActionData a = Current;
            if (prefabs.Count == 0 || a == null) return;

            DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
            if (e.type == EventType.DragPerform)
            {
                DragAndDrop.AcceptDrag();
                AddEffectEvents(a, prefabs, FrameAt(e.mousePosition.x, total), Vector2Int.zero);
            }
            e.Use();
        }

        private void AddEffectEvents(ActionData a, List<GameObject> prefabs, int frame, Vector2Int offset)
        {
            var keys = new List<string>();
            foreach (GameObject prefab in prefabs)
            {
                string key = EffectKey(prefab);
                if (key == null)
                {
                    EditorUtility.DisplayDialog("动作编辑器", $"{AssetDatabase.GetAssetPath(prefab)} 不在本角色包、基础包或 {AssetAddress.ResRoot} 下，运行时找不到。\n请先把特效放进角色包的 Effect/ 目录。", "确定");
                    continue;
                }
                keys.Add(key);
            }
            if (keys.Count == 0) return;

            Undo.RecordObject(_state, "添加特效");
            foreach (string key in keys)
            {
                a.events = Append(a.events, new ActionEventData { frame = frame, type = nameof(ActionEventType.Effect), asset = key, offset = offset });
            }
            MarkDirty();
            _frame = frame;
            _selection = new ItemRef { Valid = true, Kind = TrackKind.Event, Index = a.events.Length - 1 };
            Repaint();
        }

        /// <summary>
        /// 特效 prefab 在本角色运行时的 key：本包 / 基础包资源表中的 key (未刷新时按包内相对路径)，或 Res 下的全局地址；都不是返回 null
        /// </summary>
        private string EffectKey(GameObject prefab)
        {
            string path = AssetDatabase.GetAssetPath(prefab);
            for (CharacterManifest m = _manifest; m != null; m = m.ResolvedBasePackage)
            {
                foreach (CharacterResource resource in m.resources)
                {
                    if (resource.asset == prefab) return resource.key;
                }
                string root = CharacterPackages.PackageRoot(m) + "/";
                if (path.StartsWith(root, StringComparison.Ordinal)) return StripExtension(path.Substring(root.Length));
            }
            return path.StartsWith(AssetAddress.ResRoot, StringComparison.Ordinal) ? StripExtension(path.Substring(AssetAddress.ResRoot.Length)) : null;
        }

        private static string StripExtension(string path)
        {
            int dot = path.LastIndexOf('.');
            return dot > path.LastIndexOf('/') ? path.Substring(0, dot) : path;
        }

        #endregion

        #region 属性面板

        partial void DrawScenePreviewInspector(ActionData a)
        {
            if (a.events == null || _selection.Index < 0 || _selection.Index >= a.events.Length) return;
            int index = _selection.Index;
            ActionEventData ev = a.events[index];
            if (ParseEventType(ev) != ActionEventType.Effect) return;

            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("特效", EditorStyles.boldLabel);

            GameObject current = ResolveEffectPrefab(ev.asset);
            GameObject picked = (GameObject)EditorGUILayout.ObjectField("prefab", current, typeof(GameObject), false);
            if (picked != current && picked != null)
            {
                string key = EffectKey(picked);
                if (key == null)
                {
                    EditorUtility.DisplayDialog("动作编辑器", $"{AssetDatabase.GetAssetPath(picked)} 不在本角色包、基础包或 {AssetAddress.ResRoot} 下。", "确定");
                }
                else
                {
                    Undo.RecordObject(_state, "更换特效");
                    ev.asset = key;
                    a.events[index] = ev;
                    MarkDirty();
                    GUIUtility.ExitGUI();
                }
            }
            else if (current == null && !string.IsNullOrEmpty(ev.asset))
            {
                EditorGUILayout.HelpBox($"找不到特效 {ev.asset}", MessageType.Error);
            }

            string mode = ev.overlay ? $"最上层 (overlay，镜头倍率 {OverlayZoomOf(ev):0.##})：offset 相对画面中心{(ev.bind ? " (bind：相对角色在画面上的位置)" : string.Empty)}，不随镜头移动 / 缩放 / 旋转"
                : ev.worldPos.IsSet ? "世界坐标 (worldPos)：拖动改横向与高度"
                : ev.screen ? "画面 (screen)：offset 相对触发时的镜头中心"
                : IsFollow(ev) ? "跟随角色 (bind)：offset 相对锚点，随角色移动"
                : "触发位置：offset 相对触发帧的锚点 / 脚底，之后不随角色移动";
            EditorGUILayout.HelpBox(mode, MessageType.None);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("复制事件"))
                {
                    Undo.RecordObject(_state, "复制特效事件");
                    a.events = Append(a.events, ev);
                    MarkDirty();
                    _selection = new ItemRef { Valid = true, Kind = TrackKind.Event, Index = a.events.Length - 1 };
                    GUIUtility.ExitGUI();
                }
                GUI.enabled = _scenePreview && _previewEffects.TryGetValue(index, out PreviewEffect shown) && shown.Visible;
                if (GUILayout.Button("Scene 中定位") && _previewEffects.TryGetValue(index, out PreviewEffect effect) && SceneView.lastActiveSceneView != null)
                {
                    SceneView.lastActiveSceneView.LookAt(effect.Instance.transform.position);
                }
                GUI.enabled = true;
            }

            // 同一特效在本动作里多次触发 (如 408 每 10 帧一次) 时，拖动只改当前这一条：提供一键同步位置
            int same = 0, differ = 0;
            for (int i = 0; i < a.events.Length; i++)
            {
                if (i == index || a.events[i].asset != ev.asset || ParseEventType(a.events[i]) != ActionEventType.Effect) continue;
                same++;
                if (a.events[i].offset != ev.offset || a.events[i].depth != ev.depth) differ++;
            }
            if (same > 0)
            {
                if (differ > 0) EditorGUILayout.HelpBox($"本动作里还有 {same} 条 {Path.GetFileName(ev.asset)} 事件，其中 {differ} 条的位置 / 前后层次与这条不同；拖动只改当前这一条。", MessageType.Warning);
                GUI.enabled = differ > 0;
                if (GUILayout.Button($"把 offset 与 depth 同步到其余 {same} 条 {Path.GetFileName(ev.asset)}"))
                {
                    Undo.RecordObject(_state, "同步特效位置");
                    for (int i = 0; i < a.events.Length; i++)
                    {
                        if (i == index || a.events[i].asset != ev.asset || ParseEventType(a.events[i]) != ActionEventType.Effect) continue;
                        ActionEventData other = a.events[i];
                        other.offset = ev.offset;
                        other.depth = ev.depth;
                        a.events[i] = other;
                    }
                    MarkDirty();
                    GUIUtility.ExitGUI();
                }
                GUI.enabled = true;
            }

            if (!_scenePreview) EditorGUILayout.HelpBox("开启时间轴上方的「场景预览」后，可在预览区或 Scene 窗口点选、拖动特效；从 Project 拖 prefab 到预览区、Scene 窗口或事件轨新增特效。", MessageType.Info);
            else if (ev.frame > _frame) EditorGUILayout.HelpBox($"该特效在第 {ev.frame} 帧触发，当前第 {_frame} 帧还没出现。", MessageType.None);
        }

        #endregion
    }
}
