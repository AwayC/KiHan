using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KiHan.Config;
using KiHan.View.Effects;
using KiHan.View.Render;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace KiHan.Editor
{
    /// <summary>
    /// 导入 Reverse/tools/export_effects.py 导出的原版特效 (effects/&lt;特效名&gt;/effect.json + textures/ + meshes/) 到角色包：
    /// - 贴图 → {角色}/Effect/Textures/ (平铺模式按 textures/settings.json)，网格 → Effect/Meshes/ (解析不到的外部网格用 1×1 面片 FxPlane)，
    ///   材质 → Effect/Materials/：Shader、关键字、贴图、浮点与颜色参数、渲染队列均由导出数据决定 (见 export_effects.py 文件头)
    /// - 每个特效生成 {角色}/Effect/{特效名}.prefab，包内资源 key 为 Effect/{特效名}：节点层级与变换照搬，
    ///   FXMaker 组件换成工程的 Fx* 组件，粒子系统与拖尾 (TrailRenderer) 按序列化路径逐项写入，根节点挂 EffectView (回收时间 = 原版特效时长)
    /// - 蒙皮渲染器按节点下标绑定骨骼；Animator 的默认状态片段 (&lt;特效&gt;/*.clip.json) 存为 Effect/Animations/ 下的 .anim + 单状态 .controller，
    ///   材质属性由动画驱动的渲染器不挂 FxRendererState；NcAttachPrefab 嵌套被引用特效的 prefab 实例 (被引用的特效先导入)，由 FxAttachPrefab 按延迟激活
    /// - 3D 角色模型 (effect.json 的 model，原版 VPlayerActor.A3D) 不生成特效：骨骼根与方向光挂到新根节点 (ActorModel)，
    ///   控制器的全部片段存为 Model/Animations/，预制体存为 {角色}/Model/{模型名}.prefab (角色包清单 model 引用)
    /// 外部工具可写入 Temp/EffectImport.request：每行一项 "导出目录|角色目录名"；脚本加载后执行一次
    /// </summary>
    public class EffectPrefabImporter : EditorWindow
    {
        [Serializable]
        private class EffectJson
        {
            public string name;
            public float lifeTime;
            public bool model;
            public NodeJson[] nodes;
            public MaterialJson[] materials;
        }

        [Serializable]
        private class NodeJson
        {
            public string name;
            public int parent;
            public bool active;
            public float[] position;
            public float[] rotation;
            public float[] scale;
            public string mesh;
            public string renderer;
            public string[] materials;
            public int sortingOrder;
            public bool rendererEnabled;
            public ComponentJson[] components;
            public EntryJson[] particleSystem;
            public EntryJson[] particleRenderer;
            public string[] particleMeshes;
            public EntryJson[] trailRenderer;
            public int[] bones;
            public int rootBone;
            public float[] bounds;
            public AnimatorJson animator;
            public bool animatedMaterial;
        }

        [Serializable]
        private class AnimatorJson
        {
            public string clip;
            public float speed;

            /// <summary>
            /// 3D 角色模型：控制器的全部片段文件 (默认状态在首位)
            /// </summary>
            public string[] clips;
        }

        /// <summary>
        /// Animator 默认状态的片段 (&lt;特效&gt;/&lt;片段&gt;.clip.json)：keys 为 [时间, 值, 入切线, 出切线]*，steps 为阶跃段起点下标
        /// </summary>
        [Serializable]
        private class ClipJson
        {
            public string name;
            public float length;
            public bool loop;
            public ClipCurveJson[] curves;
            public MaterialCurveJson[] materialCurves;
        }

        [Serializable]
        private class ClipCurveJson
        {
            public string path;
            public string type;
            public string property;
            public float[] keys;
            public int[] steps;
        }

        [Serializable]
        private class MaterialCurveJson
        {
            public string path;
            public string type;
            public string property;
            public float[] times;
            public string[] materials;
        }

        [Serializable]
        private class MaterialJson
        {
            public string key;
            public string shader;
            public string[] keywords;
            public int renderQueue;
            public TextureJson[] textures;
            public FloatJson[] floats;
            public ColorJson[] colors;
        }

        [Serializable]
        private class TextureJson
        {
            public string name;
            public string path;
            public float[] st;
        }

        [Serializable]
        private class FloatJson
        {
            public string name;
            public float value;
        }

        [Serializable]
        private class ColorJson
        {
            public string name;
            public float[] value;
        }

        [Serializable]
        private class TextureSettingsJson
        {
            public TextureWrapJson[] textures;
        }

        [Serializable]
        private class TextureWrapJson
        {
            public string file;
            public int wrapU;
            public int wrapV;
        }

        [Serializable]
        private class ComponentJson
        {
            public string type;
            public float delay;
            public float duration;
            public bool loop;
            public int loopCount;
            public bool autoDestruct;
            public CurveJson[] curves;
            public float[] scrollSpeed;
            public float[] tiling;
            public float[] offset;
            public bool repeat;
            public int[] tiles;
            public int startFrame;
            public int frameCount;
            public float fps;
            public int loopingCount;
            public int loopStartFrame;
            public int loopFrameCount;
            public int playMode;
            public int rotationMode;
            public int rotationAxis;
            public float rotationValue;
            public float[] speed;
            public bool worldSpace;
            public float min;
            public float max;
            public ColorStepJson[] colors;
            public string prefab;
            public int attachType;
            public float repeatTime;
            public int repeatCount;
            public float prefabLifeTime;
            public MaterialParamJson[] @params;
            public float[] color;
            public float intensity;
        }

        [Serializable]
        private class MaterialParamJson
        {
            public string property;
            public KeyJson[] keys;
        }

        [Serializable]
        private class CurveJson
        {
            public string type;
            public bool[] axes;
            public float valueScale;
            public float[] from;
            public float[] to;
            public KeyJson[] keys;
        }

        [Serializable]
        private class KeyJson
        {
            public float time;
            public float value;
            public float inTangent;
            public float outTangent;
        }

        [Serializable]
        private class ColorStepJson
        {
            public float[] color;
            public float duration;
        }

        /// <summary>
        /// 序列化属性条目：t = f 浮点 / i 整数与布尔 / c 颜色 / k AnimationCurve / g Gradient (见 export_effects.py flatten)
        /// </summary>
        [Serializable]
        private class EntryJson
        {
            public string p;
            public string t;
            public float f;
            public int i;
            public float[] a;
            public float[] b;
        }

        private const string CharacterRoot = "Assets/AssetPackages/Characters";
        private const string RequestPath = "Temp/EffectImport.request";
        private const string PlaneMesh = "plane";

        /// <summary>
        /// 原版透明队列 (3000 起) 整体后移到角色 (Transparent) 之后，保持原版的相对先后
        /// </summary>
        private const int TransparentQueueShift = 100;

        /// <summary>
        /// 特效内离原点这么远 (世界 Z，身后) 的渲染器视为背景层：不透明以外的材质改为深度测试 (LEqual)，被角色与 3D 物件遮挡
        /// </summary>
        private const float BackgroundDepth = 10f;

        private static readonly int ZTestId = Shader.PropertyToID("_ZTest");

        /// <summary>
        /// 背景层材质：总在最前 (ZTest Always) 的材质复制一份改为 LEqual (资源名加 _bg)；其余原样返回
        /// </summary>
        private static Material BackgroundVariant(Material mat, string matDir, Dictionary<string, Material> materials)
        {
            if (mat == null || !mat.HasProperty(ZTestId) || (int)mat.GetFloat(ZTestId) != (int)UnityEngine.Rendering.CompareFunction.Always) return mat;
            string key = $"{mat.name}_bg";
            if (materials.TryGetValue(key, out Material cached)) return cached;
            string path = $"{matDir}/{SafeName(key)}.mat";
            var variant = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (variant == null)
            {
                variant = new Material(mat);
                AssetDatabase.CreateAsset(variant, path);
            }
            else
            {
                variant.CopyPropertiesFromMaterial(mat);
                variant.shader = mat.shader;
            }
            variant.shaderKeywords = mat.shaderKeywords;
            variant.renderQueue = mat.renderQueue;
            variant.SetFloat(ZTestId, (float)UnityEngine.Rendering.CompareFunction.LessEqual);
            EditorUtility.SetDirty(variant);
            materials[key] = variant;
            return variant;
        }

        private string _exportDir = "";
        private string _character = "";

        [MenuItem("KiHan/资源/导入原版特效 (export_effects)")]
        private static void Open()
        {
            GetWindow<EffectPrefabImporter>("导入原版特效");
        }

        private void OnGUI()
        {
            EditorGUILayout.HelpBox("选择 export_effects.py 的输出目录 (含 textures/、meshes/ 与各特效子目录)。重复导入会覆盖同名 prefab、材质与网格。", MessageType.Info);
            using (new EditorGUILayout.HorizontalScope())
            {
                _exportDir = EditorGUILayout.TextField("导出目录", _exportDir);
                if (GUILayout.Button("...", GUILayout.Width(30)))
                {
                    string picked = EditorUtility.OpenFolderPanel("选择特效导出目录", _exportDir, "");
                    if (!string.IsNullOrEmpty(picked)) _exportDir = picked;
                }
            }
            _character = EditorGUILayout.TextField("角色目录名", _character);
            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_exportDir) || string.IsNullOrWhiteSpace(_character)))
            {
                if (GUILayout.Button("导入", GUILayout.Height(28))) Import(_exportDir, _character.Trim());
            }
        }

        [InitializeOnLoadMethod]
        private static void RunPendingRequest()
        {
            if (!File.Exists(RequestPath)) return;
            EditorApplication.delayCall += () =>
            {
                if (!File.Exists(RequestPath)) return;
                string[] lines = File.ReadAllLines(RequestPath);
                File.Delete(RequestPath);
                foreach (string line in lines)
                {
                    string[] parts = line.Split('|');
                    if (parts.Length < 2)
                    {
                        if (line.Trim().Length > 0) Debug.LogError($"[EffectPrefabImporter] 请求格式应为 导出目录|角色目录名: {line}");
                        continue;
                    }
                    Import(parts[0].Trim(), parts[1].Trim());
                }
            };
        }

        public static bool Import(string exportDir, string character)
        {
            string[] effectDirs = Directory.Exists(exportDir)
                ? Directory.GetDirectories(exportDir).Where(d => File.Exists(Path.Combine(d, "effect.json"))).OrderBy(d => d, StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();
            if (effectDirs.Length == 0)
            {
                Debug.LogError($"[EffectPrefabImporter] {exportDir} 下没有特效 (effect.json)");
                return false;
            }

            string root = $"{CharacterRoot}/{character}/Effect";
            string texDir = $"{root}/Textures", matDir = $"{root}/Materials", meshDir = $"{root}/Meshes", animDir = $"{root}/Animations";
            foreach (string dir in new[] { texDir, matDir, meshDir, animDir }) Directory.CreateDirectory(dir);

            ImportTextures(Path.Combine(exportDir, "textures"), texDir);
            var meshes = new Dictionary<string, Mesh>();
            var materials = new Dictionary<string, Material>();
            var shaders = new Dictionary<string, Shader>();
            int unknownProps = 0;

            var effects = new Dictionary<string, (string dir, EffectJson json)>();
            foreach (string dir in effectDirs)
            {
                var json = JsonUtility.FromJson<EffectJson>(File.ReadAllText(Path.Combine(dir, "effect.json")));
                effects[json.name] = (dir, json);
            }

            foreach (string name in AttachOrder(effects.Values.Select(e => e.json).ToArray()))
            {
                (string dir, EffectJson effect) = effects[name];
                foreach (MaterialJson m in effect.materials ?? Array.Empty<MaterialJson>())
                {
                    if (!materials.ContainsKey(m.key)) materials[m.key] = SaveMaterial(m, matDir, texDir, shaders);
                }

                var nodes = new GameObject[effect.nodes.Length];
                for (int n = 0; n < effect.nodes.Length; n++)
                {
                    NodeJson node = effect.nodes[n];
                    var go = new GameObject(node.name);
                    nodes[n] = go;
                    if (node.parent >= 0) go.transform.SetParent(nodes[node.parent].transform, false);
                    go.transform.localPosition = ToVector3(node.position);
                    go.transform.localRotation = new Quaternion(node.rotation[0], node.rotation[1], node.rotation[2], node.rotation[3]);
                    go.transform.localScale = ToVector3(node.scale);
                    unknownProps += BuildNode(go, node, exportDir, meshDir, meshes, materials);
                }

                // 骨骼、Animator、嵌套特效引用其他节点 / 资源，节点全部建好后再挂
                for (int n = 0; n < effect.nodes.Length; n++)
                {
                    NodeJson node = effect.nodes[n];
                    if (nodes[n].TryGetComponent(out SkinnedMeshRenderer skin)) BindBones(skin, node, nodes);
                    if (!effect.model && node.animator != null && !string.IsNullOrEmpty(node.animator.clip))
                    {
                        // 资源名：特效名_片段文件名 (去掉 .clip.json)
                        string clipName = node.animator.clip.Substring(0, node.animator.clip.Length - ".clip.json".Length);
                        BuildAnimator(nodes[n], node.animator, dir, $"{animDir}/{SafeName($"{effect.name}_{clipName}")}", materials);
                    }
                    foreach (ComponentJson c in node.components ?? Array.Empty<ComponentJson>())
                    {
                        if (c.type == "AttachPrefab") BuildAttach(nodes[n], c, root, effect.name);
                    }
                }

                if (effect.model)
                {
                    SaveModel(effect, nodes, dir, $"{CharacterRoot}/{character}/Model", materials);
                    continue;
                }

                // 远处的背景层 (天空、远景云等，相对特效原点在角色身后 BackgroundDepth 以外) 改为深度测试，
                // 不再盖住角色与不透明 3D 物件 (原版按距离从后往前排序，背景层先画)
                foreach (Renderer r in nodes[0].GetComponentsInChildren<Renderer>(true))
                {
                    if (r.transform.position.z < BackgroundDepth) continue;
                    Material[] shared = r.sharedMaterials;
                    bool changed = false;
                    for (int i = 0; i < shared.Length; i++)
                    {
                        Material behind = BackgroundVariant(shared[i], matDir, materials);
                        if (behind == shared[i]) continue;
                        shared[i] = behind;
                        changed = true;
                    }
                    if (changed) r.sharedMaterials = shared;
                }

                GameObject rootGo = nodes[0];
                EffectView view = rootGo.AddComponent<EffectView>();
                var so = new SerializedObject(view);
                so.FindProperty("fallbackDuration").floatValue = effect.lifeTime > 0f ? effect.lifeTime : EstimateLifetime(effect);
                so.ApplyModifiedPropertiesWithoutUndo();

                for (int n = 0; n < effect.nodes.Length; n++)
                {
                    if (!effect.nodes[n].active) nodes[n].SetActive(false);
                }
                PrefabUtility.SaveAsPrefabAsset(rootGo, $"{root}/{effect.name}.prefab");
                Object.DestroyImmediate(rootGo);
            }

            AssetDatabase.SaveAssets();
            // 刷新包内清单，使新 prefab 进入包内资源表 (key = Effect/{特效名})
            string manifestPath = CharacterPackages.FindManifestPath($"{root}/x");
            var manifest = manifestPath != null ? AssetDatabase.LoadAssetAtPath<CharacterManifest>(manifestPath) : null;
            if (manifest != null) CharacterPackages.Refresh(manifest);

            Debug.Log($"[EffectPrefabImporter] {character}: {effectDirs.Length} 个特效 -> {root}；材质 {materials.Count}，网格 {meshes.Count}，未识别的粒子属性 {unknownProps} 项");
            return true;
        }

        private static int BuildNode(GameObject go, NodeJson node, string exportDir, string meshDir,
            Dictionary<string, Mesh> meshes, Dictionary<string, Material> materials)
        {
            int unknown = 0;
            // 主贴图缺失的材质 (原版贴图在未收集的外部包中) 不使用：按纯白采样会画出大片白色方块；没有主贴图属性的 Shader (屏幕扭曲) 照常使用
            Material[] mats = (node.materials ?? Array.Empty<string>())
                .Select(k => k != null && materials.TryGetValue(k, out Material m) ? m : null)
                .Where(m => m != null && (!m.HasProperty(MainTexId) || m.GetTexture(MainTexId) != null)).ToArray();

            // 材质属性由 Animator 写入的渲染器默认不挂 FxRendererState；但同节点还有 NcCurve/NcUv/NcSprite/
            // KHEffectAnimation 等 FX 状态驱动时必须挂。原版这类节点 (如 90081303 qiliu) 的 Animator 只写
            // _BlendTex_ST 等额外属性，FxRendererState 会先 GetPropertyBlock 再写回自己的色调 / _MainTex_ST，两者不冲突。
            bool fxStateDrivers = node.components != null && node.components.Any(c =>
                c.type == "Curve" || c.type == "Uv" || c.type == "Sprite" || c.type == "MaterialFloat" || c.type == "ChangeColor");
            bool fxState = node.rendererEnabled && (!node.animatedMaterial || fxStateDrivers);
            if (node.renderer == "mesh" && !string.IsNullOrEmpty(node.mesh))
            {
                go.AddComponent<MeshFilter>().sharedMesh = LoadMesh(node.mesh, exportDir, meshDir, meshes);
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterials = mats;
                mr.sortingOrder = node.sortingOrder;
                mr.enabled = mats.Length > 0 && node.rendererEnabled;
                if (mr.enabled && fxState) go.AddComponent<FxRendererState>();
            }
            else if (node.renderer == "skinned" && !string.IsNullOrEmpty(node.mesh))
            {
                // 骨骼在节点全部建好后由 BindBones 绑定
                var skin = go.AddComponent<SkinnedMeshRenderer>();
                skin.sharedMesh = LoadMesh(node.mesh, exportDir, meshDir, meshes);
                skin.sharedMaterials = mats;
                skin.sortingOrder = node.sortingOrder;
                skin.enabled = mats.Length > 0 && node.rendererEnabled;
                if (skin.enabled && fxState) go.AddComponent<FxRendererState>();
            }
            else if (node.particleSystem != null && node.particleSystem.Length > 0)
            {
                var ps = go.AddComponent<ParticleSystem>();
                unknown += ApplyEntries(new SerializedObject(ps), node.particleSystem);
                var psr = go.GetComponent<ParticleSystemRenderer>();
                if (node.particleRenderer != null) unknown += ApplyEntries(new SerializedObject(psr), node.particleRenderer);
                if (node.particleMeshes != null && node.particleMeshes.Length > 0)
                {
                    psr.SetMeshes(node.particleMeshes.Select(k => LoadMesh(k, exportDir, meshDir, meshes)).ToArray());
                }
                psr.sharedMaterials = mats;
                // 材质全部缺失 (原版引用外部包材质) 时关闭渲染器：Unity 2022.3 渲染 0 材质的粒子渲染器会原生崩溃 (Camera.Render 内 SIGSEGV)，
                // 粒子仍正常模拟 (子发射器等依赖不受影响)
                if (mats.Length == 0 || !node.rendererEnabled) psr.enabled = false;
                psr.sortingOrder = node.sortingOrder;
                if (psr.enabled && fxState) go.AddComponent<FxRendererState>();
            }
            else if (node.renderer == "trail")
            {
                var trail = go.AddComponent<TrailRenderer>();
                if (node.trailRenderer != null) unknown += ApplyEntries(new SerializedObject(trail), node.trailRenderer);
                trail.sharedMaterials = mats;
                trail.sortingOrder = node.sortingOrder;
                trail.enabled = mats.Length > 0 && node.rendererEnabled;
                if (trail.enabled && fxState) go.AddComponent<FxRendererState>();
            }

            foreach (ComponentJson c in node.components ?? Array.Empty<ComponentJson>())
            {
                switch (c.type)
                {
                    case "Curve":
                        var curve = go.AddComponent<FxCurveAnimation>();
                        curve.delay = c.delay;
                        curve.duration = c.duration;
                        curve.loop = c.loop;
                        curve.loopCount = c.loopCount;
                        curve.autoDestruct = c.autoDestruct;
                        curve.curves = (c.curves ?? Array.Empty<CurveJson>()).Select(ToFxCurve).ToArray();
                        break;
                    case "Uv":
                        var uv = go.AddComponent<FxUvAnimation>();
                        uv.scrollSpeed = ToVector2(c.scrollSpeed);
                        uv.tiling = ToVector2(c.tiling);
                        uv.offset = ToVector2(c.offset);
                        uv.repeat = c.repeat;
                        break;
                    case "Sprite":
                        var sprite = go.AddComponent<FxSpriteAnimation>();
                        sprite.delay = c.delay;
                        sprite.tiles = new Vector2Int(c.tiles[0], c.tiles[1]);
                        sprite.startFrame = c.startFrame;
                        sprite.frameCount = c.frameCount;
                        sprite.fps = c.fps;
                        sprite.loop = c.loop;
                        sprite.loopingCount = c.loopingCount;
                        sprite.loopStartFrame = c.loopStartFrame;
                        sprite.loopFrameCount = c.loopFrameCount;
                        sprite.playMode = c.playMode;
                        sprite.autoDestruct = c.autoDestruct;
                        break;
                    case "Billboard":
                        var billboard = go.AddComponent<FxBillboard>();
                        billboard.rotationMode = c.rotationMode;
                        billboard.rotationAxis = c.rotationAxis;
                        billboard.rotationValue = c.rotationValue;
                        break;
                    case "ChangeColor":
                        var change = go.AddComponent<FxChangeColor>();
                        change.delay = c.delay;
                        change.steps = (c.colors ?? Array.Empty<ColorStepJson>())
                            .Select(s => new FxColorStep { color = ToColor(s.color), duration = s.duration }).ToArray();
                        break;
                    case "Rotation":
                        var rotation = go.AddComponent<FxRotation>();
                        rotation.speed = c.speed != null && c.speed.Length >= 3 ? ToVector3(c.speed) : Vector3.zero;
                        rotation.worldSpace = c.worldSpace;
                        break;
                    case "RandomRotation":
                        var random = go.AddComponent<FxRandomRotation>();
                        random.minRotation = c.min;
                        random.maxRotation = c.max;
                        break;
                    case "DontActive":
                        node.active = false;
                        break;
                    case "Light":
                        var light = go.AddComponent<FxLight>();
                        light.color = ToColor(c.color);
                        light.intensity = c.intensity;
                        break;
                    case "MaterialFloat":
                        var materialFloat = go.AddComponent<FxMaterialFloat>();
                        materialFloat.curves = (c.@params ?? Array.Empty<MaterialParamJson>()).Select(p => new FxFloatCurve
                        {
                            property = p.property,
                            curve = new AnimationCurve((p.keys ?? Array.Empty<KeyJson>()).Select(k => new Keyframe(k.time, k.value, k.inTangent, k.outTangent)).ToArray()),
                        }).ToArray();
                        break;
                }
            }
            return unknown;
        }

        // ------------------------------------------------------------ 蒙皮、Animator、嵌套特效

        /// <summary>
        /// 导入顺序：NcAttachPrefab 引用的特效先导入 (嵌套实例需要其 prefab 已存在)，其余按名字
        /// </summary>
        private static List<string> AttachOrder(EffectJson[] effects)
        {
            var byName = effects.ToDictionary(e => e.name);
            var order = new List<string>();
            var visited = new HashSet<string>();

            void Visit(EffectJson e)
            {
                if (!visited.Add(e.name)) return;
                foreach (NodeJson node in e.nodes)
                {
                    foreach (ComponentJson c in node.components ?? Array.Empty<ComponentJson>())
                    {
                        if (c.type == "AttachPrefab" && c.prefab != null && byName.TryGetValue(c.prefab, out EffectJson dep)) Visit(dep);
                    }
                }
                order.Add(e.name);
            }

            foreach (EffectJson e in effects.OrderBy(e => e.name, StringComparer.Ordinal)) Visit(e);
            return order;
        }

        private static void BindBones(SkinnedMeshRenderer skin, NodeJson node, GameObject[] nodes)
        {
            int[] bones = node.bones ?? Array.Empty<int>();
            skin.bones = bones.Select(i => i >= 0 && i < nodes.Length ? nodes[i].transform : null).ToArray();
            skin.rootBone = node.rootBone >= 0 && node.rootBone < nodes.Length ? nodes[node.rootBone].transform : skin.transform;
            // 原版包围盒 (根骨骼空间：中心 + 半尺寸)
            if (node.bounds != null && node.bounds.Length >= 6)
            {
                skin.localBounds = new Bounds(new Vector3(node.bounds[0], node.bounds[1], node.bounds[2]),
                    2f * new Vector3(node.bounds[3], node.bounds[4], node.bounds[5]));
            }
        }

        /// <summary>
        /// Animator：片段存为 {assetPath}.anim，控制器 {assetPath}.controller 只有一个默认状态 (原版默认状态)；
        /// 由 EffectView 播放 (Init 从头播，对象池复用时 Animator 重新启用也从头播)
        /// </summary>
        private static void BuildAnimator(GameObject go, AnimatorJson a, string effectDir, string assetPath, Dictionary<string, Material> materials)
        {
            string file = Path.Combine(effectDir, a.clip);
            if (!File.Exists(file))
            {
                Debug.LogWarning($"[EffectPrefabImporter] 缺少动画片段 {file}");
                return;
            }
            AnimationClip clip = SaveClip(JsonUtility.FromJson<ClipJson>(File.ReadAllText(file)), $"{assetPath}.anim", materials);

            string ctrlPath = $"{assetPath}.controller";
            var ctrl = AssetDatabase.LoadAssetAtPath<UnityEditor.Animations.AnimatorController>(ctrlPath);
            if (ctrl == null) ctrl = UnityEditor.Animations.AnimatorController.CreateAnimatorControllerAtPathWithClip(ctrlPath, clip);
            UnityEditor.Animations.AnimatorStateMachine machine = ctrl.layers[0].stateMachine;
            UnityEditor.Animations.AnimatorState state = machine.defaultState;
            if (state == null)
            {
                state = machine.AddState(clip.name);
                machine.defaultState = state;
            }
            state.motion = clip;
            state.speed = a.speed > 0f ? a.speed : 1f;
            EditorUtility.SetDirty(ctrl);

            var animator = go.AddComponent<Animator>();
            animator.runtimeAnimatorController = ctrl;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.applyRootMotion = false;
        }

        /// <summary>
        /// 3D 角色模型：挂 Animator 的骨骼根节点与方向光 (FxLight) 改挂到新根节点 (局部位置归零，保留朝向)，原版站位用的外层节点 (位置 / 缩放) 丢弃；
        /// 模型内的粒子改为按层级缩放 (Hierarchy)，最上层的粒子节点再除以外层节点的缩放：原版粒子多为 Local 缩放、不随外层放大，
        /// 这样粒子相对模型的大小与原版一致，并随角色包清单的模型缩放一起缩放。
        /// 全部片段存为 {modelDir}/Animations/{片段名}.anim，根节点挂 ActorModel：动画名为片段名去掉 "{模型名}_" 前缀，
        /// *_l / *_r 记为出招方向 (左 / 右) 并去掉后缀
        /// </summary>
        private static void SaveModel(EffectJson effect, GameObject[] nodes, string effectDir, string modelDir, Dictionary<string, Material> materials)
        {
            int rig = Array.FindIndex(effect.nodes, n => n.animator != null && n.animator.clips != null && n.animator.clips.Length > 0);
            if (rig < 0)
            {
                Debug.LogError($"[EffectPrefabImporter] 模型 {effect.name} 没有带动画片段的 Animator，跳过");
                Object.DestroyImmediate(nodes[0]);
                return;
            }

            string animDir = $"{modelDir}/Animations";
            Directory.CreateDirectory(animDir);
            for (int n = 0; n < effect.nodes.Length; n++)
            {
                if (!effect.nodes[n].active) nodes[n].SetActive(false);
            }

            var root = new GameObject(effect.name);
            Transform rigTransform = nodes[rig].transform;
            float wrapperScale = rigTransform.lossyScale.x;
            if (wrapperScale > 0f && !Mathf.Approximately(wrapperScale, 1f))
            {
                foreach (ParticleSystem ps in nodes[rig].GetComponentsInChildren<ParticleSystem>(true))
                {
                    ParticleSystem.MainModule main = ps.main;
                    main.scalingMode = ParticleSystemScalingMode.Hierarchy;
                    Transform parent = ps.transform.parent;
                    if (parent != null && parent.GetComponentInParent<ParticleSystem>(true) != null) continue;
                    ps.transform.localScale /= wrapperScale;
                }
            }
            rigTransform.SetParent(root.transform, false);
            rigTransform.localPosition = Vector3.zero;
            rigTransform.localScale = Vector3.one;
            foreach (FxLight light in nodes[0].GetComponentsInChildren<FxLight>(true))
            {
                light.transform.SetParent(root.transform, false);
                light.transform.localPosition = Vector3.zero;
            }
            Object.DestroyImmediate(nodes[0]);

            var animator = nodes[rig].AddComponent<Animator>();
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.applyRootMotion = false;

            var entries = new List<ActorModel.ClipEntry>();
            string prefix = $"{effect.name}_";
            foreach (string file in effect.nodes[rig].animator.clips)
            {
                string path = Path.Combine(effectDir, file);
                if (!File.Exists(path))
                {
                    Debug.LogWarning($"[EffectPrefabImporter] 缺少动画片段 {path}");
                    continue;
                }
                var data = JsonUtility.FromJson<ClipJson>(File.ReadAllText(path));
                AnimationClip clip = SaveClip(data, $"{animDir}/{SafeName(data.name)}.anim", materials);
                string name = data.name.StartsWith(prefix, StringComparison.Ordinal) ? data.name.Substring(prefix.Length) : data.name;
                entries.Add(new ActorModel.ClipEntry { name = name, clip = clip });
            }

            // 重新导入时保留手动加进片段表的项 (如从特效烘焙来的 aoyi)，以及已关闭的节点 (如 50373 的地面黑影 dimianFX)
            string prefabPath = $"{modelDir}/{effect.name}.prefab";
            var previous = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            if (previous != null && previous.TryGetComponent(out ActorModel old))
            {
                foreach (ActorModel.ClipEntry e in old.clips)
                {
                    if (e.clip != null && !entries.Exists(n => n.name == e.name)) entries.Add(e);
                }
                foreach (Transform t in previous.GetComponentsInChildren<Transform>(true))
                {
                    if (t.gameObject.activeSelf) continue;
                    Transform now = FindByName(root.transform, t.name);
                    if (now != null) now.gameObject.SetActive(false);
                }
            }

            var model = root.AddComponent<ActorModel>();
            model.animator = animator;
            model.clips = entries.ToArray();
            PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            Object.DestroyImmediate(root);
        }

        private static Transform FindByName(Transform root, string name)
        {
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t.name == name) return t;
            }
            return null;
        }

        private static AnimationClip SaveClip(ClipJson data, string path, Dictionary<string, Material> materials)
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            bool created = clip == null;
            if (created)
            {
                clip = new AnimationClip();
            }
            else
            {
                clip.ClearCurves();
                foreach (EditorCurveBinding b in AnimationUtility.GetObjectReferenceCurveBindings(clip)) AnimationUtility.SetObjectReferenceCurve(clip, b, null);
            }
            clip.frameRate = 30f;

            var bindings = new List<EditorCurveBinding>();
            var curves = new List<AnimationCurve>();
            foreach (ClipCurveJson c in data.curves ?? Array.Empty<ClipCurveJson>())
            {
                Type type = BindingType(c.type);
                if (type == null || c.keys == null || c.keys.Length < 4) continue;
                bindings.Add(EditorCurveBinding.FloatCurve(c.path, type, c.property));
                curves.Add(ToClipCurve(c.keys, c.steps));
            }
            AnimationUtility.SetEditorCurves(clip, bindings.ToArray(), curves.ToArray());

            foreach (MaterialCurveJson c in data.materialCurves ?? Array.Empty<MaterialCurveJson>())
            {
                Type type = BindingType(c.type);
                if (type == null || c.times == null) continue;
                var keys = new List<ObjectReferenceKeyframe>();
                for (int k = 0; k < c.times.Length && k < c.materials.Length; k++)
                {
                    if (c.materials[k] != null && materials.TryGetValue(c.materials[k], out Material m))
                    {
                        keys.Add(new ObjectReferenceKeyframe { time = c.times[k], value = m });
                    }
                }
                if (keys.Count > 0) AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(c.path, type, c.property), keys.ToArray());
            }

            AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.loopTime = data.loop;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
            if (created) AssetDatabase.CreateAsset(clip, path);
            else EditorUtility.SetDirty(clip);
            return clip;
        }

        private static Type BindingType(string name)
        {
            switch (name)
            {
                case "Transform": return typeof(Transform);
                case "GameObject": return typeof(GameObject);
                case "MeshRenderer": return typeof(MeshRenderer);
                case "SkinnedMeshRenderer": return typeof(SkinnedMeshRenderer);
                case "ParticleSystemRenderer": return typeof(ParticleSystemRenderer);
                default: return null;
            }
        }

        /// <summary>
        /// [时间, 值, 入切线, 出切线]* → 曲线；阶跃段的两端切线为无穷大 (Unity 常量插值)
        /// </summary>
        private static AnimationCurve ToClipCurve(float[] flat, int[] steps)
        {
            var keys = new Keyframe[flat.Length / 4];
            for (int k = 0; k < keys.Length; k++) keys[k] = new Keyframe(flat[k * 4], flat[k * 4 + 1], flat[k * 4 + 2], flat[k * 4 + 3]);
            foreach (int s in steps ?? Array.Empty<int>())
            {
                if (s < 0 || s + 1 >= keys.Length) continue;
                keys[s].outTangent = float.PositiveInfinity;
                keys[s + 1].inTangent = float.PositiveInfinity;
            }
            return new AnimationCurve(keys);
        }

        /// <summary>
        /// NcAttachPrefab：在节点下嵌套被引用特效的 prefab 实例 (去掉其 EffectView，生命周期跟随外层特效)，
        /// 初始隐藏，由 FxAttachPrefab 按延迟激活
        /// </summary>
        private static void BuildAttach(GameObject go, ComponentJson c, string root, string effect)
        {
            if (c.attachType != 0)
            {
                Debug.LogWarning($"[EffectPrefabImporter] {effect}/{go.name}: 不支持 NcAttachPrefab.m_AttachType = {c.attachType}，跳过");
                return;
            }
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{root}/{c.prefab}.prefab");
            if (prefab == null)
            {
                Debug.LogWarning($"[EffectPrefabImporter] {effect}/{go.name}: 找不到嵌套特效 {c.prefab}，跳过");
                return;
            }
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, go.transform);
            instance.transform.localPosition = Vector3.zero;
            if (instance.TryGetComponent(out EffectView nestedView)) Object.DestroyImmediate(nestedView);
            instance.SetActive(false);

            var attach = go.AddComponent<FxAttachPrefab>();
            attach.instance = instance;
            attach.delay = c.delay;
            attach.repeatTime = c.repeatTime;
            attach.repeatCount = c.repeatCount;
            attach.lifeTime = c.prefabLifeTime;
        }

        // ------------------------------------------------------------ 资源

        private static void ImportTextures(string srcDir, string texDir)
        {
            if (!Directory.Exists(srcDir)) return;
            var copied = new List<string>();
            foreach (string src in Directory.GetFiles(srcDir, "*.png"))
            {
                string dst = $"{texDir}/{Path.GetFileName(src)}";
                File.Copy(src, dst, true);
                copied.Add(dst);
            }
            // 原版平铺模式 (0 Repeat / 1 Clamp / 2 Mirror / 3 MirrorOnce)，没有记录的贴图按 Repeat
            var wraps = new Dictionary<string, TextureWrapJson>();
            string settingsPath = Path.Combine(srcDir, "settings.json");
            if (File.Exists(settingsPath))
            {
                foreach (TextureWrapJson w in JsonUtility.FromJson<TextureSettingsJson>(File.ReadAllText(settingsPath)).textures ?? Array.Empty<TextureWrapJson>())
                {
                    wraps[w.file] = w;
                }
            }
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            foreach (string path in copied)
            {
                if (!(AssetImporter.GetAtPath(path) is TextureImporter importer)) continue;
                wraps.TryGetValue(Path.GetFileName(path), out TextureWrapJson wrap);
                var wrapU = (TextureWrapMode)(wrap != null ? wrap.wrapU : 0);
                var wrapV = (TextureWrapMode)(wrap != null ? wrap.wrapV : 0);
                if (importer.textureType == TextureImporterType.Default && importer.wrapModeU == wrapU && importer.wrapModeV == wrapV
                    && !importer.mipmapEnabled && importer.alphaIsTransparency) continue;
                importer.textureType = TextureImporterType.Default;
                importer.wrapModeU = wrapU;
                importer.wrapModeV = wrapV;
                importer.mipmapEnabled = false;
                importer.alphaIsTransparency = true;
                importer.SaveAndReimport();
            }
        }

        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");

        private static Material SaveMaterial(MaterialJson m, string matDir, string texDir, Dictionary<string, Shader> shaders)
        {
            if (!shaders.TryGetValue(m.shader, out Shader shader))
            {
                shader = Shader.Find(m.shader);
                if (shader == null) throw new InvalidOperationException($"[EffectPrefabImporter] 找不到 Shader {m.shader} (材质 {m.key})");
                shaders[m.shader] = shader;
            }

            string path = $"{matDir}/{SafeName(m.key)}.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(shader);
                AssetDatabase.CreateAsset(mat, path);
            }
            mat.shader = shader;
            ApplyKeywords(mat, m.keywords);
            foreach (TextureJson t in m.textures ?? Array.Empty<TextureJson>())
            {
                if (!mat.HasProperty(t.name)) continue;
                mat.SetTexture(t.name, AssetDatabase.LoadAssetAtPath<Texture2D>($"{texDir}/{Path.GetFileName(t.path)}"));
                mat.SetTextureScale(t.name, new Vector2(t.st[0], t.st[1]));
                mat.SetTextureOffset(t.name, new Vector2(t.st[2], t.st[3]));
            }
            foreach (FloatJson f in m.floats ?? Array.Empty<FloatJson>())
            {
                if (mat.HasProperty(f.name)) mat.SetFloat(f.name, f.value);
            }
            foreach (ColorJson c in m.colors ?? Array.Empty<ColorJson>())
            {
                if (mat.HasProperty(c.name)) mat.SetColor(c.name, ToColor(c.value));
            }
            mat.renderQueue = m.renderQueue >= 2500 ? m.renderQueue + TransparentQueueShift : m.renderQueue;
            EditorUtility.SetDirty(mat);
            return mat;
        }

        /// <summary>
        /// 设置材质关键字，并把 [Toggle(关键字)] 属性的数值同步成开关状态：
        /// 只设关键字时开关属性仍为 0，Unity 校验材质时会按属性把关键字关掉 (如 TwoTextures 的 FX_BLEND_ALPHA 失效后整块发黑)
        /// </summary>
        internal static void ApplyKeywords(Material mat, string[] keywords)
        {
            keywords = keywords ?? Array.Empty<string>();
            mat.shaderKeywords = keywords;
            Shader shader = mat.shader;
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                foreach (string attribute in shader.GetPropertyAttributes(i))
                {
                    if (!attribute.StartsWith("Toggle(", StringComparison.Ordinal) || !attribute.EndsWith(")", StringComparison.Ordinal)) continue;
                    string keyword = attribute.Substring(7, attribute.Length - 8);
                    mat.SetFloat(shader.GetPropertyName(i), Array.IndexOf(keywords, keyword) >= 0 ? 1f : 0f);
                }
            }
        }

        private static Mesh LoadMesh(string key, string exportDir, string meshDir, Dictionary<string, Mesh> meshes)
        {
            if (meshes.TryGetValue(key, out Mesh cached)) return cached;
            Mesh mesh;
            if (key == PlaneMesh)
            {
                mesh = SaveMesh($"{meshDir}/FxPlane.asset", new MeshFile
                {
                    Vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, -0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f) },
                    Uv = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f) },
                    Triangles = new[] { 0, 2, 1, 2, 3, 1 },
                });
            }
            else
            {
                MeshFile data = MeshFile.Parse(File.ReadAllText(Path.Combine(exportDir, key)));
                mesh = SaveMesh($"{meshDir}/{SafeName(Path.GetFileNameWithoutExtension(key))}.asset", data);
            }
            meshes[key] = mesh;
            return mesh;
        }

        private static Mesh SaveMesh(string path, MeshFile d)
        {
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            bool created = mesh == null;
            if (created) mesh = new Mesh();
            mesh.Clear();
            int count = d.Vertices.Length;
            mesh.indexFormat = count > 65535 ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16;
            mesh.vertices = d.Vertices;
            if (d.Uv != null && d.Uv.Length == count) mesh.uv = d.Uv;
            if (d.Uv2 != null && d.Uv2.Length == count) mesh.uv2 = d.Uv2;
            mesh.colors = d.Colors != null && d.Colors.Length == count ? d.Colors : Enumerable.Repeat(Color.white, count).ToArray();
            // 子网格与原版一致 (多材质渲染器按槽位对应)；没有记录时为单个
            if (d.Submeshes != null && d.Submeshes.Length > 1 && d.Submeshes.Sum() == d.Triangles.Length)
            {
                mesh.subMeshCount = d.Submeshes.Length;
                for (int s = 0, start = 0; s < d.Submeshes.Length; start += d.Submeshes[s], s++)
                {
                    mesh.SetTriangles(d.Triangles, start, d.Submeshes[s], s);
                }
            }
            else
            {
                mesh.triangles = d.Triangles;
            }
            if (d.BoneWeights != null && d.BoneWeights.Length == count && d.Bindposes != null && d.Bindposes.Length > 0)
            {
                mesh.boneWeights = d.BoneWeights;
                mesh.bindposes = d.Bindposes;
            }
            // 原版网格法线未导出：卡通 Shader 的光照用重算的法线
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            if (created) AssetDatabase.CreateAsset(mesh, path);
            else EditorUtility.SetDirty(mesh);
            return mesh;
        }

        /// <summary>
        /// 网格 JSON：vertices / uv / uv2 / colors 等为嵌套数组，JsonUtility 不支持，按数字序列手动解析；
        /// submeshes 为各子网格的索引数，蒙皮网格另有 boneIndices / boneWeights (每顶点 4 个) 与 bindposes (行主序 4×4)
        /// </summary>
        private class MeshFile
        {
            public Vector3[] Vertices;
            public Vector2[] Uv;
            public Vector2[] Uv2;
            public Color[] Colors;
            public int[] Triangles;
            public int[] Submeshes;
            public BoneWeight[] BoneWeights;
            public Matrix4x4[] Bindposes;

            public static MeshFile Parse(string json)
            {
                var file = new MeshFile
                {
                    Vertices = Group(Numbers(json, "vertices"), 3).Select(v => new Vector3(v[0], v[1], v[2])).ToArray(),
                    Uv = Group(Numbers(json, "uv"), 2).Select(v => new Vector2(v[0], v[1])).ToArray(),
                    Uv2 = Group(Numbers(json, "uv2"), 2).Select(v => new Vector2(v[0], v[1])).ToArray(),
                    Colors = Group(Numbers(json, "colors"), 4).Select(v => new Color(v[0], v[1], v[2], v[3])).ToArray(),
                    Triangles = Numbers(json, "triangles").Select(v => (int)v).ToArray(),
                    Submeshes = Numbers(json, "submeshes").Select(v => (int)v).ToArray(),
                };
                List<float[]> indices = Group(Numbers(json, "boneIndices"), 4).ToList();
                List<float[]> weights = Group(Numbers(json, "boneWeights"), 4).ToList();
                if (indices.Count > 0 && indices.Count == weights.Count)
                {
                    file.BoneWeights = indices.Select((b, i) => new BoneWeight
                    {
                        boneIndex0 = (int)b[0], boneIndex1 = (int)b[1], boneIndex2 = (int)b[2], boneIndex3 = (int)b[3],
                        weight0 = weights[i][0], weight1 = weights[i][1], weight2 = weights[i][2], weight3 = weights[i][3],
                    }).ToArray();
                    file.Bindposes = Group(Numbers(json, "bindposes"), 16).Select(m =>
                    {
                        var matrix = new Matrix4x4();
                        for (int r = 0; r < 4; r++)
                        {
                            for (int c = 0; c < 4; c++) matrix[r, c] = m[r * 4 + c];
                        }
                        return matrix;
                    }).ToArray();
                }
                return file;
            }

            private static List<float> Numbers(string json, string key)
            {
                var result = new List<float>();
                int start = json.IndexOf($"\"{key}\"", StringComparison.Ordinal);
                if (start < 0) return result;
                start = json.IndexOf('[', start);
                int depth = 0, i = start;
                var token = new System.Text.StringBuilder();
                for (; i < json.Length; i++)
                {
                    char ch = json[i];
                    if (ch == '[') depth++;
                    else if (ch == ']') depth--;
                    if (char.IsDigit(ch) || ch == '-' || ch == '.' || ch == 'e' || ch == 'E' || ch == '+')
                    {
                        token.Append(ch);
                        continue;
                    }
                    if (token.Length > 0)
                    {
                        result.Add(float.Parse(token.ToString(), System.Globalization.CultureInfo.InvariantCulture));
                        token.Clear();
                    }
                    if (depth == 0) break;
                }
                return result;
            }

            private static IEnumerable<float[]> Group(List<float> values, int size)
            {
                for (int i = 0; i + size <= values.Count; i += size) yield return values.GetRange(i, size).ToArray();
            }
        }

        // ------------------------------------------------------------ 序列化属性写入

        private static int ApplyEntries(SerializedObject so, EntryJson[] entries)
        {
            int unknown = 0;
            foreach (EntryJson e in entries)
            {
                if (!ApplyEntry(so, e)) unknown++;
            }
            so.ApplyModifiedPropertiesWithoutUndo();
            return unknown;
        }

        private static bool ApplyEntry(SerializedObject so, EntryJson e)
        {
            SerializedProperty prop = so.FindProperty(e.p);
            if (prop == null) return ApplyComponent(so, e);
            switch (prop.propertyType)
            {
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.ArraySize:
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.Enum:
                    prop.intValue = e.t == "f" ? (int)e.f : e.i;
                    return true;
                case SerializedPropertyType.Boolean:
                    prop.boolValue = e.i != 0;
                    return true;
                case SerializedPropertyType.Float:
                    prop.floatValue = e.t == "f" ? e.f : e.i;
                    return true;
                case SerializedPropertyType.Color:
                    if (e.t != "c") return false;
                    prop.colorValue = ToColor(e.a);
                    return true;
                case SerializedPropertyType.AnimationCurve:
                    if (e.t != "k") return false;
                    prop.animationCurveValue = ToCurve(e.a, e.i);
                    return true;
                case SerializedPropertyType.Gradient:
                    if (e.t != "g") return false;
                    prop.gradientValue = ToGradient(e);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// "a.b.x" 找不到时，按父属性 (Vector2/3/4、Quaternion、Color) 写入分量
        /// </summary>
        private static bool ApplyComponent(SerializedObject so, EntryJson e)
        {
            int dot = e.p.LastIndexOf('.');
            if (dot < 0 || e.t != "f") return false;
            SerializedProperty parent = so.FindProperty(e.p.Substring(0, dot));
            if (parent == null) return false;
            string axis = e.p.Substring(dot + 1);
            int index = axis == "x" ? 0 : axis == "y" ? 1 : axis == "z" ? 2 : axis == "w" ? 3 : -1;
            if (index < 0) return false;
            switch (parent.propertyType)
            {
                case SerializedPropertyType.Vector2:
                    Vector2 v2 = parent.vector2Value;
                    v2[index] = e.f;
                    parent.vector2Value = v2;
                    return true;
                case SerializedPropertyType.Vector3:
                    Vector3 v3 = parent.vector3Value;
                    v3[index] = e.f;
                    parent.vector3Value = v3;
                    return true;
                case SerializedPropertyType.Vector4:
                    Vector4 v4 = parent.vector4Value;
                    v4[index] = e.f;
                    parent.vector4Value = v4;
                    return true;
                case SerializedPropertyType.Quaternion:
                    Quaternion q = parent.quaternionValue;
                    q[index] = e.f;
                    parent.quaternionValue = q;
                    return true;
                default:
                    return false;
            }
        }

        private static AnimationCurve ToCurve(float[] flat, int wrap)
        {
            var keys = new Keyframe[flat.Length / 4];
            for (int k = 0; k < keys.Length; k++) keys[k] = new Keyframe(flat[k * 4], flat[k * 4 + 1], flat[k * 4 + 2], flat[k * 4 + 3]);
            return new AnimationCurve(keys) { preWrapMode = (WrapMode)(wrap >> 4), postWrapMode = (WrapMode)(wrap & 15) };
        }

        private static Gradient ToGradient(EntryJson e)
        {
            var colors = new GradientColorKey[e.a.Length / 4];
            for (int k = 0; k < colors.Length; k++) colors[k] = new GradientColorKey(new Color(e.a[k * 4], e.a[k * 4 + 1], e.a[k * 4 + 2]), e.a[k * 4 + 3]);
            var alphas = new GradientAlphaKey[e.b.Length / 2];
            for (int k = 0; k < alphas.Length; k++) alphas[k] = new GradientAlphaKey(e.b[k * 2], e.b[k * 2 + 1]);
            var gradient = new Gradient { mode = (GradientMode)e.i };
            gradient.SetKeys(colors, alphas);
            return gradient;
        }

        private static FxCurve ToFxCurve(CurveJson c)
        {
            var keys = (c.keys ?? Array.Empty<KeyJson>()).Select(k => new Keyframe(k.time, k.value, k.inTangent, k.outTangent)).ToArray();
            return new FxCurve
            {
                type = (FxCurveType)Enum.Parse(typeof(FxCurveType), c.type),
                x = c.axes[0], y = c.axes[1], z = c.axes[2], w = c.axes[3],
                valueScale = c.valueScale,
                from = ToColor(c.from),
                to = ToColor(c.to),
                curve = new AnimationCurve(keys),
            };
        }

        private static float EstimateLifetime(EffectJson effect)
        {
            float life = 0.5f;
            foreach (NodeJson node in effect.nodes)
            {
                foreach (ComponentJson c in node.components ?? Array.Empty<ComponentJson>())
                {
                    if (c.type == "Curve") life = Mathf.Max(life, c.delay + c.duration * Mathf.Max(1, c.loop ? c.loopCount : 1));
                    if (c.type == "Sprite" && c.fps > 0f) life = Mathf.Max(life, c.delay + c.frameCount / c.fps);
                }
            }
            return Mathf.Min(life, 5f);
        }

        private static Vector3 ToVector3(float[] v) => new Vector3(v[0], v[1], v[2]);
        private static Vector2 ToVector2(float[] v) => v != null && v.Length >= 2 ? new Vector2(v[0], v[1]) : Vector2.zero;
        private static Color ToColor(float[] c) => c != null && c.Length >= 4 ? new Color(c[0], c[1], c[2], c[3]) : Color.white;

        private static string SafeName(string name)
        {
            foreach (char ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
            return name;
        }
    }
}
