using System.Collections.Generic;
using KiHan.Config;
using KiHan.Logic;
using UnityEngine;

/// <summary>
/// 代码构造的开发用角色包 (不读取 .asset)：在拿到 Unity 导出的真实逻辑数据包之前，用它打通无头客户端与服务器校验的流程。
/// 配置走与游戏相同的路径：actions / skills / spawns / buffs 为 JSON 文本 (经 JsonUtility + DTO.ToRuntime)，动画为 AnimationFrameData + 帧库。
/// - 99001 近战：三段普攻 (第三段击飞)、多段技能 1 (加 Buff)、技能 2 发射生成物、奥义 (霸体、耗查克拉)、秘卷技能、替身
/// - 99002 远程：普攻距离更远，技能 2 连发两个生成物，暴击率更高
/// - 99003 重型：以 99001 为基础包，只覆盖普攻 1 (伤害更高) 与暴击参数，沿用基础包的技能 / 生成物 / Buff
/// 秘卷表：dev_scroll (CD 15 秒，加 dev_rage 伤害 Buff)
/// </summary>
public static class DevRoster
{
    public const int Melee = 99001;
    public const int Ranged = 99002;
    public const int Heavy = 99003;
    public const string Scroll = "dev_scroll";

    public static readonly int[] Ids = { Melee, Ranged, Heavy };

    /// <summary>构造全部角色包并注入两张注册表 (清空模板缓存)</summary>
    public static void Install()
    {
        CharacterRegistry.SetInstance(BuildRegistry());
        SecretScrollRegistry.SetInstance(BuildScrolls());
        CharacterFactory.ClearTemplates();
    }

    public static CharacterRegistry BuildRegistry()
    {
        CharacterManifest melee = Manifest(Melee, "dev_melee", "0.15", "1.5", Actions(reach: 60, spawnCount: 1, attack1Damage: "45"), Skills, Spawns, Buffs);
        CharacterManifest ranged = Manifest(Ranged, "dev_ranged", "0.3", "1.6", Actions(reach: 110, spawnCount: 2, attack1Damage: "35"), Skills, Spawns, Buffs);
        CharacterManifest heavy = Manifest(Heavy, "dev_heavy", "0.05", "2", HeavyActions, null, null, null);
        heavy.basePackage = melee;
        // 基础包没有的动画只需要本包覆盖的那一个
        heavy.animations.Clear();
        heavy.animations.Add(Clip("Attack1", 12, 3, 6, 70));

        var registry = ScriptableObject.CreateInstance<CharacterRegistry>();
        registry.characters.Add(new CharacterRegistryEntry { enabled = true, manifest = melee });
        registry.characters.Add(new CharacterRegistryEntry { enabled = true, manifest = ranged });
        registry.characters.Add(new CharacterRegistryEntry { enabled = true, manifest = heavy });
        return registry;
    }

    public static SecretScrollRegistry BuildScrolls()
    {
        var scrolls = ScriptableObject.CreateInstance<SecretScrollRegistry>();
        scrolls.scrolls.Add(new SecretScrollEntry
        {
            id = Scroll,
            name = "开发秘卷",
            cooldown = "15",
            // 模拟 Unity ScriptableObject 资产反序列化 (所有未填字符串字段均为 "" 而非 null)
            buff = JsonUtility.FromJson<BuffData>(JsonUtility.ToJson(new BuffData { id = "dev_rage", duration = "5", damageRate = "1.5", maxStack = 1 }))
        });
        return scrolls;
    }

    private static CharacterManifest Manifest(int id, string name, string crit, string critMult, string actions, string skills, string spawns, string buffs)
    {
        var m = ScriptableObject.CreateInstance<CharacterManifest>();
        m.name = "Character";
        m.id = id;
        m.displayName = name;
        m.critRate = crit;
        m.critMultiplier = critMult;
        m.actions = Text(name + "/actions", actions);
        m.skills = Text(name + "/skills", skills);
        m.spawns = Text(name + "/spawns", spawns);
        m.buffs = Text(name + "/buffs", buffs);
        // animKey → (帧数, 攻击盒起止帧, 攻击盒前沿像素)；攻击盒只在攻击帧上，受击盒每帧都有
        m.animations.Add(Clip("Idle", 8));
        m.animations.Add(Clip("Run", 8));
        m.animations.Add(Clip("Attack1", 10, 3, 4, id == Ranged ? 110 : 60));
        m.animations.Add(Clip("Attack2", 12, 4, 5, id == Ranged ? 110 : 60));
        m.animations.Add(Clip("Attack3", 14, 5, 7, id == Ranged ? 110 : 70));
        m.animations.Add(Clip("Skill1", 18, 5, 11, 80));
        m.animations.Add(Clip("Skill2", 16));
        m.animations.Add(Clip("WaveFly", 12, 0, 11, 40));
        m.animations.Add(Clip("Ultimate", 24, 8, 14, 120));
        m.animations.Add(Clip("Secret", 12));
        m.animations.Add(Clip("Substitution", 10));
        m.animations.Add(Clip("Hurt_1", 3));
        m.animations.Add(Clip("Hurt_2", 3));
        m.animations.Add(Clip("Hurt_float", 6));
        m.animations.Add(Clip("Hurt_fall", 3));
        m.animations.Add(Clip("Hurt_land", 20));
        m.animations.Add(Clip("Land", 6));
        return m;
    }

    private static TextAsset Text(string name, string text)
    {
        if (text == null) return null;
        return new TextAsset(text) { name = name };
    }

    /// <summary>一段动画：每帧一个切片 (帧库各自独立)，hitFrom..hitTo 帧带攻击盒 (前沿 reach 像素)，锚点 "hand" 在身前</summary>
    public static AnimationFrameData Clip(string key, int frames, int hitFrom = -1, int hitTo = -1, int reach = 60)
    {
        var lib = ScriptableObject.CreateInstance<CharacterSpriteLibrary>();
        lib.name = key + "_lib";
        var clip = ScriptableObject.CreateInstance<AnimationFrameData>();
        clip.name = key;
        clip.AnimName = key;
        clip.Library = lib;
        for (int i = 0; i < frames; i++)
        {
            var fd = new SpriteFrameData { Name = key + "_" + i };
            fd.HurtBoxes.Add(new LogicBox(new Vector2Int(0, 80), new Vector2Int(60, 160), 20, ""));
            if (i >= hitFrom && i <= hitTo) fd.HitBoxes.Add(new LogicBox(new Vector2Int(reach / 2, 80), new Vector2Int(reach, 120), 40, ""));
            fd.EffectAnchors.Add(new EffectAnchorInfo { Name = "hand", Position = new Vector2Int(40, 90 + i) });
            lib.AllFrames.Add(fd);
            clip.Steps.Add(new AnimationFrameData.AnimStep { FrameIndex = i, Duration = 1 });
        }
        return clip;
    }

    private const string CancelAll = "[\"move\", \"attack1\", \"skill1\", \"skill2\", \"ultimate\", \"secret\"]";

    private static string Actions(int reach, int spawnCount, string attack1Damage)
    {
        string spawnEvents = "{ \"frame\": 4, \"type\": \"Spawn\", \"spawnId\": \"dev_wave\", \"anchor\": \"hand\", \"offset\": { \"x\": 20, \"y\": 0 } }";
        if (spawnCount > 1) spawnEvents += ", { \"frame\": 9, \"type\": \"Spawn\", \"spawnId\": \"dev_wave\", \"anchor\": \"hand\", \"offset\": { \"x\": 20, \"y\": -20 } }";
        return @"{ ""data"": [
  { ""id"": ""idle"", ""animKey"": ""Idle"", ""catalog"": ""Base"", ""keepPlayingAnim"": true, ""autoNextActionId"": ""idle"",
    ""beCancelledTag"": [ { ""frameRange"": { ""x"": 0, ""y"": 999 }, ""cancelTag"": " + CancelAll + @", ""priority"": 0 } ],
    ""inputAcceptance"": [ { ""range"": { ""x"": 0, ""y"": 999 }, ""rateX"": ""0"", ""rateY"": ""0"", ""turn"": true } ] },
  { ""id"": ""move"", ""animKey"": ""Run"", ""catalog"": ""Base"", ""keepPlayingAnim"": true, ""autoTerminate"": true, ""autoNextActionId"": ""idle"",
    ""cancelTag"": [ { ""tag"": ""move"", ""startFormFrame"": 0, ""priority"": 0 } ],
    ""beCancelledTag"": [ { ""frameRange"": { ""x"": 0, ""y"": 999 }, ""cancelTag"": " + CancelAll + @", ""priority"": 0 } ],
    ""commands"": [ { ""hold"": [""Move""] } ],
    ""inputAcceptance"": [ { ""range"": { ""x"": 0, ""y"": 999 }, ""rateX"": ""1"", ""rateY"": ""1"", ""turn"": true } ] },
  { ""id"": ""attack1"", ""animKey"": ""Attack1"", ""catalog"": ""Attack"", ""priority"": 10, ""autoNextActionId"": ""idle"",
    ""cancelTag"": [ { ""tag"": ""attack1"", ""startFormFrame"": 0, ""priority"": 10 } ],
    ""beCancelledTag"": [ { ""frameRange"": { ""x"": 6, ""y"": 9 }, ""cancelTag"": [""attack2"", ""skill1"", ""skill2"", ""ultimate""], ""priority"": 5 } ],
    ""commands"": [ { ""press"": [""Attack""], ""validInSec"": ""0.2"" } ],
    ""inputAcceptance"": [ { ""range"": { ""x"": 0, ""y"": 1 }, ""rateX"": ""0"", ""rateY"": ""0"", ""turn"": true } ],
    ""attackPhase"": [ { ""frameRanges"": [ { ""x"": 3, ""y"": 4 } ], ""tag"": [], ""attackPhase"": 0, ""priority"": 10 } ],
    ""attacks"": [ { ""phase"": 0, ""attack"": """ + attack1Damage + @""", ""hitStun"": ""0.35"", ""push"": { ""x"": ""0.25"", ""y"": ""0"", ""inSec"": ""0.1"" }, ""canHitSameTarget"": 1 } ] },
  { ""id"": ""attack2"", ""animKey"": ""Attack2"", ""catalog"": ""Attack"", ""priority"": 10, ""autoNextActionId"": ""idle"",
    ""cancelTag"": [ { ""tag"": ""attack2"", ""startFormFrame"": 0, ""priority"": 10 } ],
    ""beCancelledTag"": [ { ""frameRange"": { ""x"": 7, ""y"": 11 }, ""cancelTag"": [""attack3"", ""skill1"", ""skill2"", ""ultimate""], ""priority"": 5 } ],
    ""commands"": [ { ""press"": [""Attack""], ""validInSec"": ""0.2"" } ],
    ""rootMotion"": [ { ""frameRange"": { ""x"": 1, ""y"": 4 }, ""moveX"": ""0.3"", ""tweenMethod"": ""Slowly"" } ],
    ""attackPhase"": [ { ""frameRanges"": [ { ""x"": 4, ""y"": 5 } ], ""tag"": [], ""attackPhase"": 0, ""priority"": 10 } ],
    ""attacks"": [ { ""phase"": 0, ""attack"": ""55"", ""hitStun"": ""0.4"", ""push"": { ""x"": ""0.3"", ""y"": ""0"", ""inSec"": ""0.12"", ""tweenMethod"": ""Slowly"" }, ""canHitSameTarget"": 1 } ] },
  { ""id"": ""attack3"", ""animKey"": ""Attack3"", ""catalog"": ""Attack"", ""priority"": 10, ""autoNextActionId"": ""idle"",
    ""cancelTag"": [ { ""tag"": ""attack3"", ""startFormFrame"": 0, ""priority"": 10 } ],
    ""beCancelledTag"": [ { ""frameRange"": { ""x"": 10, ""y"": 13 }, ""cancelTag"": [""skill1"", ""skill2"", ""ultimate""], ""priority"": 5 } ],
    ""commands"": [ { ""press"": [""Attack""], ""validInSec"": ""0.2"" } ],
    ""attackPhase"": [ { ""frameRanges"": [ { ""x"": 5, ""y"": 7 } ], ""tag"": [], ""attackPhase"": 0, ""priority"": 10 } ],
    ""attacks"": [ { ""phase"": 0, ""attack"": ""70"", ""launch"": { ""z"": ""8"", ""x"": ""2"" }, ""canHitLying"": true, ""canHitSameTarget"": 1, ""hurtAction"": ""float"" } ] },
  { ""id"": ""skill1"", ""animKey"": ""Skill1"", ""catalog"": ""Skill"", ""priority"": 20, ""autoNextActionId"": ""idle"",
    ""cancelTag"": [ { ""tag"": ""skill1"", ""startFormFrame"": 0, ""priority"": 20 } ],
    ""commands"": [ { ""press"": [""Skill1""], ""validInSec"": ""0.2"" } ],
    ""scripts"": [ { ""frame"": 0, ""op"": ""addBuff"", ""buff"": ""dev_focus"" } ],
    ""attackPhase"": [ { ""frameRanges"": [ { ""x"": 5, ""y"": 11 } ], ""tag"": [], ""attackPhase"": 0, ""priority"": 10 } ],
    ""attacks"": [ { ""phase"": 0, ""attack"": ""30"", ""hitStun"": ""0.3"", ""canHitSameTarget"": 3, ""hitSameTargetDelay"": ""0.1"" } ] },
  { ""id"": ""skill2"", ""animKey"": ""Skill2"", ""catalog"": ""Skill"", ""priority"": 20, ""autoNextActionId"": ""idle"",
    ""cancelTag"": [ { ""tag"": ""skill2"", ""startFormFrame"": 0, ""priority"": 20 } ],
    ""commands"": [ { ""press"": [""Skill2""], ""validInSec"": ""0.2"" } ],
    ""events"": [ " + spawnEvents + @" ] },
  { ""id"": ""dev_wave_fly"", ""animKey"": ""WaveFly"", ""catalog"": ""Spawn"", ""autoNextActionId"": """",
    ""rootMotion"": [ { ""frameRange"": { ""x"": 0, ""y"": 11 }, ""moveX"": ""3"", ""tweenMethod"": ""Linear"" } ],
    ""attackPhase"": [ { ""frameRanges"": [ { ""x"": 0, ""y"": 11 } ], ""tag"": [], ""attackPhase"": 0, ""priority"": 10 } ],
    ""attacks"": [ { ""phase"": 0, ""attack"": ""40"", ""launch"": { ""z"": ""6"", ""x"": ""3"" }, ""canHitSameTarget"": 1, ""hurtAction"": ""float"" } ] },
  { ""id"": ""ultimate"", ""animKey"": ""Ultimate"", ""catalog"": ""Skill"", ""priority"": 30, ""autoNextActionId"": ""idle"",
    ""cancelTag"": [ { ""tag"": ""ultimate"", ""startFormFrame"": 0, ""priority"": 30 } ],
    ""commands"": [ { ""press"": [""Ultimate""], ""validInSec"": ""0.2"" } ],
    ""armorPhase"": [ { ""range"": { ""x"": 0, ""y"": 14 }, ""level"": ""Super"" } ],
    ""attackPhase"": [ { ""frameRanges"": [ { ""x"": 8, ""y"": 14 } ], ""tag"": [], ""attackPhase"": 0, ""priority"": 10 } ],
    ""attacks"": [ { ""phase"": 0, ""attack"": ""150"", ""launch"": { ""z"": ""10"", ""x"": ""3"" }, ""armorBreak"": ""Super"", ""canHitSameTarget"": 1, ""hurtAction"": ""float"" } ] },
  { ""id"": ""secret"", ""animKey"": ""Secret"", ""catalog"": ""Skill"", ""priority"": 20, ""autoNextActionId"": ""idle"",
    ""cancelTag"": [ { ""tag"": ""secret"", ""startFormFrame"": 0, ""priority"": 20 } ],
    ""commands"": [ { ""press"": [""Secret""], ""validInSec"": ""0.2"" } ] },
  { ""id"": ""substitution"", ""animKey"": ""Substitution"", ""catalog"": ""Skill"", ""priority"": 40, ""autoNextActionId"": ""idle"", ""breakHurt"": true,
    ""cancelTag"": [ { ""tag"": ""substitution"", ""startFormFrame"": 0, ""priority"": 40 } ],
    ""commands"": [ { ""press"": [""Substitution""], ""validInSec"": ""0.2"" } ] },
  { ""id"": ""hurt"", ""animKey"": ""Hurt_1"", ""catalog"": ""Hurt"" },
  { ""id"": ""grabbed"", ""animKey"": ""Hurt_2"", ""catalog"": ""Hurt"" },
  { ""id"": ""float"", ""animKey"": ""Hurt_float"", ""catalog"": ""Hurt"", ""airHitStep"": 1 },
  { ""id"": ""fall"", ""animKey"": ""Hurt_fall"", ""catalog"": ""Hurt"" },
  { ""id"": ""lie"", ""animKey"": ""Hurt_land"", ""catalog"": ""Hurt"" },
  { ""id"": ""standup"", ""animKey"": ""Land"", ""catalog"": ""Hurt"" }
] }";
    }

    private const string HeavyActions = @"{ ""data"": [
  { ""id"": ""attack1"", ""animKey"": ""Attack1"", ""catalog"": ""Attack"", ""priority"": 10, ""autoNextActionId"": ""idle"",
    ""cancelTag"": [ { ""tag"": ""attack1"", ""startFormFrame"": 0, ""priority"": 10 } ],
    ""beCancelledTag"": [ { ""frameRange"": { ""x"": 8, ""y"": 11 }, ""cancelTag"": [""attack2"", ""skill1"", ""skill2"", ""ultimate""], ""priority"": 5 } ],
    ""commands"": [ { ""press"": [""Attack""], ""validInSec"": ""0.2"" } ],
    ""armorPhase"": [ { ""range"": { ""x"": 0, ""y"": 6 }, ""level"": ""Skill"" } ],
    ""attackPhase"": [ { ""frameRanges"": [ { ""x"": 3, ""y"": 6 } ], ""tag"": [], ""attackPhase"": 0, ""priority"": 10 } ],
    ""attacks"": [ { ""phase"": 0, ""attack"": ""80"", ""hitStun"": ""0.45"", ""push"": { ""x"": ""0.4"", ""y"": ""0"", ""inSec"": ""0.12"" }, ""canHitSameTarget"": 1 } ] }
] }";

    private const string Skills = @"{ ""chakraMax"": 4, ""chakraStart"": 1, ""data"": [
  { ""id"": ""skill1"", ""button"": ""Skill1"", ""cooldown"": ""4"", ""actionId"": ""skill1"" },
  { ""id"": ""skill2"", ""button"": ""Skill2"", ""cooldown"": ""6"", ""actionId"": ""skill2"" },
  { ""id"": ""ultimate"", ""button"": ""Ultimate"", ""cooldown"": ""10"", ""chakraCost"": 2, ""actionId"": ""ultimate"" },
  { ""id"": ""secret"", ""button"": ""Secret"", ""cooldown"": ""20"", ""actionId"": ""secret"" },
  { ""id"": ""substitution"", ""button"": ""Substitution"", ""cooldown"": ""8"", ""requireHurt"": true, ""actionId"": ""substitution"" }
] }";

    private const string Spawns = @"{ ""data"": [
  { ""id"": ""dev_wave"", ""type"": ""Simple"", ""initialActionId"": ""dev_wave_fly"", ""lifeTime"": ""0.6"", ""prewarm"": 2 }
] }";

    private const string Buffs = @"{ ""data"": [
  { ""id"": ""dev_focus"", ""duration"": ""3"", ""critRate"": ""0.5"", ""maxStack"": 1 }
] }";

    /// <summary>出战阵容 (按出战顺序)</summary>
    public static PlayerLoadout[] Lineup(params int[] ids)
    {
        var result = new PlayerLoadout[ids.Length];
        for (int i = 0; i < ids.Length; i++) result[i] = new PlayerLoadout { characterId = ids[i], secret = i == 0 ? Scroll : string.Empty };
        return result;
    }

    /// <summary>全部动画的 animKey (测试检查用)</summary>
    public static IEnumerable<string> AnimKeys(CharacterManifest m)
    {
        foreach (AnimationFrameData clip in m.animations) if (clip != null) yield return clip.name;
    }
}
