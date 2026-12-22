using System;
using System.IO;
using System.Text;
using KiHan.Config;
using KiHan.Logic.Data;
using KiHan.Network.Battle;
using UnityEditor;
using UnityEngine;

namespace KiHan.Editor
{
    /// <summary>
    /// 逻辑数据包导出 (服务器校验器 / 无头客户端加载，见 LogicDataPack)
    /// - 菜单 KiHan/服务器/导出逻辑数据包：写出 ServerData/logic_data.json (工程根目录，另按哈希留档一份)，交给服务端
    /// - 命令行：Unity -batchmode -quit -projectPath 工程 -executeMethod KiHan.Editor.LogicDataExporter.ExportBatch [-logicDataOut 目录]
    /// - 构建 AB 包时 (BundleBuilder.Build) 自动更新包内的 data_hash 资源 (Res/Config/LogicDataHash.txt)，保证随包下发的哈希与包内数据一致；
    ///   客户端进房时上报它，服务器加载的数据包哈希不同则拒绝进房 (-3005)
    /// </summary>
    public static class LogicDataExporter
    {
        public const string HashAssetPath = "Assets/AssetPackages/Res/" + LogicDataHash.ResourcePath + ".txt";
        public const string CharacterRegistryPath = "Assets/AssetPackages/Res/" + CharacterRegistry.ResourcePath + ".asset";
        public const string SecretScrollRegistryPath = "Assets/AssetPackages/Res/" + SecretScrollRegistry.ResourcePath + ".asset";
        public const string DefaultOutputDir = "ServerData";
        public const string PackFileName = "logic_data.json";

        [MenuItem("KiHan/服务器/导出逻辑数据包")]
        private static void ExportMenu()
        {
            string path = Export(DefaultOutputDir, out string hash, out int problems);
            EditorUtility.RevealInFinder(path);
            EditorUtility.DisplayDialog("导出逻辑数据包",
                $"已导出 {path}\ndata_hash = {hash}\n重新加载自检: {(problems == 0 ? "通过" : $"{problems} 项问题，见 Console")}\n\n把该文件交给服务端 (服务器与无头客户端加载同一份)", "确定");
        }

        /// <summary>
        /// 导出数据包并更新包内哈希资源；导出后立即重新加载一次 (Unity 真实 JsonUtility) 自检，返回问题数
        /// </summary>
        public static string Export(string outputDir, out string hash, out int problems)
        {
            LoadRegistries(out CharacterRegistry characters, out SecretScrollRegistry scrolls);
            LogicDataPack pack = LogicDataPackBuilder.Build(characters, scrolls, LogicDataSource.Unity);
            byte[] bytes = LogicDataPackBuilder.ToBytes(pack);
            hash = BattleIdentity.FormatHash(Fnv1a64.Hash(bytes, 0, bytes.Length));

            Directory.CreateDirectory(outputDir);
            string path = Path.GetFullPath(Path.Combine(outputDir, PackFileName));
            File.WriteAllBytes(path, bytes);
            File.WriteAllBytes(Path.Combine(outputDir, $"logic_data_{hash}.json"), bytes);
            WriteHashAsset(hash);

            LogicDataSet reloaded = LogicDataSet.Load(bytes);
            foreach (string problem in reloaded.Problems) Debug.LogError($"[LogicDataExporter] 自检: {problem}");
            problems = reloaded.Problems.Count;
            Debug.Log($"[LogicDataExporter] 已导出 {path} ({bytes.Length} 字节，角色 {pack.characters.Count}，动画 {pack.clips.Count}，秘卷 {pack.scrolls.Count})，data_hash = {hash}");
            return path;
        }

        /// <summary>
        /// 只更新包内哈希资源 (构建 AB 包前调用)；返回当前数据的 data_hash
        /// </summary>
        public static string UpdateHashAsset()
        {
            LoadRegistries(out CharacterRegistry characters, out SecretScrollRegistry scrolls);
            string hash = LogicDataPackBuilder.ComputeDataHash(characters, scrolls, LogicDataSource.Unity);
            WriteHashAsset(hash);
            return hash;
        }

        private static void LoadRegistries(out CharacterRegistry characters, out SecretScrollRegistry scrolls)
        {
            characters = AssetDatabase.LoadAssetAtPath<CharacterRegistry>(CharacterRegistryPath);
            if (characters == null) throw new FileNotFoundException($"[LogicDataExporter] 找不到角色注册表: {CharacterRegistryPath}");
            scrolls = AssetDatabase.LoadAssetAtPath<SecretScrollRegistry>(SecretScrollRegistryPath);
        }

        /// <summary>
        /// 命令行导出：-logicDataOut 指定输出目录 (默认 ServerData)；有自检问题时以非零退出码结束
        /// </summary>
        public static void ExportBatch()
        {
            string[] args = Environment.GetCommandLineArgs();
            string dir = DefaultOutputDir;
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] == "-logicDataOut") dir = args[i + 1];
            }
            Export(dir, out _, out int problems);
            if (problems > 0) EditorApplication.Exit(1);
        }

        private static void WriteHashAsset(string hash)
        {
            string current = File.Exists(HashAssetPath) ? File.ReadAllText(HashAssetPath).Trim() : null;
            if (current == hash) return;
            Directory.CreateDirectory(Path.GetDirectoryName(HashAssetPath));
            File.WriteAllText(HashAssetPath, hash, new UTF8Encoding(false));
            AssetDatabase.ImportAsset(HashAssetPath);
        }
    }
}
