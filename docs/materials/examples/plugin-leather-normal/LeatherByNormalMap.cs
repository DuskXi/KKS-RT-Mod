// 例子（《插件开发》第 3 节）：一个代码阶段。规则只能看主贴图的名字（texture 事实）；这个阶段看法线贴图：
// 名字里有 leather 的衣服算皮革。
//
// 这个文件只依赖 KKSRT.Sdk.dll，不依赖 Unity 和 BepInEx，所以可以离线测试（《插件开发》里有测试的写法和输出）。

using System;
using KKSRT.Sdk.Materials;

namespace Example.LeatherNormal
{
    public sealed class LeatherByNormalMap : IMaterialStage
    {
        // 全局唯一，用自己的前缀。同 id 再注册一次会替换掉前一个（内置阶段也一样）
        public string Id => "com.example.leathernormal.class";

        // character-class 组是 50，character-surface 组是 150：夹在中间，改了类别，后面按类别给的光滑度就跟着变
        public int Order => 55;

        // 便宜的筛选：只看人物的衣服、饰品（不看脸和身体皮肤）
        public bool AppliesTo(MaterialFacts facts) =>
            facts.Text(MaterialFacts.Kind) == "character" && facts.Text(MaterialFacts.Part) == "other";

        public void Resolve(MaterialFacts facts, IResolveContext context)
        {
            // 规则已经认出别的类别（头发、金属、薄纱……）就不改
            if (context.TryGet(Params.Class, out ParamValue now) && now.Text != "cloth")
                return;
            // 经 context 读贴图名：缓存会记住它，贴图一换（比如 MaterialEditor 换了法线贴图）就重新解析
            string normal = context.TextureName("_NormalMap") ?? context.TextureName("_BumpMap");
            if (normal == null || normal.IndexOf("leather", StringComparison.OrdinalIgnoreCase) < 0)
                return;
            // 写在 set 层：和规则的 set 同一层，后写的赢（这个阶段在类别规则之后运行）
            context.Set(Params.Class, ParamValue.OfText("leather"), Layer.Set, "normal map '" + normal + "'");
        }
    }
}
