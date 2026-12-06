using KiHan.View.Effects;
using KiHan.View.Render;
using UnityEditor;
using UnityEngine;

namespace KiHan.Editor
{
    /// <summary>
    /// 3D 角色模型 (ActorModel) 的动画预览：在场景或 Prefab 模式中选中模型根节点，Inspector 底部选片段、拖帧或播放。
    /// 用 AnimationMode 采样，不改动预制体 (停止预览即还原姿势)；按模型内的方向光 (FxLight) 设置卡通 Shader 的全局光照
    /// </summary>
    [CustomEditor(typeof(ActorModel))]
    internal class ActorModelEditor : UnityEditor.Editor
    {
        private const float Fps = 30f;

        private int _clip;
        private float _frame;
        private bool _playing;
        private bool _loop = true;
        private double _lastTick;

        private ActorModel Model => (ActorModel)target;

        private void OnDisable()
        {
            StopPreview();
        }

        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("动画预览", EditorStyles.boldLabel);
            ActorModel model = Model;
            if (EditorUtility.IsPersistent(model))
            {
                EditorGUILayout.HelpBox("把预制体拖进场景或双击进入 Prefab 模式后选中根节点再预览。", MessageType.Info);
                return;
            }
            if (model.animator == null || model.clips == null || model.clips.Length == 0)
            {
                EditorGUILayout.HelpBox("没有 Animator 或片段表。", MessageType.Warning);
                return;
            }

            var names = new string[model.clips.Length];
            for (int i = 0; i < names.Length; i++)
            {
                ActorModel.ClipEntry e = model.clips[i];
                names[i] = e.side == ActorModel.Side.None ? e.name : $"{e.name} ({(e.side == ActorModel.Side.Left ? "左" : "右")})";
            }

            EditorGUI.BeginChangeCheck();
            _clip = Mathf.Clamp(EditorGUILayout.Popup("片段", _clip, names), 0, names.Length - 1);
            AnimationClip clip = model.clips[_clip].clip;
            int frames = clip != null ? Mathf.Max(1, Mathf.RoundToInt(clip.length * Fps)) : 1;
            _frame = EditorGUILayout.Slider("帧", _frame, 0f, frames);
            bool changed = EditorGUI.EndChangeCheck();

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(_playing ? "暂停" : "播放"))
                {
                    _playing = !_playing;
                    if (_playing && _frame >= frames) _frame = 0f;
                    _lastTick = EditorApplication.timeSinceStartup;
                    changed = true;
                }
                if (GUILayout.Button("停止并还原"))
                {
                    StopPreview();
                    return;
                }
                _loop = GUILayout.Toggle(_loop, "循环", GUILayout.Width(50));
            }
            EditorGUILayout.LabelField($"共 {frames} 帧 ({frames / Fps:F2} 秒)，{(clip != null ? clip.name : "无片段")}", EditorStyles.miniLabel);

            if (changed) Sample();
        }

        private void Sample()
        {
            ActorModel model = Model;
            AnimationClip clip = model.clips[_clip].clip;
            if (clip == null) return;
            if (!AnimationMode.InAnimationMode())
            {
                AnimationMode.StartAnimationMode();
                EditorApplication.update += Tick;
            }
            ApplyLight(model);
            AnimationMode.BeginSampling();
            AnimationMode.SampleAnimationClip(model.animator.gameObject, clip, _frame / Fps);
            AnimationMode.EndSampling();
            SceneView.RepaintAll();
        }

        private void Tick()
        {
            if (target == null)
            {
                StopPreview();
                return;
            }
            if (!_playing) return;

            double now = EditorApplication.timeSinceStartup;
            _frame += (float)(now - _lastTick) * Fps;
            _lastTick = now;

            AnimationClip clip = Model.clips[_clip].clip;
            float frames = clip != null ? Mathf.Max(1f, Mathf.Round(clip.length * Fps)) : 1f;
            if (_frame >= frames)
            {
                if (_loop)
                {
                    _frame %= frames;
                }
                else
                {
                    _frame = frames;
                    _playing = false;
                }
            }
            Sample();
            Repaint();
        }

        private void StopPreview()
        {
            _playing = false;
            EditorApplication.update -= Tick;
            if (AnimationMode.InAnimationMode()) AnimationMode.StopAnimationMode();
            SceneView.RepaintAll();
        }

        /// <summary>
        /// 编辑模式下 FxLight 不运行：按模型内方向光写入卡通 Shader 的全局光照 (与运行时一致)
        /// </summary>
        private static void ApplyLight(ActorModel model)
        {
            FxLight light = model.GetComponentInChildren<FxLight>(true);
            if (light == null) return;
            Vector3 dir = light.transform.forward;
            Shader.SetGlobalVector("_FxLightDir", new Vector4(dir.x, dir.y, dir.z, 1f));
            Shader.SetGlobalVector("_FxLightColor", (Vector4)(light.color * light.intensity));
        }
    }
}
