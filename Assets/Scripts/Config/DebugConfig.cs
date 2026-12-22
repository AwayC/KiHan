using KiHan.Config;
using UnityEngine;

namespace KiHan.DebugTools
{
    [CreateAssetMenu(fileName = "LocalDebugConfig", menuName = "KiHan/Create Debug Config")]

    public class DebugConfig : ScriptableObject
    {
        static public string DefaultPath = "Config/LocalDebugConfig";
        [Header("--- 训练场快速调试 ---")]
        public bool isBattleDebug = false;

        [Tooltip("单机训练场无限血：受击照常扣血与显示伤害，生命值归零时立即回满")]
        public bool infiniteHp = false;

        [Header("--- 回放录制 ---")]
        [Tooltip("3v3 (人机 / 联机) 录制回放：阵容 + 全部确认帧 + 每帧状态哈希，退出战斗时保存到 工程根目录/Replays (编辑器) 或 persistentDataPath/Replays；命令行 -recordReplay 同样开启")]
        public bool recordReplay = false;

        [Header("--- 出战配置 (单机) ---")]
        public PlayerLoadout player1 = new PlayerLoadout();
        public PlayerLoadout player2 = new PlayerLoadout();
    }
}
