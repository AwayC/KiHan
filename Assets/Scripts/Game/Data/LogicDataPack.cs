using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using KiHan.Asset;
using KiHan.Config;
using KiHan.Network.Battle;
using UnityEngine;

namespace KiHan.Logic.Data
{
    // ======================= 数据包 DTO (只含整数 / 字符串 / 布尔 / 下标，JsonUtility 读写) =======================

    /// <summary>
    /// 逻辑数据包：逻辑层用到的全部角色数据 (CharacterRegistry → CharacterManifest → AnimationFrameData / CharacterSpriteLibrary，
    /// actions / skills / spawns / buffs JSON 原文，暴击参数、基础包关系) 与秘卷表。
    /// Unity 编辑器导出 (KiHan/服务器/导出逻辑数据包)，服务器与无头客户端加载后还原同样的对象图，CharacterFactory 原样构建模板。
    /// 数据包 UTF-8 字节的 FNV-1a 64 即 data_hash (进房 2001 上报，与服务器不一致时拒绝进房)
    /// </summary>
    [Serializable]
    public class LogicDataPack
    {
        public const int CurrentFormat = 1;

        public int format;

        /// <summary>导出时的 GameConfig.LOGIC_VERSION</summary>
        public string logicVersion;

        /// <summary>来源说明 (如 unity / dev-roster)，不含时间等易变信息，保证同样的数据导出同样的字节</summary>
        public string source;

        public List<PackLibrary> libraries = new List<PackLibrary>();
        public List<PackClip> clips = new List<PackClip>();
        public List<PackCharacter> characters = new List<PackCharacter>();
        public List<PackRegistryEntry> registry = new List<PackRegistryEntry>();
        public List<PackScroll> scrolls = new List<PackScroll>();
    }

    /// <summary>帧库 (CharacterSpriteLibrary)：逻辑只用判定盒与锚点</summary>
    [Serializable]
    public class PackLibrary
    {
        public string name;
        public List<PackFrame> frames = new List<PackFrame>();
    }

    [Serializable]
    public class PackFrame
    {
        public string name;
        public List<PackAnchor> anchors = new List<PackAnchor>();
        public List<PackBox> hurt = new List<PackBox>();
        public List<PackBox> hit = new List<PackBox>();
    }

    [Serializable]
    public class PackAnchor
    {
        public string name;
        public int x;
        public int y;
    }

    [Serializable]
    public class PackBox
    {
        public int cx;
        public int cy;
        public int w;
        public int h;
        public int side;
        public string tag;
    }

    /// <summary>动画 (AnimationFrameData)：资源名即 animKey</summary>
    [Serializable]
    public class PackClip
    {
        public string name;
        public string animName;

        /// <summary>帧库下标，-1 为未设置</summary>
        public int library = -1;

        public List<PackStep> steps = new List<PackStep>();
    }

    [Serializable]
    public class PackStep
    {
        public int frame;
        public int duration;
    }

    /// <summary>角色包清单 (CharacterManifest) 的逻辑部分</summary>
    [Serializable]
    public class PackCharacter
    {
        public int id;
        public string assetName;
        public string displayName;
        public string critRate;
        public string critMultiplier;

        /// <summary>基础包在 characters 中的下标，-1 为没有</summary>
        public int basePackage = -1;

        public bool hasActions;
        public bool hasSkills;
        public bool hasSpawns;
        public bool hasBuffs;
        public string actions;
        public string skills;
        public string spawns;
        public string buffs;

        /// <summary>
        /// 各配置按 Unity JsonUtility 解析后的 DTO 转储哈希 (LogicDtoDump，16 位十六进制)：加载时用本端解析结果重算比对
        /// </summary>
        public string actionsDump;
        public string skillsDump;
        public string spawnsDump;
        public string buffsDump;

        /// <summary>动画在 clips 中的下标 (保持清单顺序)，-1 为空引用</summary>
        public List<int> animations = new List<int>();
    }

    [Serializable]
    public class PackRegistryEntry
    {
        public bool enabled;

        /// <summary>角色在 characters 中的下标，-1 为空引用</summary>
        public int manifest = -1;
    }

    /// <summary>秘卷 (SecretScrollEntry)</summary>
    [Serializable]
    public class PackScroll
    {
        public string id;
        public string name;
        public string cooldown;

        /// <summary>是否配置了图标 (只记录；图标只影响表现，加载时不还原)</summary>
        public bool hasIcon;

        public BuffData buff = new BuffData();

        /// <summary>Buff 配置的 DTO 转储哈希 (Unity 资源反序列化的对象 vs 本端 JSON 解析的对象)</summary>
        public string buffDump;
    }

    // ======================= 构建 (Unity 编辑器导出 / 工具导出开发角色包) =======================

    /// <summary>
    /// 从注册表构建数据包 (纯 C#：Unity 编辑器导出真实数据，测试与服务端工具导出代码构造的开发角色包)
    /// </summary>
    public static class LogicDataPackBuilder
    {
        public static LogicDataPack Build(CharacterRegistry registry, SecretScrollRegistry scrolls, string source)
        {
            if (registry == null) throw new ArgumentNullException(nameof(registry), "[LogicDataPack] 没有角色注册表");
            var pack = new LogicDataPack { format = LogicDataPack.CurrentFormat, logicVersion = GameConfig.LOGIC_VERSION, source = source ?? string.Empty };
            var characters = new Dictionary<CharacterManifest, int>();
            var clips = new Dictionary<AnimationFrameData, int>();
            var libraries = new Dictionary<CharacterSpriteLibrary, int>();

            foreach (CharacterRegistryEntry entry in registry.characters)
            {
                int index = entry != null && entry.manifest != null ? AddCharacter(pack, entry.manifest, characters, clips, libraries) : -1;
                pack.registry.Add(new PackRegistryEntry { enabled = entry != null && entry.enabled, manifest = index });
            }

            if (scrolls != null)
            {
                foreach (SecretScrollEntry scroll in scrolls.scrolls)
                {
                    if (scroll == null) continue;
                    pack.scrolls.Add(new PackScroll
                    {
                        id = scroll.id,
                        name = scroll.name,
                        cooldown = scroll.cooldown,
                        hasIcon = scroll.icon != null,
                        buff = scroll.buff,
                        buffDump = DumpHash(scroll.buff)
                    });
                }
            }
            return pack;
        }

        /// <summary>数据包序列化为 JSON (JsonUtility，紧凑格式)</summary>
        public static string ToJson(LogicDataPack pack)
        {
            return JsonUtility.ToJson(pack, false);
        }

        /// <summary>数据包的 UTF-8 字节 (无 BOM)：落盘与计算 data_hash 都用它</summary>
        public static byte[] ToBytes(LogicDataPack pack)
        {
            return new UTF8Encoding(false).GetBytes(ToJson(pack));
        }

        /// <summary>按注册表现场构建数据包并计算 data_hash (Unity 编辑器内运行时取当前数据的哈希)</summary>
        public static string ComputeDataHash(CharacterRegistry registry, SecretScrollRegistry scrolls, string source)
        {
            byte[] bytes = ToBytes(Build(registry, scrolls, source));
            return BattleIdentity.FormatHash(Fnv1a64.Hash(bytes, 0, bytes.Length));
        }

        private static int AddCharacter(LogicDataPack pack, CharacterManifest manifest, Dictionary<CharacterManifest, int> characters,
            Dictionary<AnimationFrameData, int> clips, Dictionary<CharacterSpriteLibrary, int> libraries)
        {
            if (characters.TryGetValue(manifest, out int existing)) return existing;
            int index = pack.characters.Count;
            var dto = new PackCharacter
            {
                id = manifest.id,
                assetName = manifest.name,
                displayName = manifest.displayName,
                critRate = manifest.critRate,
                critMultiplier = manifest.critMultiplier
            };
            characters[manifest] = index;
            pack.characters.Add(dto);

            // 基础包按引用登记 (可能不在注册表中)；成环时 ResolvedBasePackage 为 null，加载后同样不继承
            if (manifest.basePackage != null) dto.basePackage = AddCharacter(pack, manifest.basePackage, characters, clips, libraries);

            dto.hasActions = ReadConfig<ActionDataContainer>(manifest.actions, out dto.actions, out dto.actionsDump);
            dto.hasSkills = ReadConfig<SkillDataContainer>(manifest.skills, out dto.skills, out dto.skillsDump);
            dto.hasSpawns = ReadConfig<SpawnDataContainer>(manifest.spawns, out dto.spawns, out dto.spawnsDump);
            dto.hasBuffs = ReadConfig<BuffDataContainer>(manifest.buffs, out dto.buffs, out dto.buffsDump);

            foreach (AnimationFrameData clip in manifest.animations)
            {
                dto.animations.Add(clip != null ? AddClip(pack, clip, clips, libraries) : -1);
            }
            return index;
        }

        private static bool ReadConfig<T>(TextAsset asset, out string text, out string dump) where T : class
        {
            if (asset == null)
            {
                text = string.Empty;
                dump = string.Empty;
                return false;
            }
            text = asset.text;
            dump = DumpHash(JsonUtility.FromJson<T>(text));
            return true;
        }

        private static int AddClip(LogicDataPack pack, AnimationFrameData clip, Dictionary<AnimationFrameData, int> clips, Dictionary<CharacterSpriteLibrary, int> libraries)
        {
            if (clips.TryGetValue(clip, out int existing)) return existing;
            var dto = new PackClip { name = clip.name, animName = clip.AnimName, library = clip.Library != null ? AddLibrary(pack, clip.Library, libraries) : -1 };
            if (clip.Steps != null)
            {
                foreach (AnimationFrameData.AnimStep step in clip.Steps)
                {
                    dto.steps.Add(step != null ? new PackStep { frame = step.FrameIndex, duration = step.Duration } : new PackStep { frame = -1, duration = 0 });
                }
            }
            int index = pack.clips.Count;
            clips[clip] = index;
            pack.clips.Add(dto);
            return index;
        }

        private static int AddLibrary(LogicDataPack pack, CharacterSpriteLibrary library, Dictionary<CharacterSpriteLibrary, int> libraries)
        {
            if (libraries.TryGetValue(library, out int existing)) return existing;
            var dto = new PackLibrary { name = library.name };
            foreach (SpriteFrameData frame in library.AllFrames)
            {
                var f = new PackFrame { name = frame != null ? frame.Name : null };
                if (frame != null)
                {
                    foreach (EffectAnchorInfo anchor in frame.EffectAnchors) f.anchors.Add(new PackAnchor { name = anchor.Name, x = anchor.Position.x, y = anchor.Position.y });
                    foreach (LogicBox box in frame.HurtBoxes) f.hurt.Add(ToDto(box));
                    foreach (LogicBox box in frame.HitBoxes) f.hit.Add(ToDto(box));
                }
                dto.frames.Add(f);
            }
            int index = pack.libraries.Count;
            libraries[library] = index;
            pack.libraries.Add(dto);
            return index;
        }

        private static PackBox ToDto(LogicBox box)
        {
            return new PackBox { cx = box.Center.x, cy = box.Center.y, w = box.Size.x, h = box.Size.y, side = box.Side, tag = box.Tag };
        }

        internal static string DumpHash(object dto)
        {
            return BattleIdentity.FormatHash(LogicDtoDump.Hash(dto));
        }
    }

    // ======================= 加载 (服务器 / 无头客户端) =======================

    /// <summary>
    /// 加载后的逻辑数据：还原的注册表与秘卷表、data_hash、解析一致性检查结果
    /// </summary>
    public sealed class LogicDataSet
    {
        public LogicDataPack Pack { get; private set; }
        public CharacterRegistry Registry { get; private set; }
        public SecretScrollRegistry Scrolls { get; private set; }

        /// <summary>数据包字节的 FNV-1a 64 (16 位小写十六进制)</summary>
        public string DataHash { get; private set; }

        /// <summary>
        /// 加载问题：数据包的逻辑版本与本端不一致、本端 JSON 解析结果与 Unity 导出时不一致 (DTO 转储哈希)、下标越界等。
        /// 非空时本端算出的结果可能与客户端不同，校验器不能用于裁决
        /// </summary>
        public List<string> Problems { get; } = new List<string>();

        /// <summary>已启用的角色 ID (注册表顺序)</summary>
        public List<int> CharacterIds { get; } = new List<int>();

        public static LogicDataSet LoadFile(string path)
        {
            return Load(File.ReadAllBytes(path));
        }

        public static LogicDataSet Load(byte[] utf8)
        {
            if (utf8 == null || utf8.Length == 0) throw new InvalidDataException("[LogicDataPack] 数据包为空");
            int offset = utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF ? 3 : 0;
            if (offset != 0) throw new InvalidDataException("[LogicDataPack] 数据包不能带 BOM (data_hash 按导出的原始字节计算)");
            string json = Encoding.UTF8.GetString(utf8);
            LogicDataPack pack = JsonUtility.FromJson<LogicDataPack>(json);
            if (pack == null || pack.format != LogicDataPack.CurrentFormat)
            {
                throw new InvalidDataException($"[LogicDataPack] 不支持的数据包格式 {(pack != null ? pack.format : -1)} (本端 {LogicDataPack.CurrentFormat})");
            }
            var set = new LogicDataSet { Pack = pack, DataHash = BattleIdentity.FormatHash(Fnv1a64.Hash(utf8, 0, utf8.Length)) };
            set.Build();
            return set;
        }

        /// <summary>
        /// 注入两张注册表并清空模板缓存，设置本端的 data_hash (BattleIdentity.DataHash)
        /// </summary>
        public void Install()
        {
            CharacterRegistry.SetInstance(Registry);
            SecretScrollRegistry.SetInstance(Scrolls);
            CharacterFactory.ClearTemplates();
            BattleIdentity.DataHash = DataHash;
        }

        /// <summary>
        /// 预加载全部已启用角色的模板 (服务器启动时调用，之后模板只读、永不清理)；返回模板数
        /// </summary>
        public int PreloadTemplates()
        {
            int count = 0;
            foreach (int id in CharacterIds)
            {
                if (CharacterFactory.GetTemplate(id) != null) count++;
            }
            return count;
        }

        private void Build()
        {
            if (Pack.logicVersion != GameConfig.LOGIC_VERSION)
            {
                Problems.Add($"数据包导出时的逻辑版本 {Pack.logicVersion} 与本端 {GameConfig.LOGIC_VERSION} 不一致");
            }

            var libraries = new CharacterSpriteLibrary[Pack.libraries.Count];
            for (int i = 0; i < libraries.Length; i++) libraries[i] = BuildLibrary(Pack.libraries[i]);

            var clips = new AnimationFrameData[Pack.clips.Count];
            for (int i = 0; i < clips.Length; i++)
            {
                PackClip dto = Pack.clips[i];
                var clip = ScriptableObject.CreateInstance<AnimationFrameData>();
                clip.name = dto.name;
                clip.AnimName = dto.animName;
                clip.Library = At(libraries, dto.library, $"动画 {dto.name} 的帧库");
                foreach (PackStep step in dto.steps) clip.Steps.Add(step.frame < 0 ? null : new AnimationFrameData.AnimStep { FrameIndex = step.frame, Duration = step.duration });
                clips[i] = clip;
            }

            var manifests = new CharacterManifest[Pack.characters.Count];
            for (int i = 0; i < manifests.Length; i++)
            {
                PackCharacter dto = Pack.characters[i];
                var m = ScriptableObject.CreateInstance<CharacterManifest>();
                m.name = dto.assetName;
                m.id = dto.id;
                m.displayName = dto.displayName;
                m.critRate = dto.critRate;
                m.critMultiplier = dto.critMultiplier;
                m.actions = Config<ActionDataContainer>(dto, "actions", dto.hasActions, dto.actions, dto.actionsDump);
                m.skills = Config<SkillDataContainer>(dto, "skills", dto.hasSkills, dto.skills, dto.skillsDump);
                m.spawns = Config<SpawnDataContainer>(dto, "spawns", dto.hasSpawns, dto.spawns, dto.spawnsDump);
                m.buffs = Config<BuffDataContainer>(dto, "buffs", dto.hasBuffs, dto.buffs, dto.buffsDump);
                m.animations.Clear();
                foreach (int clip in dto.animations) m.animations.Add(clip < 0 ? null : At(clips, clip, $"角色 {dto.id} 的动画"));
                manifests[i] = m;
            }
            for (int i = 0; i < manifests.Length; i++)
            {
                int basePackage = Pack.characters[i].basePackage;
                if (basePackage >= 0) manifests[i].basePackage = At(manifests, basePackage, $"角色 {manifests[i].id} 的基础包");
            }

            Registry = ScriptableObject.CreateInstance<CharacterRegistry>();
            Registry.name = "CharacterRegistry";
            foreach (PackRegistryEntry entry in Pack.registry)
            {
                CharacterManifest manifest = entry.manifest < 0 ? null : At(manifests, entry.manifest, "注册表条目");
                Registry.characters.Add(new CharacterRegistryEntry { enabled = entry.enabled, manifest = manifest });
                if (entry.enabled && manifest != null && !CharacterIds.Contains(manifest.id)) CharacterIds.Add(manifest.id);
            }

            Scrolls = ScriptableObject.CreateInstance<SecretScrollRegistry>();
            Scrolls.name = "SecretScrollRegistry";
            foreach (PackScroll dto in Pack.scrolls)
            {
                // 图标 (Sprite) 不进数据包：它只决定佩戴时秘卷技能的图标 key (SkillInfo.icon，表现层)，不参与逻辑与状态哈希
                var entry = new SecretScrollEntry { id = dto.id, name = dto.name, cooldown = dto.cooldown, buff = dto.buff };
                Scrolls.scrolls.Add(entry);
                string dump = LogicDataPackBuilder.DumpHash(dto.buff);
                if (dump != dto.buffDump) Problems.Add($"秘卷 {dto.id} 的 Buff 解析结果与导出时不一致 (DTO 转储哈希 {dump} ≠ {dto.buffDump})");
            }
        }

        private TextAsset Config<T>(PackCharacter dto, string kind, bool present, string text, string expectedDump) where T : class
        {
            if (!present) return null;
            string dump = LogicDataPackBuilder.DumpHash(JsonUtility.FromJson<T>(text));
            if (dump != expectedDump) Problems.Add($"角色 {dto.id} 的 {kind}.json 解析结果与 Unity 导出时不一致 (DTO 转储哈希 {dump} ≠ {expectedDump})");
            return new TextAsset(text) { name = kind };
        }

        private static CharacterSpriteLibrary BuildLibrary(PackLibrary dto)
        {
            var library = ScriptableObject.CreateInstance<CharacterSpriteLibrary>();
            library.name = dto.name;
            foreach (PackFrame f in dto.frames)
            {
                var frame = new SpriteFrameData { Name = f.name };
                foreach (PackAnchor a in f.anchors) frame.EffectAnchors.Add(new EffectAnchorInfo { Name = a.name, Position = new Vector2Int(a.x, a.y) });
                foreach (PackBox b in f.hurt) frame.HurtBoxes.Add(FromDto(b));
                foreach (PackBox b in f.hit) frame.HitBoxes.Add(FromDto(b));
                library.AllFrames.Add(frame);
            }
            return library;
        }

        private static LogicBox FromDto(PackBox b)
        {
            return new LogicBox(new Vector2Int(b.cx, b.cy), new Vector2Int(b.w, b.h), b.side, b.tag);
        }

        private static T At<T>(T[] items, int index, string what) where T : class
        {
            if (index < 0 || index >= items.Length) throw new InvalidDataException($"[LogicDataPack] {what} 下标越界: {index} (共 {items.Length})");
            return items[index];
        }
    }

    /// <summary>
    /// 本端运行数据的 data_hash：Unity 编辑器内按当前注册表现场计算；打包后读取导出时生成的 Resources/Config/LogicDataHash
    /// (构建前由 LogicDataExporter 自动更新)。无头环境由 LogicDataSet.Install 设置
    /// </summary>
    public static class LogicDataHash
    {
        public const string ResourcePath = "Config/LogicDataHash";

        public static string Resolve()
        {
#if UNITY_EDITOR
            return LogicDataPackBuilder.ComputeDataHash(CharacterRegistry.Instance, SecretScrollRegistry.Instance, LogicDataSource.Unity);
#else
            TextAsset text = AssetManager.Instance.Load<TextAsset>(ResourcePath);
            return text != null ? text.text.Trim() : string.Empty;
#endif
        }
    }

    /// <summary>数据包来源标记 (写入 LogicDataPack.source，参与 data_hash)</summary>
    public static class LogicDataSource
    {
        public const string Unity = "unity";
        public const string DevRoster = "dev-roster";
    }
}
