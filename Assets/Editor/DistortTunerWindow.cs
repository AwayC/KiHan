using System.Collections.Generic;
using System.Globalization;
using System.IO;
using KiHan.Logic;
using TrueSync;
using KiHan.View.Render;
using UnityEditor;
using UnityEngine;

namespace KiHan.Editor
{
    /// <summary>
    /// 虚化 (动作事件 Distort / 原版 1162 TwisterSwirl) 调参窗口：拖动参数实时预览，底图为角色某个动画帧 (默认带土 idle) 叠在棋盘格背景上。
    /// 预览与运行时用同一套换算 (TwisterSwirlLook) 与同一个着色器 / 网格；预览镜头按对局镜头取景 (正交半高 3.2 单位、16:9)，
    /// 折射强度是屏幕 UV 倍率，与对局里看到的幅度一致。
    /// 调好后可复制 distort JSON，或写入角色包 actions.json 里全部 Distort 事件 (只改调参字段，保留各事件自己的 duration / height)
    /// </summary>
    public sealed class DistortTunerWindow : EditorWindow
    {
        private const string SpriteMaterialPath = "Assets/AssetPackages/Res/Render/SpriteZWriteAlphaTest.mat";
        private const string SwirlMaterialPath = "Assets/AssetPackages/Res/Render/TwisterSwirl.mat";
        private const string SwirlMeshPath = "Assets/AssetPackages/Res/Render/TwisterSwirlMesh.asset";
        private const string DefaultAnimPath = "Assets/AssetPackages/Characters/90081/Anims/idle.asset";
        private const string DefaultActionsPath = "Assets/AssetPackages/Characters/90081/Config/actions.json";

        /// <summary>
        /// 对局镜头的正交半高 (CameraControllor：2.8 × MapScale)
        /// </summary>
        private const float GameOrthoSize = 2.8f * BattleViewSpace.MapScale;

        private AnimationFrameData _anim;
        private int _step;
        private string _actionsPath = DefaultActionsPath;

        /// <summary>
        /// 一个可调字段：Key 为 distort JSON 字段名 (同 DistortEventData / DistortEventInfo 字段)
        /// </summary>
        private sealed class Param
        {
            public readonly string Key;
            public readonly GUIContent Label;
            public readonly float Min;
            public readonly float Max;
            public readonly bool Integer;
            public float Value;

            public Param(string key, string label, string tip, float min, float max, bool integer = false)
            {
                Key = key;
                Label = new GUIContent(label, tip);
                Min = min;
                Max = max;
                Integer = integer;
            }
        }

        /// <summary>
        /// 各 Distort 事件自己的字段：写入 actions.json 时不覆盖
        /// </summary>
        private const string PerEventKey = "height";

        private readonly Param[] _params =
        {
            new Param("width", "width 横向范围", "块中心横向随机范围 ±width/2 (逻辑单位，原版 width 0.4)", 0f, 3f),
            new Param("height", "height 纵向范围", "块中心在脚底以上 0~height 内随机 (逻辑单位，原版 height 2.3)；写入时保留各事件原值", 0.1f, 4f),
            new Param("count", "count 块数", "折射块个数", 0f, 16f, true),
            new Param("chance", "chance 出现概率", "每次跳变每块出现的概率", 0f, 1f),
            new Param("blobWidthMin", "blobWidthMin 块宽下限", "逻辑单位", 0.05f, 4f),
            new Param("blobWidthMax", "blobWidthMax 块宽上限", "逻辑单位", 0.05f, 4f),
            new Param("blobHeightMin", "blobHeightMin 块高下限", "逻辑单位", 0.02f, 2f),
            new Param("blobHeightMax", "blobHeightMax 块高上限", "逻辑单位", 0.02f, 2f),
            new Param("strength", "strength 强度", "折射偏移，屏幕 UV 倍率 (原版 0.02 × amplify 4)", 0f, 0.3f),
            new Param("frequency", "frequency 跳变/秒", "每秒重新随机全部块的次数", 0f, 60f),
            new Param("densityX", "densityX 横向密度", "块内横向每单位噪声周期数，越小越平直", 0f, 2f),
            new Param("densityY", "densityY 纵向密度", "块内纵向每单位噪声周期数，越小越平直", 0f, 4f)
        };

        private bool _animate = true;
        private bool _showSwirl = true;

        private PreviewRenderUtility _preview;
        private GameObject _root;
        private SpriteRenderer _sprite;
        private TwisterSwirlLook _look;
        private Texture2D _checker;
        private Material _checkerMaterial;
        private double _nextJump;
        private string _status = string.Empty;

        [MenuItem("KiHan/角色/虚化调试")]
        private static void Open()
        {
            GetWindow<DistortTunerWindow>("虚化调试").minSize = new Vector2(520, 560);
        }

        private void OnEnable()
        {
            if (_anim == null) _anim = AssetDatabase.LoadAssetAtPath<AnimationFrameData>(DefaultAnimPath);
            ResetDefaults();
            EditorApplication.update += Tick;
        }

        private void OnDisable()
        {
            EditorApplication.update -= Tick;
            if (_preview != null) _preview.Cleanup();
            _preview = null;
            if (_checker != null) DestroyImmediate(_checker);
            if (_checkerMaterial != null) DestroyImmediate(_checkerMaterial);
            _root = null;
        }

        private void Tick()
        {
            if (!_animate || _look == null || EditorApplication.timeSinceStartup < _nextJump) return;
            float frequency = Find("frequency").Value;
            _nextJump = EditorApplication.timeSinceStartup + (frequency > 0f ? 1.0 / frequency : 1.0);
            _look.Jump();
            Repaint();
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("底图", EditorStyles.boldLabel);
            _anim = (AnimationFrameData)EditorGUILayout.ObjectField("动画", _anim, typeof(AnimationFrameData), false);
            int steps = _anim != null ? _anim.Steps.Count : 1;
            _step = EditorGUILayout.IntSlider(new GUIContent("画面", "动画第几步 (第几张图，从 0 开始)"), Mathf.Clamp(_step, 0, steps - 1), 0, Mathf.Max(0, steps - 1));

            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("虚化参数 (distort)", EditorStyles.boldLabel);
            foreach (Param p in _params)
            {
                p.Value = p.Integer
                    ? EditorGUILayout.IntSlider(p.Label, Mathf.RoundToInt(p.Value), (int)p.Min, (int)p.Max)
                    : EditorGUILayout.Slider(p.Label, p.Value, p.Min, p.Max);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                _animate = EditorGUILayout.ToggleLeft("跳变动画", _animate, GUILayout.Width(90));
                _showSwirl = EditorGUILayout.ToggleLeft("显示虚化", _showSwirl, GUILayout.Width(90));
                if (GUILayout.Button("跳一次", GUILayout.Width(70))) _look?.Jump();
                if (GUILayout.Button("恢复默认", GUILayout.Width(80))) ResetDefaults();
            }

            Rect rect = GUILayoutUtility.GetAspectRect(16f / 9f, GUILayout.ExpandWidth(true));
            DrawPreview(rect);

            EditorGUILayout.Space(4);
            string json = DistortJson();
            EditorGUILayout.SelectableLabel(json, EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("复制 JSON", GUILayout.Width(90)))
                {
                    EditorGUIUtility.systemCopyBuffer = json;
                    _status = "已复制";
                }
                _actionsPath = EditorGUILayout.TextField(_actionsPath);
                if (GUILayout.Button("写入全部 Distort 事件", GUILayout.Width(150))) WriteActions();
            }
            if (!string.IsNullOrEmpty(_status)) EditorGUILayout.HelpBox(_status, MessageType.Info);
        }

        private void ResetDefaults()
        {
            DistortEventInfo d = default(DistortEventData).ToRuntime();
            foreach (Param p in _params)
            {
                object v = typeof(DistortEventInfo).GetField(p.Key).GetValue(d);
                p.Value = v is FP fp ? fp.AsFloat() : System.Convert.ToSingle(v, CultureInfo.InvariantCulture);
            }
        }

        private Param Find(string key) => System.Array.Find(_params, p => p.Key == key);

        private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        private string FieldsJson()
        {
            var parts = new List<string>();
            foreach (Param p in _params) parts.Add($"\"{p.Key}\": \"{F(p.Value)}\"");
            return "{ " + string.Join(", ", parts) + " }";
        }

        private string DistortJson() => "\"distort\": " + FieldsJson();

        private DistortEventInfo Info() => JsonUtility.FromJson<DistortEventData>(FieldsJson()).ToRuntime();

        private void DrawPreview(Rect rect)
        {
            if (Event.current.type != EventType.Repaint) return;
            if (!EnsureScene())
            {
                EditorGUI.HelpBox(rect, "缺少 TwisterSwirl 材质 / 网格或精灵材质 (Res/Render)", MessageType.Error);
                return;
            }

            SpriteFrameData frame = _anim != null && _anim.Steps.Count > 0 ? _anim.GetCurrentFrameData(Mathf.Clamp(_step, 0, _anim.Steps.Count - 1)) : null;
            _sprite.sprite = frame != null ? frame.Sprite : null;
            _sprite.transform.localPosition = frame != null
                ? new Vector3(frame.Offset.x * BattleViewSpace.PixelToWorld, frame.Offset.y * BattleViewSpace.PixelToWorld, 0f)
                : Vector3.zero;
            _look.Apply(Info(), 100f * BattleViewSpace.PixelToWorld);
            _look.Visible = _showSwirl;

            Camera cam = _preview.camera;
            cam.orthographic = true;
            cam.orthographicSize = GameOrthoSize;
            cam.transform.position = new Vector3(0f, GameOrthoSize * 0.45f, -10f);
            cam.transform.rotation = Quaternion.identity;
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = 50f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.25f, 0.27f, 0.3f);

            _preview.BeginPreview(rect, GUIStyle.none);
            _preview.Render(true);
            GUI.DrawTexture(rect, _preview.EndPreview(), ScaleMode.StretchToFill, false);
        }

        /// <summary>
        /// 预览场景：棋盘格背景 (看折射) → 角色精灵 → 虚化网格 (脚底在原点)
        /// </summary>
        private bool EnsureScene()
        {
            if (_preview != null && _root != null) return true;
            var spriteMat = AssetDatabase.LoadAssetAtPath<Material>(SpriteMaterialPath);
            var swirlMat = AssetDatabase.LoadAssetAtPath<Material>(SwirlMaterialPath);
            var swirlMesh = AssetDatabase.LoadAssetAtPath<Mesh>(SwirlMeshPath);
            if (spriteMat == null || swirlMat == null || swirlMesh == null) return false;

            _preview?.Cleanup();
            _preview = new PreviewRenderUtility();
            _root = new GameObject("DistortTunerRoot");

            _checker = new Texture2D(16, 16) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Repeat, hideFlags = HideFlags.HideAndDontSave };
            for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++)
                _checker.SetPixel(x, y, ((x / 2 + y / 2) & 1) == 0 ? new Color(0.55f, 0.6f, 0.65f) : new Color(0.35f, 0.38f, 0.42f));
            _checker.Apply();
            _checkerMaterial = new Material(Shader.Find("Unlit/Texture")) { mainTexture = _checker, mainTextureScale = new Vector2(8f, 4.5f), hideFlags = HideFlags.HideAndDontSave };
            GameObject bg = GameObject.CreatePrimitive(PrimitiveType.Quad);
            DestroyImmediate(bg.GetComponent<Collider>());
            bg.GetComponent<MeshRenderer>().sharedMaterial = _checkerMaterial;
            bg.transform.SetParent(_root.transform, false);
            bg.transform.localPosition = new Vector3(0f, GameOrthoSize * 0.45f, 5f);
            bg.transform.localScale = new Vector3(GameOrthoSize * 2f * 16f / 9f, GameOrthoSize * 2f, 1f);

            var spriteGo = new GameObject("Sprite");
            spriteGo.transform.SetParent(_root.transform, false);
            _sprite = spriteGo.AddComponent<SpriteRenderer>();
            _sprite.sharedMaterial = spriteMat;

            _look = TwisterSwirlLook.Create(_root.transform, swirlMat, swirlMesh);
            _look.Root.localPosition = new Vector3(0f, 0f, -0.1f);
            _look.Apply(Info(), 100f * BattleViewSpace.PixelToWorld);
            _look.Jump();
            _preview.AddSingleGO(_root);
            return true;
        }

        /// <summary>
        /// 把当前参数写入 actions.json 全部 Distort 事件的 distort (保留各事件的 duration / height)
        /// </summary>
        private void WriteActions()
        {
            if (!File.Exists(_actionsPath))
            {
                _status = $"找不到 {_actionsPath}";
                return;
            }
            JNode root = ActionJson.Parse(File.ReadAllText(_actionsPath));
            JNode data = root.Get("data");
            var touched = new List<string>();
            foreach (JNode action in data.Items)
            {
                JNode events = action.Get("events");
                if (events == null) continue;
                bool changed = false;
                foreach (JNode evt in events.Items)
                {
                    JNode type = evt.Get("type");
                    if (type == null || !string.Equals(type.Text, "Distort", System.StringComparison.OrdinalIgnoreCase)) continue;
                    JNode distort = evt.Get("distort")?.CloneShallow() ?? JNode.Obj();
                    foreach (Param p in _params)
                        if (p.Key != PerEventKey) distort.Set(p.Key, JNode.Str(F(p.Value)));
                    evt.Set("distort", distort);
                    changed = true;
                }
                if (!changed) continue;
                events.Raw = null;
                action.Raw = null;
                touched.Add(action.Get("id")?.Text);
            }
            if (touched.Count == 0)
            {
                _status = "没有 Distort 事件";
                return;
            }
            data.Raw = null;
            root.Raw = null;
            File.WriteAllText(_actionsPath, ActionJson.Write(root));
            AssetDatabase.ImportAsset(_actionsPath, ImportAssetOptions.ForceUpdate);
            _status = $"已写入 {touched.Count} 个动作：{string.Join(", ", touched)} (duration / {PerEventKey} 保留原值)";
        }
    }
}
