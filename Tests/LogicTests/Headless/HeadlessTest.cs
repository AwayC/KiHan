using System;
using System.Collections.Generic;
using KiHan.Logic;
using KiHan.Math;
using TrueSync;
using UnityEngine;

/// <summary>
/// Unity 替身语义 (无头客户端 / 服务器校验器依赖)：组件生命周期 (AddComponent / SetActive 触发 Awake)、JsonUtility 的 Unity 序列化规则
/// </summary>
static class Program
{
    static int _fail;

    static void Check(bool ok, string msg)
    {
        Console.WriteLine($"  [{(ok ? "OK" : "FAIL")}] {msg}");
        if (!ok) _fail++;
    }

    // 仓库根目录 (按本源文件位置推算，与运行目录无关)
    static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string file = "") =>
        System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file), "../../.."));

    class Probe : MonoBehaviour
    {
        public static readonly List<string> Calls = new List<string>();
        public string Tag;
        private void Awake() => Calls.Add("Awake:" + Tag);
        private void OnEnable() => Calls.Add("OnEnable:" + Tag);
    }

    class ProbeA : Probe { public ProbeA() { Tag = "A"; } }
    class ProbeB : Probe { public ProbeB() { Tag = "B"; } }

    enum Mode { Zero, One, Two }

    [Serializable] class Inner { public int a = 7; public string s; public int[] arr; }
    class NotSerializable { public int x = 1; }
    [Serializable] struct Point { public int x; public int y; }

    [Serializable]
    class Base { public int baseField = 1; }

    [Serializable]
    class Sample : Base
    {
        public string str;
        public string withInit = "init";
        public int num = 5;
        public float f;
        public bool flag;
        public Mode mode;
        public Inner inner;
        public Inner[] inners;
        public List<string> names;
        public Point point;
        public Point[] points;
        public NotSerializable notSerializable;
        public Vector2Int v2i;
        [SerializeField] private int _hidden = 3;
        private int _plainPrivate = 4;
        public readonly int readOnly = 9;
        [NonSerialized] public int skipped = 11;
        public static int StaticField = 12;
        public Dictionary<string, int> dict;
        public int Hidden => _hidden;
        public int PlainPrivate => _plainPrivate;
    }

    static int Main()
    {
        Console.WriteLine("== 1. 组件生命周期：失活时添加的组件在激活时按添加顺序 Awake，每个组件只 Awake 一次 ==");
        {
            Probe.Calls.Clear();
            var go = new GameObject("probe");
            Check(go.activeSelf, $"新建 GameObject 默认激活 (activeSelf={go.activeSelf})");
            go.SetActive(false);
            var a = go.AddComponent<ProbeA>();
            var b = go.AddComponent<ProbeB>();
            Check(Probe.Calls.Count == 0, $"失活时添加不调用 Awake (调用 {Probe.Calls.Count} 次)");
            go.SetActive(true);
            Check(string.Join(",", Probe.Calls) == "Awake:A,OnEnable:A,Awake:B,OnEnable:B", $"激活时依次 Awake/OnEnable: {string.Join(",", Probe.Calls)}");
            go.SetActive(false);
            go.SetActive(true);
            Check(Probe.Calls.FindAll(c => c.StartsWith("Awake")).Count == 2, $"再次激活不重复 Awake (Awake 共 {Probe.Calls.FindAll(c => c.StartsWith("Awake")).Count} 次，预期 2)");
            Check(a.gameObject == go && b.transform == go.transform && go.GetComponent<ProbeB>() == b, "组件的 gameObject / transform 与 GetComponent 指向所属 GameObject");
            Probe.Calls.Clear();
            go.AddComponent<ProbeA>();
            Check(Probe.Calls.Count == 2 && Probe.Calls[0] == "Awake:A", $"已激活时 AddComponent 立即 Awake ({string.Join(",", Probe.Calls)})");
            Check(ScriptableObject.CreateInstance<ScriptableObject>() != null, "ScriptableObject.CreateInstance 返回实例");
        }

        Console.WriteLine("== 2. CharacterFactory 的装配方式：失活组装 → 激活时 CharacterObj.Awake 同步输入组件到动作控制器 ==");
        {
            var go = new GameObject("Character_1");
            go.SetActive(false);
            var anim = go.AddComponent<FrameAnimator>();
            var action = go.AddComponent<ActionController>();
            action.anim = anim;
            var character = go.AddComponent<CharacterObj>();
            character.action = action;
            var input = go.AddComponent<InputToCommand>();
            // 绕开 input 属性 setter，只验证 Awake 的同步 (Unity 中由序列化字段 + Awake 完成)
            typeof(CharacterObj).GetField("_input", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(character, input);
            Check(action.command == null, "激活前动作控制器还没有拿到输入组件");
            go.SetActive(true);
            Check(action.command == input && action.Owner == character, $"激活后 Awake 同步: command={(action.command == input)} owner={(action.Owner == character)}");
        }

        Console.WriteLine("== 3. JsonUtility：字段选择、缺省值与 null 规范化 ==");
        {
            const string json = "{\"baseField\":2,\"num\":8,\"f\":1.5,\"flag\":true,\"mode\":2,\"withInit\":123," +
                                "\"inners\":[{\"a\":1},null,{\"s\":\"x\"}],\"points\":[{\"x\":1,\"y\":2}],\"point\":{\"y\":5}," +
                                "\"notSerializable\":{\"x\":5},\"v2i\":{\"x\":3,\"y\":4},\"_hidden\":30,\"_plainPrivate\":40,\"readOnly\":90," +
                                "\"skipped\":110,\"StaticField\":120,\"dict\":{\"a\":1},\"unknown\":[1,2,{\"z\":null}]}";
            var s = JsonUtility.FromJson<Sample>(json);
            Check(s.baseField == 2 && s.num == 8 && s.f == 1.5f && s.flag && s.mode == Mode.Two, $"基类字段与基元/枚举 (base={s.baseField} num={s.num} f={s.f} flag={s.flag} mode={s.mode})");
            Check(s.str == null, $"缺失的 string 保持 null (str={(s.str == null ? "null" : "\"" + s.str + "\"")})");
            Check(s.withInit == "init", $"类型不符 (数字写进 string) 时保持初始值 (withInit={s.withInit})");
            Check(s.inner != null && s.inner.a == 7 && s.inner.s == null && s.inner.arr == null,
                $"缺失的 [Serializable] class 实例化为默认对象，其内部 string/数组保持 null (inner.a={s.inner?.a}，预期 7)");
            Check(s.inners.Length == 3 && s.inners[0].a == 1 && s.inners[1] != null && s.inners[1].a == 7 && s.inners[2].s == "x" && s.inners[2].a == 7,
                $"class 数组：null 元素为默认对象 (长度 {s.inners.Length}，[1].a={s.inners[1]?.a})");
            Check(s.names != null && s.names.Count == 0, "缺失的 List 为空 List");
            var explicitNull = JsonUtility.FromJson<Sample>("{\"str\":null,\"names\":null}");
            Check(explicitNull.str == "" && explicitNull.names != null && explicitNull.names.Count == 0 && explicitNull.inners == null,
                "显式 null：string 变 \"\"，List 变空，缺失数组保持 null");
            Check(s.point.x == 0 && s.point.y == 5 && s.points.Length == 1 && s.points[0].y == 2, $"[Serializable] struct 与 struct 数组 (point=({s.point.x},{s.point.y}))");
            Check(s.notSerializable == null, "没有 [Serializable] 的 class 字段不参与序列化 (保持 null)");
            Check(s.v2i.x == 3 && s.v2i.y == 4, $"Unity 内置结构 Vector2Int ({s.v2i.x},{s.v2i.y})");
            Check(s.Hidden == 30 && s.PlainPrivate == 4, $"[SerializeField] 私有字段读取，普通私有字段忽略 (hidden={s.Hidden} private={s.PlainPrivate})");
            Check(s.readOnly == 9 && s.skipped == 11 && Sample.StaticField == 12 && s.dict == null, "readonly / [NonSerialized] / static / Dictionary 字段不参与");

            string round = JsonUtility.ToJson(s);
            string again = JsonUtility.ToJson(JsonUtility.FromJson<Sample>(round));
            Check(round == again, "ToJson → FromJson → ToJson 稳定");
            Check(round.StartsWith("{\"baseField\":2,\"str\":\"\",\"withInit\":\"init\",\"num\":8"), $"输出按基类在前、声明顺序: {round.Substring(0, Math.Min(60, round.Length))}");
            Check(round.Contains("\"inner\":{\"a\":7,\"s\":\"\",\"arr\":[]}") && round.Contains("\"names\":[]") && !round.Contains("notSerializable") && round.Contains("\"_hidden\":30"),
                "null 字段输出为 \"\" / [] / 默认对象，不可序列化字段不输出");

            bool threw(string text)
            {
                try { JsonUtility.FromJson<Sample>(text); return false; }
                catch (ArgumentException) { return true; }
            }
            Check(threw("{\"num\":1,}") && threw("// c\n{\"num\":1}") && threw("{\"num\":1} x") && threw("[1]"), "尾逗号 / 注释 / 尾随内容 / 顶层非对象抛出 ArgumentException");
            Check(JsonUtility.FromJson<Sample>("") == null, "空字符串返回 null");
        }

        Console.WriteLine("== 4. 用 JsonUtility 加载 action_template.json (与游戏中 CharacterFactory 相同的解析路径) ==");
        {
            string text = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "action_template.json"));
            var container = JsonUtility.FromJson<ActionDataContainer>(text);
            var acts = new List<ActionInfo>();
            foreach (ActionData d in container.data) acts.Add(d.ToRuntime());
            Check(acts.Count == 8 && HurtActionIds.FindMissing(acts).Count == 0, $"加载 {acts.Count} 个动作 (预期 8)，通用受击动作齐全");
            ActionData idle = Array.Find(container.data, d => d.id == "idle");
            Check(idle != null && idle.onLand != null && idle.onLand.changeType == 0 && idle.onLand.param == null,
                "未配置的 onLand (class) 实例化为默认对象 changeType=0 (Keep)，缺失 string 保持 null，与 Unity 2022.3 JsonUtility 一致");
            var ac = new ActionController { anim = new FrameAnimator() };
            int errors = Debug.ErrorCount;
            foreach (ActionInfo act in acts) ac.anim.RegisterAnim(act.animKey, Anim(6));
            ac.SetAllActions(acts, "idle");
            Check(Debug.ErrorCount == errors, $"SetAllActions 无报错 ({Debug.LastError})");
        }

        Console.WriteLine("== 5. CharacterFactory：角色包清单 (代码构造) → BuildTemplate → 装配实例，Awake 后组件引用完整 ==");
        {
            string text = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "action_template.json"));
            var manifest = ScriptableObject.CreateInstance<KiHan.Config.CharacterManifest>();
            manifest.id = 99901;
            manifest.actions = new TextAsset(text);
            var keys = new HashSet<string>();
            foreach (ActionData d in JsonUtility.FromJson<ActionDataContainer>(text).data) keys.Add(d.animKey);
            foreach (string key in keys)
            {
                AnimationFrameData clip = Anim(6);
                clip.name = key;
                manifest.animations.Add(clip);
            }
            manifest.animations.Add(null); // 清单中的空引用被忽略 (FindAll(clip != null))
            CharacterTemplate template = CharacterFactory.BuildTemplate(manifest);
            Check(template.Actions.Count == 8 && template.Anims.Length == keys.Count && template.Skills.Length == 0,
                $"模板: 动作 {template.Actions.Count} (预期 8)，动画 {template.Anims.Length} (预期 {keys.Count})，技能 {template.Skills.Length}");
            Check(template.CritRate == FP.Parse("0.15") && template.CritMultiplier == FP.Parse("1.5"),
                $"暴击参数取清单字段初始值 (rate={template.CritRate.AsFloat()} mult={template.CritMultiplier.AsFloat()})");
            var info = new SpawnInfo { id = "clone", type = SpawnType.Actor, initialActionId = "idle" };
            CharacterObj entity = CharacterFactory.CreateSpawn(template, info);
            Check(entity.input != null && entity.action.command == entity.input && entity.action.Owner == entity && entity.Brain != null,
                "Actor 生成物带输入组件与大脑，动作控制器拿到输入组件与主人");
            Check(entity.action.CurrentAction.id == "idle" && entity.CharacterId == 99901 && entity.gameObject.activeSelf,
                $"装配后处于默认动作 {entity.action.CurrentAction.id}，CharacterId={entity.CharacterId}");
        }

        Console.WriteLine("== 6. 注入注册表 (DevRoster)：按角色 ID 装配、秘卷替换秘卷技能 CD、基础包继承，人机对打能命中 ==");
        {
            int errors = Debug.ErrorCount;
            DevRoster.Install();
            bool known = Array.TrueForAll(DevRoster.Ids, CharacterFactory.IsKnown);
            Check(known && !CharacterFactory.IsKnown(12345), "开发角色全部可用，未注册的 ID 不可用");
            CharacterTemplate melee = CharacterFactory.GetTemplate(DevRoster.Melee);
            CharacterTemplate heavy = CharacterFactory.GetTemplate(DevRoster.Heavy);
            Check(melee.Actions.Count == 17 && melee.Skills.Length == 5 && melee.Spawns.Count == 1 && melee.Buffs.Count == 1 && melee.ChakraStart == 1,
                $"近战模板: 动作 {melee.Actions.Count}/17 技能 {melee.Skills.Length}/5 生成物 {melee.Spawns.Count}/1 Buff {melee.Buffs.Count}/1 初始查克拉 {melee.ChakraStart}/1");
            ActionInfo heavyAtk = heavy.Actions.Find(a => a.id == "attack1");
            bool sameSkills = heavy.Skills.Length == melee.Skills.Length && Array.TrueForAll(heavy.Skills, s => Array.Exists(melee.Skills, m => m.id == s.id && m.cooldownTicks == s.cooldownTicks));
            Check(heavy.Actions.Count == 17 && sameSkills && heavy.ChakraStart == melee.ChakraStart && heavy.Spawns.Count == 1 && heavyAtk.attacks[0].attack == FP.Parse("80"),
                $"重型继承基础包 (动作 {heavy.Actions.Count}，技能沿用基础包={sameSkills})，普攻 1 覆盖为 {heavyAtk.attacks[0].attack.AsFloat()} (预期 80)");
            Check(Debug.ErrorCount == errors, $"加载无报错 ({Debug.LastError})");

            CharacterObj p1 = CharacterFactory.Create(DevRoster.Melee, 1, 1, 1, new FPVector3(FP.Parse("-2"), FP.Zero, FP.Zero), false, DevRoster.Scroll);
            CharacterObj p2 = CharacterFactory.Create(DevRoster.Heavy, 2, 2, 2, new FPVector3(FP.Parse("2"), FP.Zero, FP.Zero), true);
            int secret = p1.Skills.IndexOfButton(CommandKey.Secret);
            Check(secret >= 0 && p1.Skills.GetSkill(secret).cooldownTicks == GameConfig.LOGIC_FPS * 15 && p1.Skills.GetSkill(secret).buff == "dev_rage",
                $"佩戴秘卷后秘卷技能 CD {p1.Skills.GetSkill(secret).cooldownTicks} 帧 (预期 LOGIC_FPS×15={GameConfig.LOGIC_FPS * 15})，Buff {p1.Skills.GetSkill(secret).buff}");
            Check(melee.Skills[secret].cooldownTicks == GameConfig.LOGIC_FPS * 20, "模板的秘卷技能不被修改 (仍为 20 秒)");

            var world = new BattleWorld(new MapLogic());
            var pool = new SpawnPool();
            world.Spawner = pool;
            pool.Prewarm(DevRoster.Melee);
            pool.Prewarm(DevRoster.Heavy);
            world.AddCharacter(p1);
            world.AddCharacter(p2);
            KiHan.Logic.AI.IBotBrain b1 = KiHan.Logic.AI.MeleeBotBrain.Create(), b2 = KiHan.Logic.AI.MeleeBotBrain.Create();
            var frame = new RoomFrame { InputFrames = new Dictionary<byte, InputFrame> { [1] = new InputFrame(), [2] = new InputFrame() } };
            int spawned = 0;
            for (uint f = 1; f <= 900; f++)
            {
                frame.FrameId = f;
                foreach (InputFrame input in frame.InputFrames.Values) { input.FrameId = f; input.JoyStickDir = JoystickDir.None; input.Buttons = ButtonMask.None; }
                b1.Think(p1, p2, f, frame.InputFrames[1]);
                b2.Think(p2, p1, f, frame.InputFrames[2]);
                world.Tick(frame);
                spawned += world.Spawned.Count;
            }
            Check(p1.Hp < p1.maxHp && p2.Hp < p2.maxHp, $"900 帧人机对打双方都掉血 (P1 {p1.Hp.AsFloat()} / P2 {p2.Hp.AsFloat()})");
            Check(spawned > 0, $"技能 2 产生过生成物 ({spawned} 个)");
            Check(Debug.ErrorCount == errors, $"对打过程无报错 ({Debug.LastError})");
        }

        Console.WriteLine(_fail == 0 ? "全部通过" : $"失败 {_fail} 项");
        return _fail == 0 ? 0 : 1;
    }

    static AnimationFrameData Anim(int frames)
    {
        var a = new AnimationFrameData();
        for (int i = 0; i < frames; i++) a.Steps.Add(new AnimationFrameData.AnimStep { FrameIndex = 0, Duration = 1 });
        return a;
    }
}
