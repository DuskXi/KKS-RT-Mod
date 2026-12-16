// 例子（《插件开发》第 3 节）：把 LeatherByNormalMap 注册进材质系统的 BepInEx 插件。
//
// 编译：引用 BepInEx.dll、UnityEngine.dll 和 KKSRT.Sdk.dll（游戏的 BepInEx\plugins\KKS_RTBridge\ 里那份），
// 不要把 KKSRT.Sdk.dll 复制进自己的插件文件夹。

using BepInEx;
using KKSRT.Sdk.Materials;

namespace Example.LeatherNormal
{
    [BepInPlugin(GUID, "Example: leather by normal map", "1.0.0")]
    // 软依赖：没装桥接插件时这个插件照样加载，只是没人用它注册的东西
    [BepInDependency("kks.rtbridge", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class LeatherNormalPlugin : BaseUnityPlugin
    {
        public const string GUID = "com.example.leathernormal";

        private void Awake()
        {
            // 和桥接插件谁先加载都没关系：注册的东西存在 SDK 里，桥接插件建规则集时来取，之后注册的会触发重建
            MaterialSystem.RegisterStage(new LeatherByNormalMap());
            Logger.LogInfo("registered stage com.example.leathernormal.class (KKSRT SDK " + MaterialSystem.ApiMajor + "." + MaterialSystem.ApiMinor + ")");
        }
    }
}
