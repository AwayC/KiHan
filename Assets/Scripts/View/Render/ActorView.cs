using System.Collections.Generic;
using KiHan.Asset;
using KiHan.Config;
using KiHan.Logic;
using KiHan.Math;
using Managers;
using UnityEngine;

namespace KiHan.View.Render
{
    /// <summary>
    /// 角色表现层视图：只读绑定的 CharacterObj，不回写任何逻辑数据
    ///
    /// 节点结构 (代码构建，全部不旋转)：
    /// ActorView (地面锚点，BattleViewSpace.GroundToWorld)
    ///   ├ 脚下阴影 (CharacterFootShadow，略微后移，不随跳跃升高)
    ///   └ Body (本地 Y = 逻辑高度 z；挂接特效的父节点)
    ///       └ Sprite (帧偏移 + 主精灵) └ ExtraLayer_n (额外图层)
    ///       └ 3D 模型 (角色包清单 model，可选：当前动画填了 ModelClip 时不画精灵、按动画帧采样模型片段，帧库只提供判定盒与锚点)
    ///
    /// 时序：位置在相邻两个逻辑帧快照之间插值 (滞后一帧，任意渲染帧率平滑)；
    /// 精灵帧与朝向直接读取逻辑当前状态 (素材帧率与逻辑帧率一致，逐帧精确)
    /// </summary>
    public class ActorView : MonoBehaviour
    {
        private const string SpriteMaterialPath = "Render/SpriteZWriteAlphaTest";

        /// <summary>
        /// 额外图层每级 OrderOffset 朝相机 (-Z) 前移的距离
        /// </summary>
        private const float LayerDepthStep = 0.001f;

        /// <summary>
        /// 同纵深角色的前后裁决：按 EntityId 分档朝相机 (-Z) 前移，EntityId 越大越靠前。
        /// 每档间距大于额外图层的深度跨度 (OrderOffset ±1 → ±LayerDepthStep)，保证两个角色整体前后分开、不交叉穿插；
        /// 最大偏移 (ActorDepthSlots - 1) × ActorDepthStep 小于 ActionEffectOffset，不会盖过同纵深其他角色的动作特效
        /// </summary>
        private const float ActorDepthStep = 0.004f;
        private const int ActorDepthSlots = 8;

        /// <summary>
        /// 替身虚化 (CharacterObj.IsPhantom) 时角色精灵的透明度
        /// </summary>
        private const float PhantomAlpha = 0.45f;

        private static Material _spriteMaterial;

        public CharacterObj Character { get; private set; }

        /// <summary>
        /// 随角色位移与离地高度移动的节点，跟随型特效挂在此节点下
        /// </summary>
        public Transform Body { get; private set; }

        private SpriteRenderer _mainRenderer;
        private ActorModel _model;

        /// <summary>
        /// 模型所属角色包清单 (每帧读取 modelOffset，Play 模式下改清单即时生效)
        /// </summary>
        private CharacterManifest _modelManifest;

        /// <summary>
        /// 本角色在场时相机取景需要的放大倍数 (当前动画用模型绘制时为角色包清单 cameraZoomOut，每帧读取，Play 模式下改清单即时生效；否则为 1)
        /// </summary>
        public float CameraZoomOut => ModelActive && Character.Spawn == null ? Mathf.Max(1f, _modelManifest.cameraZoomOut) : 1f;

        private readonly List<SpriteRenderer> _extraRenderers = new List<SpriteRenderer>();
        private ActorAfterimages _afterimages;
        private CharacterFootShadow _footShadow;

        private ActorTwisterSwirl _swirl;

        // 逻辑帧快照 (x 横向, y 纵深, z 高度)
        private Vector3 _prevLogicPos;
        private Vector3 _currLogicPos;

        /// <summary>
        /// 本角色触发的需要跟踪的动作事件特效：跟随型按锚点逐帧定位，所属动作结束时可提前停止
        /// </summary>
        private struct BoundEffect
        {
            public int EffectId;
            public bool Follow;
            public string Anchor;
            public Vector2Int Offset;

            /// <summary>
            /// 相对角色的世界 Z 偏移 (已含默认的身前偏移与范围限制)
            /// </summary>
            public float Depth;
            public Vector2Int LastAnchor;

            /// <summary>
            /// 只在当前帧有锚点时显示 (Buff anchorOnly)：没有锚点的帧隐藏，重新出现时在锚点处重启拖尾
            /// </summary>
            public bool AnchorOnly;
            public bool Hidden;
            public int ActionSerial;
            public bool StopOnActionEnd;

            /// <summary>
            /// Buff 层编号 (0 表示不是 Buff 特效)：Buff 到期时按编号停止
            /// </summary>
            public int BuffSerial;

            /// <summary>
            /// 动作特效的实例名 (StopEffect 按名停止)，为空表示未命名
            /// </summary>
            public string Instance;
        }

        private readonly List<BoundEffect> _boundEffects = new List<BoundEffect>(4);

        private static Material SpriteMaterial
        {
            get
            {
                if (_spriteMaterial == null) _spriteMaterial = AssetManager.Instance.Load<Material>(SpriteMaterialPath);
                return _spriteMaterial;
            }
        }

        /// <summary>
        /// 为逻辑角色创建视图
        /// </summary>
        public static ActorView Create(CharacterObj character)
        {
            var go = new GameObject($"{character.name}_View");
            var view = go.AddComponent<ActorView>();
            view.Build();
            view.BuildModel(character);
            view.Bind(character);
            return view;
        }

        private void Build()
        {
            _footShadow = gameObject.AddComponent<CharacterFootShadow>();

            Body = new GameObject("Body").transform;
            Body.SetParent(transform, false);
            // 只缩放 Body 自身：其 localPosition (离地高度) 不受影响，子节点 (精灵/图层/跟随特效) 整体缩放
            Body.localScale = Vector3.one * BattleViewSpace.CharacterScale;

            var spriteGo = new GameObject("Sprite");
            spriteGo.transform.SetParent(Body, false);
            _mainRenderer = spriteGo.AddComponent<SpriteRenderer>();
            _mainRenderer.sharedMaterial = SpriteMaterial;
        }

        /// <summary>
        /// 3D 模型角色：模型实例挂在 Body 下 (随朝向镜像由 ActorModel 处理)；简单生成物 (投射物) 用自己的帧库精灵，分身 (Actor 生成物) 同本体
        /// </summary>
        private void BuildModel(CharacterObj character)
        {
            if (character.Spawn != null && character.Spawn.type != SpawnType.Actor) return;
            CharacterManifest manifest = CharacterRegistry.Find(character.CharacterId);
            if (manifest == null || manifest.model == null) return;

            GameObject go = Instantiate(manifest.model, Body, false);
            go.transform.localScale = Vector3.one * (manifest.modelScale > 0f ? manifest.modelScale : 1f);
            _model = go.GetComponent<ActorModel>();
            if (_model == null)
            {
                Debug.LogError($"[ActorView] 角色 {character.CharacterId} 的模型 {manifest.model.name} 根节点没有 ActorModel");
                Destroy(go);
                return;
            }
            _model.Init();
            _modelManifest = manifest;
        }

        private void Bind(CharacterObj character)
        {
            Character = character;
            EnsureExtraRenderers(MaxExtraLayers(character));
            _currLogicPos = ReadLogicPos();
            _prevLogicPos = _currLogicPos;
            // 简单生成物 (投射物) 没有脚下阴影
            _footShadow.EnableShadow = character.Hittable;
            _footShadow.InitShadow(character.TeamId);
            ApplyTransform(_currLogicPos);
            RenderFrame();
        }

        /// <summary>
        /// 复用视图：绑定到 (重新生成的) 逻辑实体并显示
        /// </summary>
        public void Rebind(CharacterObj character)
        {
            gameObject.SetActive(true);
            Bind(character);
        }

        /// <summary>
        /// 实体移出战场：停止跟随特效并隐藏，保留节点与阴影供下次复用
        /// </summary>
        public void Hide()
        {
            StopBoundEffects();
            _afterimages?.Clear();
            _swirl?.Stop();
            Character = null;
            gameObject.SetActive(false);
        }

        /// <summary>
        /// 动作事件 Afterimage：留下当前帧的残影 (首次使用时创建残影节点)
        /// </summary>
        public void StartAfterimage(in AfterimageEventInfo info)
        {
            // 残影复制精灵，用 3D 模型绘制时不支持
            if (ModelActive) return;
            if (_afterimages == null) _afterimages = new ActorAfterimages(_mainRenderer, transform);
            // 表现事件先于本帧 LateUpdate 处理，主精灵还是上一次绘制的图：先按逻辑当前帧刷新再复制，否则留下的是上一帧
            RenderFrame();
            _afterimages.Start(info);
        }

        /// <summary>
        /// 动作事件 Distort：开始 (或以新参数重新开始) 虚化；duration 为 0 时立即结束
        /// </summary>
        public void StartDistort(in ViewEvent evt)
        {
            if (_swirl == null) _swirl = new ActorTwisterSwirl(Body);
            _swirl.Start(evt);
        }

        private void OnDestroy()
        {
            _afterimages?.Destroy();
            _swirl?.Destroy();
        }

        /// <summary>
        /// 登记本角色触发的特效
        /// </summary>
        /// <param name="follow">跟随型 (特效已由 EffectManager 挂到 Body 下)：逐帧对齐锚点并随朝向镜像；否则只跟踪停止条件</param>
        /// <param name="depth">跟随型相对角色的世界 Z 偏移 (负值在身前)</param>
        public void AttachEffect(int effectId, bool follow, string anchor, Vector2Int offset, float depth, int actionSerial, bool stopOnActionEnd,
            int buffSerial = 0, string instance = null, bool anchorOnly = false)
        {
            _boundEffects.Add(new BoundEffect
            {
                EffectId = effectId,
                Follow = follow,
                Anchor = anchor,
                Offset = offset,
                Depth = depth,
                AnchorOnly = anchorOnly && !string.IsNullOrEmpty(anchor),
                ActionSerial = actionSerial,
                StopOnActionEnd = stopOnActionEnd,
                BuffSerial = buffSerial,
                Instance = instance
            });
            UpdateBoundEffects();
            // 跟随特效到这里才对齐锚点与纵深：在最终位置重启拖尾 (EffectView.Init 时先关着)
            if (follow && EffectManager.Instance.TryGetEffect(effectId, out EffectView view)) view.RestartTrails();
        }

        /// <summary>
        /// 动作事件 StopEffect：停止实例名为 instance 的动作特效；"*" 停止已登记的全部动作特效 (Buff 特效除外)
        /// </summary>
        public void StopNamedEffects(string instance)
        {
            if (string.IsNullOrEmpty(instance)) return;
            bool all = instance == "*";
            for (int i = _boundEffects.Count - 1; i >= 0; i--)
            {
                BoundEffect bound = _boundEffects[i];
                if (bound.BuffSerial != 0 || (!all && bound.Instance != instance)) continue;
                EffectManager.Instance.StopEffect(bound.EffectId);
                _boundEffects.RemoveAt(i);
            }
        }

        /// <summary>
        /// 动作事件 DetachEffect：实例名为 instance 的跟随特效脱离本角色，保持当前世界位置与朝向播完 (不再受停止条件约束)
        /// </summary>
        public void DetachNamedEffects(string instance)
        {
            if (string.IsNullOrEmpty(instance)) return;
            EffectManager effects = EffectManager.Instance;
            for (int i = _boundEffects.Count - 1; i >= 0; i--)
            {
                BoundEffect bound = _boundEffects[i];
                if (bound.BuffSerial != 0 || bound.Instance != instance) continue;
                if (bound.Follow && effects.TryGetEffect(bound.EffectId, out EffectView view)) view.Detach();
                _boundEffects.RemoveAt(i);
            }
        }

        /// <summary>
        /// Buff 到期：停止该层的循环特效
        /// </summary>
        public void StopBuffEffect(int buffSerial)
        {
            for (int i = _boundEffects.Count - 1; i >= 0; i--)
            {
                if (_boundEffects[i].BuffSerial != buffSerial) continue;
                EffectManager.Instance.StopEffect(_boundEffects[i].EffectId);
                _boundEffects.RemoveAt(i);
            }
        }

        /// <summary>
        /// 角色全部动画帧中额外图层的最大数量 (绑定时一次性预建渲染节点，局内不再新建)
        /// </summary>
        private static int MaxExtraLayers(CharacterObj character)
        {
            FrameAnimator anim = character.action != null ? character.action.anim : null;
            if (anim == null) return 0;

            int max = 0;
            foreach (AnimationFrameData data in anim.Anims)
            {
                for (int i = 0; i < data.Steps.Count; i++)
                {
                    SpriteFrameData frame = data.GetCurrentFrameData(i);
                    if (frame != null && frame.ExtraLayers != null && frame.ExtraLayers.Count > max) max = frame.ExtraLayers.Count;
                }
            }
            return max;
        }

        /// <summary>
        /// 每个逻辑帧结算后调用：推进插值快照；从隐藏 (放逐 / 动作 hidden 区间) 重新出现的这一帧不插值，
        /// 避免在隐藏前的位置闪一下再滑到出现的位置
        /// </summary>
        public void OnLogicTick()
        {
            bool hidden = BodyHidden;
            Vector3 next = ReadLogicPos();
            _prevLogicPos = _wasHidden && !hidden ? next : _currLogicPos;
            _currLogicPos = next;
            _wasHidden = hidden;
        }

        private bool _wasHidden;

        /// <summary>
        /// 本体不画：被放逐，或处于动作的 hidden 区间
        /// </summary>
        private bool BodyHidden => Character.Hurt == HurtState.Banished || (Character.action != null && Character.action.BodyHidden);

        /// <summary>
        /// 逻辑位置被瞬间改变 (如训练场瞬移) 后调用：插值起点与终点都对齐到当前逻辑位置并立即摆放，不从旧位置滑过去
        /// </summary>
        public void SnapToLogic()
        {
            _currLogicPos = ReadLogicPos();
            _prevLogicPos = _currLogicPos;
            ApplyTransform(_currLogicPos);
        }

        /// <summary>
        /// 销毁前归还对象池资源
        /// </summary>
        public void Release()
        {
            StopBoundEffects();
            _footShadow.RecycleShadow();
            Character = null;
        }

        private Vector3 ReadLogicPos()
        {
            FPVector3 p = Character.motion.Position;
            return new Vector3(p.x.AsFloat(), p.y.AsFloat(), p.z.AsFloat());
        }

        private void LateUpdate()
        {
            if (Character == null) return;

            // 按定时器相位插值 (LockstepManager.TickAlpha)：逻辑帧在渲染帧中的执行时机有抖动，按执行时的 Time.time 计会一帧停一帧跳
            float alpha = LockstepManager.Instance.TickAlpha;
            ApplyTransform(Vector3.Lerp(_prevLogicPos, _currLogicPos, alpha));
            RenderFrame();
            _afterimages?.Tick(Time.deltaTime);
            _swirl?.Tick(Time.deltaTime, Character.action != null ? Character.action.ActionSerial : 0, BodyHidden);
            UpdateBoundEffects();
        }

        /// <summary>
        /// 跟随特效逐帧定位到当前动画帧的锚点 (锚点本帧缺失时沿用上次位置；anchorOnly 的特效改为隐藏) 并随朝向镜像；
        /// 特效已自然结束则注销，所属动作已结束且要求停止时提前回收
        /// </summary>
        private void UpdateBoundEffects()
        {
            if (_boundEffects.Count == 0) return;

            EffectManager effects = EffectManager.Instance;
            int serial = Character.action != null ? Character.action.ActionSerial : 0;
            FrameAnimator anim = Character.action != null ? Character.action.anim : null;
            SpriteFrameData frame = anim != null && anim.CurrentAnimData != null ? anim.CurrentAnimData.GetCurrentFrameData(anim.CurrentStepIndex) : null;
            bool flip = Character.FacingLeft;

            for (int i = _boundEffects.Count - 1; i >= 0; i--)
            {
                BoundEffect bound = _boundEffects[i];
                if (!effects.TryGetEffect(bound.EffectId, out EffectView view))
                {
                    _boundEffects.RemoveAt(i);
                    continue;
                }

                if (bound.StopOnActionEnd && bound.ActionSerial != serial)
                {
                    effects.StopEffect(bound.EffectId);
                    _boundEffects.RemoveAt(i);
                    continue;
                }

                if (!bound.Follow) continue;

                bool appeared = false;
                if (!string.IsNullOrEmpty(bound.Anchor))
                {
                    bool found = TryGetAnchor(frame, bound.Anchor, out Vector2Int anchor);
                    if (found) bound.LastAnchor = anchor;
                    if (bound.AnchorOnly && bound.Hidden == found)
                    {
                        bound.Hidden = !found;
                        appeared = found;
                        view.gameObject.SetActive(found);
                    }
                    _boundEffects[i] = bound;
                    if (bound.Hidden) continue;
                }

                Vector2Int px = bound.LastAnchor + bound.Offset;
                Transform t = view.transform;
                t.localPosition = new Vector3(
                    (flip ? -px.x : px.x) * BattleViewSpace.PixelToWorld,
                    px.y * BattleViewSpace.PixelToWorld,
                    bound.Depth / BattleViewSpace.CharacterScale);

                Vector3 scale = t.localScale;
                scale.x = flip ? -Mathf.Abs(scale.x) : Mathf.Abs(scale.x);
                t.localScale = scale;
                if (appeared) view.RestartTrails();
            }
        }

        private static bool TryGetAnchor(SpriteFrameData frame, string name, out Vector2Int position)
        {
            position = Vector2Int.zero;
            if (frame == null || frame.EffectAnchors == null) return false;
            for (int i = 0; i < frame.EffectAnchors.Count; i++)
            {
                EffectAnchorInfo a = frame.EffectAnchors[i];
                if (a != null && a.Name == name)
                {
                    position = a.Position;
                    return true;
                }
            }
            return false;
        }

        private void StopBoundEffects()
        {
            EffectManager effects = EffectManager.Instance;
            for (int i = 0; i < _boundEffects.Count; i++)
            {
                effects.StopEffect(_boundEffects[i].EffectId);
            }
            _boundEffects.Clear();
        }

        private void ApplyTransform(Vector3 logicPos)
        {
            // 纵深相同时世界 Z 相同，ZTest LEqual 下两者像素谁覆盖谁取决于不稳定的绘制顺序 (互相穿插/闪烁)，加档位偏移打破平局
            float depthBias = (Character.EntityId & (ActorDepthSlots - 1)) * ActorDepthStep;
            transform.position = BattleViewSpace.GroundToWorld(logicPos.x, logicPos.y) + new Vector3(0f, 0f, -depthBias);
            Body.localPosition = new Vector3(0f, logicPos.z, 0f);
        }

        private void RenderFrame()
        {
            FrameAnimator anim = Character.action != null ? Character.action.anim : null;
            SpriteFrameData frame = anim != null && anim.CurrentAnimData != null
                ? anim.CurrentAnimData.GetCurrentFrameData(anim.CurrentStepIndex)
                : null;

            // 动作 hidden 区间 (原版消失 → 瞬移 → 出现) 与被放逐期间：本体、额外图层与脚下阴影都隐藏
            bool hidden = BodyHidden;
            bool shadow = Character.Hittable && !hidden;
            if (_footShadow.EnableShadow != shadow) _footShadow.EnableShadow = shadow;

            if (ModelActive)
            {
                RenderModel(anim, hidden);
                return;
            }
            if (_model != null && _model.gameObject.activeSelf) _model.gameObject.SetActive(false);

            if (hidden || frame == null || frame.Sprite == null)
            {
                _mainRenderer.enabled = false;
                HideExtraLayers(0);
                return;
            }

            bool flip = Character.FacingLeft;
            float alpha = Character.IsPhantom ? PhantomAlpha : 1f;
            _mainRenderer.enabled = true;
            _mainRenderer.sprite = frame.Sprite;
            _mainRenderer.flipX = flip;
            if (_mainRenderer.color.a != alpha) _mainRenderer.color = new Color(1f, 1f, 1f, alpha);
            _mainRenderer.transform.localPosition = new Vector3(
                (flip ? -frame.Offset.x : frame.Offset.x) * BattleViewSpace.PixelToWorld,
                frame.Offset.y * BattleViewSpace.PixelToWorld,
                0f);

            RenderExtraLayers(frame, flip, alpha);
        }

        /// <summary>
        /// 当前动画用 3D 模型绘制：角色包配置了模型且当前动画填了 ModelClip (没填的动画画帧库精灵，如带土开大前的动作)
        /// </summary>
        private bool ModelActive
        {
            get
            {
                if (_model == null || Character == null || Character.action == null || Character.action.anim == null) return false;
                AnimationFrameData data = Character.action.anim.CurrentAnimData;
                return data != null && !string.IsNullOrEmpty(data.ModelClip);
            }
        }

        /// <summary>
        /// 3D 模型：按当前动画的模型片段与已播放的动画帧采样 (素材帧率 RENDER_FPS)，hidden 区间隐藏整个模型
        /// </summary>
        private void RenderModel(FrameAnimator anim, bool hidden)
        {
            _mainRenderer.enabled = false;
            HideExtraLayers(0);
            bool show = !hidden;
            if (_model.gameObject.activeSelf != show) _model.gameObject.SetActive(show);
            Vector2 offset = _modelManifest.modelOffset;
            _model.transform.localPosition = new Vector3(
                (Character.FacingLeft ? -offset.x : offset.x) * BattleViewSpace.PixelToWorld, offset.y * BattleViewSpace.PixelToWorld, 0f);
            if (show)
            {
                AnimationFrameData data = anim.CurrentAnimData;
                _model.Sample(data.ModelClip, Character.FacingLeft, (data.ModelClipStartFrame + anim.ElapsedFrames) * GameConfig.RENDER_TICK_TIME);
            }
        }

        private void RenderExtraLayers(SpriteFrameData frame, bool flip, float alpha)
        {
            List<EffectLayerInfo> layers = frame.ExtraLayers;
            int count = layers != null ? layers.Count : 0;

            EnsureExtraRenderers(count);

            for (int i = 0; i < count; i++)
            {
                EffectLayerInfo layer = layers[i];
                SpriteRenderer sr = _extraRenderers[i];
                sr.enabled = true;
                sr.sprite = layer.Sprite;
                Color tint = layer.TintColor;
                tint.a *= alpha;
                sr.color = tint;
                sr.flipX = flip;
                // 本地 -Z 朝向相机：用微小深度偏移代替 sortingOrder
                sr.transform.localPosition = new Vector3(
                    (flip ? -layer.Offset.x : layer.Offset.x) * BattleViewSpace.PixelToWorld,
                    layer.Offset.y * BattleViewSpace.PixelToWorld,
                    -layer.OrderOffset * LayerDepthStep);
            }

            HideExtraLayers(count);
        }

        private void EnsureExtraRenderers(int count)
        {
            while (_extraRenderers.Count < count)
            {
                var layerGo = new GameObject($"ExtraLayer_{_extraRenderers.Count}");
                layerGo.transform.SetParent(_mainRenderer.transform, false);
                var sr = layerGo.AddComponent<SpriteRenderer>();
                sr.sharedMaterial = SpriteMaterial;
                sr.enabled = false;
                _extraRenderers.Add(sr);
            }
        }

        private void HideExtraLayers(int from)
        {
            for (int i = from; i < _extraRenderers.Count; i++)
            {
                _extraRenderers[i].enabled = false;
            }
        }

        #region Gizmos：按逻辑判定盒 (定点数 AABB) 绘制

        private void OnDrawGizmos()
        {
            if (Character == null || Character.action == null || Character.action.anim == null) return;

            FrameAnimator anim = Character.action.anim;
            Gizmos.matrix = BattleViewSpace.LogicToWorldMatrix;

            Gizmos.color = new Color(0f, 0.4f, 1f, 0.8f);
            DrawBoxes(anim.GetCurrentHurtBoxes());

            Gizmos.color = new Color(1f, 0f, 0f, 0.9f);
            DrawBoxes(anim.GetCurrentHitBoxes());

            Gizmos.matrix = Matrix4x4.identity;
        }

        private void DrawBoxes(List<LogicBox> boxes)
        {
            if (boxes == null) return;
            foreach (LogicBox box in boxes)
            {
                if (!box.IsValid) continue;
                FPBox world = box.ToWorld(Character.motion.Position, Character.FacingLeft);
                Gizmos.DrawWireCube(world.Center.ToVector3(), (world.Max - world.Min).ToVector3());
            }
        }

        #endregion
    }
}
