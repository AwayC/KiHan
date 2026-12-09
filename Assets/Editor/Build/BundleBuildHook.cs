using System.IO;
using KiHan.Asset;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace KiHan.Editor
{
    /// <summary>
    /// 首包与打包：播放器启动时从首包 (StreamingAssets/bundles) 读取资源与 Lua，漏写首包会提示"缺少首包资源"
    /// - Build Settings 的 Build / Build And Run：先构建该平台的 AB 包并写入首包，再按默认流程打包 (打包开始后不能再构建 AB，只能在这里做)；
    ///   同时把 AB 总清单传给打包 (assetBundleManifestPath)，引擎代码裁剪保留只在 AB 里用到的引擎类型
    /// - 任何方式打包 (含脚本调用 BuildPipeline.BuildPlayer)：打包前检查首包存在，没有则中止并提示先写入首包；
    ///   脚本打包需自行设置 assetBundleManifestPath = BundleBuilder.StagingManifestPath(target)，否则 AB 专用的引擎类型 (如 SkinnedMeshRenderer) 会被裁掉
    /// </summary>
    [InitializeOnLoad]
    public sealed class BundleBuildHook : IPreprocessBuildWithReport
    {
        static BundleBuildHook()
        {
            BuildPlayerWindow.RegisterBuildPlayerHandler(BuildWithBundles);
        }

        private static void BuildWithBundles(BuildPlayerOptions options)
        {
            Debug.Log("[BundleBuildHook] " + BundleBuilder.Build(options.target));
            Debug.Log("[BundleBuildHook] " + BundleBuilder.InstallTo(options.target, BundleBuilder.StreamingBuiltinDir));
            options.assetBundleManifestPath = BundleBuilder.StagingManifestPath(options.target);
            BuildPlayerWindow.DefaultBuildMethods.BuildPlayer(options);
        }

        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            if (File.Exists($"{BundleBuilder.StreamingBuiltinDir}/{BundlePaths.ManifestFile}")) return;
            throw new BuildFailedException("[BundleBuildHook] 缺少首包 (Assets/StreamingAssets/bundles)：先执行 KiHan/资源/构建 AB 包 与 写入首包，或从 Build Settings 打包 (会自动写入)");
        }
    }
}
