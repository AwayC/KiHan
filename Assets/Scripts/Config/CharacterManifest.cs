using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace KiHan.Config
{
    /// <summary>
    /// 角色包清单：一个文件夹就是一个角色，文件夹根目录放一份本清单 (Character.asset)
    ///
    /// 目录约定 (以清单所在目录为包根目录)：
    /// - Config/actions.json、skills.json、spawns.json、buffs.json
    /// - 任意位置的 AnimationFrameData (资源名即 animKey) 与帧库
    /// - 任意位置的特效 / 演出 prefab、SoundCue 与音频、UI/ 下的图片 (头像、技能图标)
    ///
    /// 包内资源按"相对包根目录的路径 (不含扩展名)"作为 key 引用，多图切片追加 "#子图名"，
    /// 如 effect/lxw/ball、UI/90001_SkillIconAtlas#90001_SkillIconAtlas_0；json 中只写 key，包可以整体移动或改名。
    /// 配置、动画与资源表由编辑器菜单 "KiHan/角色/刷新全部角色包" (或文件变化时自动) 按目录收集，只需手填身份信息。
    /// </summary>
    [CreateAssetMenu(fileName = "Character", menuName = "KiHan/Character Manifest")]
    public class CharacterManifest : ScriptableObject
    {
        public const string FileName = "Character";

        /// <summary>
        /// 生成物、特效对象池等需要全局唯一的资源地址前缀：pkg/{id}/{key}
        /// </summary>
        private const string AddressPrefix = "pkg/";

        [Header("身份 (手动填写)")]
        [Tooltip("角色 ID，全局唯一 (注册表与出战配置按此引用)")]
        public int id;

        [Tooltip("战斗 HUD 显示的角色名")]
        public string displayName;

        [Tooltip("战斗 HUD 头像")]
        public Sprite headshot;

        [Tooltip("立绘 (选人、对战 Loading)；为空时用头像")]
        public Sprite portrait;

        /// <summary>
        /// 立绘，没有时退回头像
        /// </summary>
        public Sprite Portrait => portrait != null ? portrait : headshot;

        [Header("战斗属性 (手动填写，定点数字符串)")]
        [Tooltip("暴击率 0~1 (生成物命中按主人计算)")]
        public string critRate = "0.15";

        [Tooltip("暴击伤害倍率 (≥ 1)")]
        public string critMultiplier = "1.5";

        [Header("基础包 (手动填写，可选)")]
        [Tooltip("继承的角色包：本包没有的动画 (按资源名)、动作 (按 id)、技能 / 生成物 / Buff 配置与资源 key 从基础包补充，本包同名的覆盖基础包。" +
                 "如外道魔像 50373 以带土 90081 为基础包，开大后切到本包的 gedo_* 动作")]
        public CharacterManifest basePackage;

        [Header("3D 模型 (手动填写；序列帧角色留空)")]
        [Tooltip("3D 角色模型预制体 (根节点挂 ActorModel，原版 VPlayerActor.A3D 角色由 KiHan/资源/导入原版特效 生成到 Model/)。" +
                 "设置后不再绘制帧库精灵，帧库只提供判定盒与锚点")]
        public GameObject model;

        [Tooltip("模型缩放 (只影响画面)")]
        public float modelScale = 1f;

        [Tooltip("模型相对脚底的偏移 (像素，x 面朝方向为正，y 向上；只影响画面，不影响判定盒)。Play 模式下修改即时生效")]
        public Vector2 modelOffset;

        [Tooltip("该角色在场时相机取景的放大倍数 (正交尺寸倍率，≥ 1；画面下沿不动)，体型大的角色用来装下整个模型")]
        public float cameraZoomOut = 1f;

        [Header("配置 (自动收集 Config/ 目录)")]
        public TextAsset actions;
        public TextAsset skills;
        public TextAsset spawns;
        public TextAsset buffs;

        [Header("动画 (自动收集包内全部 AnimationFrameData)")]
        public List<AnimationFrameData> animations = new List<AnimationFrameData>();

        [Header("包内资源表 (自动收集包内 prefab、SoundCue、音频与 UI/ 下的图片)")]
        public List<CharacterResource> resources = new List<CharacterResource>();

        [NonSerialized] private Dictionary<string, Object> _lookup;
        [NonSerialized] private Dictionary<string, string> _addresses;

        /// <summary>
        /// 生效的基础包：基础包链上有循环引用 (含引用自己) 时为 null，不继承 (校验器报错)
        /// </summary>
        public CharacterManifest ResolvedBasePackage => basePackage != null && !BaseChainHasCycle() ? basePackage : null;

        /// <summary>
        /// 基础包链是否成环 (快慢指针，不分配)
        /// </summary>
        public bool BaseChainHasCycle()
        {
            CharacterManifest slow = this, fast = this;
            while (fast != null && fast.basePackage != null)
            {
                slow = slow.basePackage;
                fast = fast.basePackage.basePackage;
                if (slow == fast) return true;
            }
            return false;
        }

        /// <summary>
        /// 按 key 查找包内资源 (本包没有时查基础包)，没有或类型不符返回 null
        /// </summary>
        public T FindResource<T>(string key) where T : Object
        {
            if (string.IsNullOrEmpty(key)) return null;
            BuildLookup();
            if (_lookup.TryGetValue(key, out Object asset) && asset is T found) return found;
            CharacterManifest basePkg = ResolvedBasePackage;
            return basePkg != null ? basePkg.FindResource<T>(key) : null;
        }

        /// <summary>
        /// key 对应包内 prefab 时返回其全局唯一地址 (pkg/{id}/{key}，缓存，不产生 GC) 与 prefab
        /// </summary>
        public bool TryGetPrefab(string key, out string address, out GameObject prefab)
        {
            prefab = FindResource<GameObject>(key);
            if (prefab == null)
            {
                address = null;
                return false;
            }

            if (!_addresses.TryGetValue(key, out address))
            {
                address = $"{AddressPrefix}{id}/{key}";
                _addresses[key] = address;
            }
            return true;
        }

        private void BuildLookup()
        {
            if (_lookup != null) return;
            _lookup = new Dictionary<string, Object>(resources.Count, StringComparer.Ordinal);
            _addresses = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (CharacterResource res in resources)
            {
                if (!string.IsNullOrEmpty(res.key) && res.asset != null) _lookup[res.key] = res.asset;
            }
        }

        /// <summary>
        /// 资源表被修改后重建索引 (编辑器刷新角色包时调用；代码赋值不会触发 OnValidate)
        /// </summary>
        public void ResetLookup()
        {
            _lookup = null;
            _addresses = null;
        }

        private void OnValidate()
        {
            // 资源表在 Inspector 中被手动编辑后重建索引
            ResetLookup();
        }
    }

    [Serializable]
    public struct CharacterResource
    {
        [Tooltip("相对包根目录的路径 (不含扩展名)，多图切片追加 #子图名")]
        public string key;

        public Object asset;
    }
}
