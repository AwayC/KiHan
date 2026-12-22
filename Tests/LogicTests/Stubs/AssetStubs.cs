// 资源系统替身 (无头环境没有 AssetManager / AB 包)：注册表等常驻配置的 Load 恒返回 null。
// 无头客户端与服务器由 LogicDataPack 加载器构造配置对象并注入注册表 (CharacterRegistry.SetInstance 等)，不经过这里；
// 逻辑层若在注入前访问注册表，会得到 null 并打印与游戏中"找不到资源"相同的错误。
namespace KiHan.Asset
{
    public sealed class AssetManager
    {
        public static AssetManager Instance { get; } = new AssetManager();

        public T Load<T>(string address) where T : UnityEngine.Object => null;

        public bool TryLoad<T>(string address, out T asset) where T : UnityEngine.Object
        {
            asset = null;
            return false;
        }
    }
}
