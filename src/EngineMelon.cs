using System.Reflection;
using System.Text;

namespace GameTranslateToolkit;

public sealed partial class EngineService
{
    // Experimental path for an existing MelonLoader installation. Never install or replace the loader itself.
    private static string? MelonLoaderAssembly(GameRecord game)
    {
        if (game.Engine != "Unity" || game.Backend is not ("Mono" or "IL2CPP")) return null;
        var runtime = game.Backend == "IL2CPP" ? "net6" : "net35";
        var path = Path.Combine(game.Directory, "MelonLoader", runtime, "MelonLoader.dll");
        return File.Exists(path) ? path : null;
    }
    private static bool HasMelonLoader(GameRecord game) => MelonLoaderAssembly(game) != null;

    private List<PayloadFile> MelonPayload(GameRecord game, string root, string bridge, string token,
        List<PayloadFile> result, Action<string, byte[], bool> add)
    {
        var loader = MelonLoaderAssembly(game) ?? throw new InvalidOperationException("未找到适合当前 Unity 后端的 MelonLoader 运行库。");
        var version = AssemblyName.GetAssemblyName(loader).Version;
        if (version == null || version.Major != 0 || version.Minor is < 6 or > 7 || (version.Minor == 6 && version.Build < 1))
            throw new InvalidOperationException("此实验适配面向 MelonLoader 0.6.1 至 0.7.x，当前版本未适配；不会替换原加载器。");
        if (File.Exists(Path.Combine(root, "BepInEx", "core", "BepInEx.Core.dll")) || File.Exists(Path.Combine(root, "BepInEx", "core", "BepInEx.dll")))
            throw new InvalidOperationException("同时发现 BepInEx，不能自动选择加载链，请先处理冲突。");
        var il2cpp = game.Backend == "IL2CPP";
        if (il2cpp)
        {
            var native = Path.Combine(root, "GameAssembly.dll");
            if (!File.Exists(native) || Architecture(native) != game.Architecture) throw new InvalidOperationException("GameAssembly.dll 缺失或架构不匹配。");
            var data = UnityData(root, game.ExecutablePath) ?? throw new InvalidOperationException("未找到 Unity 数据目录。");
            var metadata = Path.Combine(data, "il2cpp_data", "Metadata", "global-metadata.dat");
            using var stream = File.OpenRead(metadata); using var reader = new BinaryReader(stream);
            if (stream.Length < 8 || reader.ReadUInt32() != 0xfab11baf)
                throw new InvalidOperationException("IL2CPP 元数据头无法识别，可能采用加密或自定义格式。");
            var metadataVersion = reader.ReadInt32();
            if (metadataVersion is < 16 or > 39) throw new InvalidOperationException($"IL2CPP 元数据版本 {metadataVersion} 尚未适配。");
        }
        if (File.Exists(Path.Combine(root, "Mods", "XUnity.AutoTranslator.Plugin.MelonMod.dll")) ||
            File.Exists(Path.Combine(root, "AutoTranslator", "Config.ini")))
            throw new InvalidOperationException("发现已有 MelonLoader 版 XUnity 或其配置，未覆盖。请先检查现有翻译组件。");

        foreach (var file in ZipFiles(il2cpp ? "XUnity.AutoTranslator-MelonMod-IL2CPP-5.6.2.zip" : "XUnity.AutoTranslator-MelonMod-5.6.2.zip"))
            add(file.RelativePath, file.Bytes, false);
        var ini = "";
        ini = SetIni(ini, "Service", "Endpoint", "CustomTranslate");
        ini = SetIni(ini, "Service", "FallbackEndpoint", "");
        ini = SetIni(ini, "General", "Language", IniValue(game.TargetLanguage ?? "zh-CN"));
        ini = SetIni(ini, "General", "FromLanguage", IniValue(game.SourceLanguage ?? "auto"));
        foreach (var framework in new[] { "EnableUGUI", "EnableNGUI", "EnableTextMeshPro", "EnableTextMesh" }) ini = SetIni(ini, "TextFrameworks", framework, "True");
        ini = SetIni(ini, "TextFrameworks", "EnableIMGUI", "False");
        if (game.Font.Mode == "custom" && game.Font.FileId != null)
            add("AutoTranslator/fonts/" + CustomFontName(game), _fonts.Read(game.Font.FileId), false);
        if (game.Font.Mode == "auto" && HasBundledTmp(game))
        {
            add("AutoTranslator/fonts/" + Unity2022Font, Package(Unity2022Font), false);
            add("AutoTranslator/fonts/GameTranslateToolkitCJK-LICENSE.txt", Asset("packages/Yozai.LICENSE"), false);
        }
        ini = UnityFontIni(game, ini, "AutoTranslator/fonts/");
        AddLegacyCache(game, result, ref ini, "AutoTranslator");
        ini = SetIni(ini, "Behaviour", "MaxCharactersPerTranslation", "2500");
        ini = SetIni(ini, "Custom", "Url", $"{bridge}/{Uri.EscapeDataString(game.Id)}/{token}");
        add("AutoTranslator/Config.ini", Encoding.UTF8.GetBytes("; Game Translate Toolkit — localhost bridge; no upstream API Key\r\n" + ini), false);
        add("AutoTranslator/Rika-LICENSES.txt", Asset("packages/XUnity.AutoTranslator.LICENSE"), false);
        return result;
    }
}
