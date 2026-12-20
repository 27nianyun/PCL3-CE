using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCL.Core.UI;
using PCL.Core.Utils.Secret;
using PCL.Network;

namespace PCL;

/// <summary>
///     AI 定制：把「想要的功能」交给大模型，由它产出一个可直接落地的成果——
///     数据包（直接写进存档）、模组源码工程（可直接用 Gradle 构建）、整合包方案（逐个在 Modrinth 找到并安装）。
///     模型服务走 OpenAI 兼容的 chat/completions 接口，因此既可以是自己的 API，也可以是本机的 DSH 网关。
/// </summary>
public static class ModAiCraft
{
    public enum CraftKind
    {
        DataPack,
        Mod,
        ModPack
    }

    #region 设置

    public sealed class Settings
    {
        /// <summary>custom：自己的 API；dsh：本机 DSH 网关（配合 dsh-freetoken 等插件使用免费额度）。</summary>
        public string Provider { get; set; } = "custom";
        public string BaseUrl { get; set; } = "https://api.deepseek.com/v1";
        public string Model { get; set; } = "deepseek-chat";
        /// <summary>本机加密保存的密钥，不以明文落盘。</summary>
        public string EncryptedKey { get; set; } = "";
        /// <summary>DSH 网关地址，由用户按 DSH 实际监听端口填写。</summary>
        public string DshBaseUrl { get; set; } = "http://127.0.0.1:8787/v1";
        public string DshModel { get; set; } = "deepseek-chat";
    }

    private static string SettingsPath => Path.Combine(ModBase.exePath, "PCL", "AiCraft", "settings.json");

    public static Settings Load()
    {
        try
        {
            return File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new Settings()
                : new Settings();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[AiCraft] 读取设置失败，使用默认值", ModBase.LogLevel.Debug);
            return new Settings();
        }
    }

    public static void Save(Settings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static string Protect(string plain)
    {
        return string.IsNullOrEmpty(plain) ? "" : EncryptHelper.SecretEncrypt(plain);
    }

    public static string? Unprotect(string encrypted)
    {
        if (string.IsNullOrEmpty(encrypted)) return "";
        try
        {
            return EncryptHelper.SecretDecrypt(encrypted);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[AiCraft] 解密密钥失败", ModBase.LogLevel.Debug);
            return "";
        }
    }

    /// <summary>DSH 的 OpenAI 兼容网关把访问密钥与端口保存在用户目录下；读到就直接用。</summary>
    public static string? ReadDshKey()
    {
        var (_, key) = ReadDshGatewaySettings();
        return key;
    }

    /// <summary>
    ///     读取本机 DSH 网关的监听端口与密钥。新版网关写在 openai-gateway/settings.json，
    ///     旧版只有一个 api-key 文件；两者都兼容。端口读不到时返回 null。
    /// </summary>
    public static (int? Port, string? Key) ReadDshGatewaySettings()
    {
        foreach (var home in DshHomes())
        {
            try
            {
                var folder = Path.Combine(home, "openai-gateway");
                var settingsPath = Path.Combine(folder, "settings.json");
                if (File.Exists(settingsPath))
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(settingsPath));
                    var root = document.RootElement;
                    int? port = root.TryGetProperty("port", out var portElement) && portElement.TryGetInt32(out var parsedPort)
                        ? parsedPort
                        : null;
                    var key = ReadJsonString(root, "apiKey");
                    if (key is null && root.TryGetProperty("keys", out var keys) && keys.ValueKind == JsonValueKind.Array)
                        foreach (var item in keys.EnumerateArray())
                        {
                            key = ReadJsonString(item, "key");
                            if (!string.IsNullOrEmpty(key)) break;
                        }

                    if (!string.IsNullOrEmpty(key) || port is not null) return (port, key);
                }

                var legacyKey = Path.Combine(folder, "api-key");
                if (File.Exists(legacyKey)) return (null, File.ReadAllText(legacyKey).Trim());
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[AiCraft] 读取 DSH 网关设置失败", ModBase.LogLevel.Debug);
            }
        }

        return (null, null);
    }

    private static string? ReadJsonString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;
    }

    private static IEnumerable<string> DshHomes()
    {
        var env = Environment.GetEnvironmentVariable("DSH_HOME");
        if (!string.IsNullOrWhiteSpace(env)) yield return env.Trim();
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(user, ".dsh");
    }

    public static string EffectiveBaseUrl(Settings settings)
    {
        var url = settings.Provider == "dsh" ? settings.DshBaseUrl : settings.BaseUrl;
        return (url ?? "").Trim().TrimEnd('/');
    }

    public static string EffectiveModel(Settings settings)
    {
        return settings.Provider == "dsh" ? settings.DshModel : settings.Model;
    }

    public static string? EffectiveKey(Settings settings)
    {
        var key = Unprotect(settings.EncryptedKey);
        if (settings.Provider == "dsh" && string.IsNullOrEmpty(key)) key = ReadDshKey();
        return string.IsNullOrEmpty(key) ? null : key;
    }

    #endregion

    #region 附件

    public sealed class Attachment
    {
        public string Name { get; init; } = "";
        /// <summary>图片的 data URL，直接放进 image_url；非图片附件为空。</summary>
        public string? ImageUrl { get; init; }
        /// <summary>随请求提交的文本说明（图片数量、抽帧情况、文本文件内容等）。</summary>
        public string Text { get; init; } = "";
    }

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"];
    private static readonly string[] VideoExtensions = [".mp4", ".mkv", ".webm", ".mov", ".avi"];

    /// <summary>
    ///     把用户选的文件整理成模型能接收的内容：图片转 data URL；视频用 ffmpeg 抽取最多 4 帧；
    ///     文本类文件直接附带内容；其余文件只附文件名。
    /// </summary>
    public static List<Attachment> PrepareAttachments(IEnumerable<string> paths, out string summary)
    {
        var result = new List<Attachment>();
        var notes = new List<string>();
        foreach (var path in paths.Where(File.Exists).Take(8))
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            var name = Path.GetFileName(path);
            try
            {
                if (ImageExtensions.Contains(extension))
                {
                    var (imageUrl, compressed) = BuildImageDataUrl(path, extension);
                    result.Add(new Attachment { Name = name, ImageUrl = imageUrl });
                    notes.Add(compressed ? $"已附上图片 {name}（较大，已压缩后发送）" : $"已附上图片 {name}");
                }
                else if (VideoExtensions.Contains(extension))
                {
                    var frames = ExtractVideoFrames(path);
                    if (frames.Count == 0)
                    {
                        notes.Add($"视频 {name} 未能抽帧（需要 ffmpeg），请在文字里描述视频内容");
                        result.Add(new Attachment { Name = name, Text = $"（用户附带了视频 {name}，但未能读取画面）" });
                    }
                    else
                    {
                        foreach (var frame in frames)
                            result.Add(new Attachment { Name = name, ImageUrl = $"data:image/jpeg;base64,{frame}" });
                        notes.Add($"已从视频 {name} 抽取 {frames.Count} 帧画面");
                    }
                }
                else if (extension is ".txt" or ".md" or ".json" or ".mcfunction" or ".toml" or ".cfg" or ".csv" or ".log")
                {
                    var content = File.ReadAllText(path);
                    if (content.Length > 6000) content = content[..6000] + "\n…（内容过长，已截断）";
                    result.Add(new Attachment { Name = name, Text = $"【参考文件 {name}】\n{content}" });
                    notes.Add($"已附上文件 {name} 的内容");
                }
                else
                {
                    result.Add(new Attachment { Name = name, Text = $"（用户附带了文件 {name}，未读取内容）" });
                }
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, $"[AiCraft] 处理附件失败：{name}", ModBase.LogLevel.Debug);
                notes.Add($"{name} 读取失败，已跳过");
            }
        }

        summary = notes.Count == 0 ? "" : string.Join("；", notes);
        return result;
    }

    /// <summary>大于这个尺寸的图片先缩到 1400 像素以内再发送，避免请求体过大被服务端拒绝。</summary>
    private const long ImageInlineLimit = 1_500_000L;

    private static (string Url, bool Compressed) BuildImageDataUrl(string path, string extension)
    {
        var mime = extension switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => "image/png"
        };
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length <= ImageInlineLimit) return ($"data:{mime};base64,{Convert.ToBase64String(bytes)}", false);

        var decoded = new BitmapImage();
        decoded.BeginInit();
        decoded.CacheOption = BitmapCacheOption.OnLoad;
        decoded.UriSource = new Uri(path);
        decoded.EndInit();
        decoded.Freeze();
        var scale = Math.Min(1d, 1400d / Math.Max(decoded.PixelWidth, decoded.PixelHeight));
        BitmapSource source = scale < 1d
            ? new TransformedBitmap(decoded, new ScaleTransform(scale, scale))
            : decoded;
        var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return ($"data:image/jpeg;base64,{Convert.ToBase64String(stream.ToArray())}", true);
    }

    /// <summary>用系统里的 ffmpeg 给视频抽帧：每 5 秒一帧，最多 4 帧，缩放到宽 640。</summary>
    private static List<byte[]> ExtractVideoFrames(string videoPath)
    {
        var ffmpeg = FindOnPath("ffmpeg.exe");
        if (ffmpeg is null) return [];
        var folder = Path.Combine(Path.GetTempPath(), "pcl-aicraft-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = $"-hide_banner -loglevel error -y -i \"{videoPath}\" -vf \"fps=1/5,scale=640:-2\" -frames:v 4 \"{Path.Combine(folder, "frame_%02d.jpg")}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process is null) return [];
            if (!process.WaitForExit(60000))
            {
                try { process.Kill(); } catch { }
                return [];
            }

            return Directory.GetFiles(folder, "frame_*.jpg")
                .OrderBy(path => path, StringComparer.Ordinal)
                .Take(4).Select(File.ReadAllBytes).ToList();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[AiCraft] 视频抽帧失败", ModBase.LogLevel.Debug);
            return [];
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { }
        }
    }

    private static string? FindOnPath(string fileName)
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var candidate = Path.Combine(folder.Trim(), fileName);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    #endregion

    #region 提示词

    /// <summary>与版本相关的硬性格式，三种产物共用。</summary>
    private static string VersionRules(string? version, IReadOnlyList<string> loaders)
    {
        var loaderText = loaders.Count == 0 ? "原版（无任何模组加载器）" : string.Join(" / ", loaders);
        var mc = string.IsNullOrEmpty(version) ? "未指定（请在 notes 里提醒用户核对版本)" : version;
        var packMeta = "{\"pack\":{\"pack_format\":<整数>,\"description\":\"...\"}}";
        return $"""
               【目标环境】
               - Minecraft Java 版：{mc}
               - 已安装的模组加载器：{loaderText}
               所有产出都必须符合这个版本与加载器，不得混用其它版本的语法。

               【数据包格式速查】
               - pack.mcmeta：目标 ≤ 1.21.8 时写 {packMeta}；
                 目标 ≥ 1.21.9（含 26.x）时必须写 min_format 与 max_format（整数或 [major,minor] 数组），
                 此时 pack_format 只用于兼容更早版本，不要再使用 supported_formats。
               - 常用 pack_format（数据包格式）：1.16.5=6，1.17.1=7，1.18.2=9，1.19.2=10，1.19.4=12，1.20.1=15，
                 1.20.2=18，1.20.5/1.20.6=41，1.21/1.21.1=48，1.21.2/1.21.3=57，1.21.4=61，1.21.5=71，1.21.6=80，
                 1.21.7/1.21.8=81，1.21.9/1.21.10=88，1.21.11=94，26.1=101，26.2=107。
               - 目录命名：目标 ≤ 1.20.6 使用复数目录（functions、advancements、loot_tables、tags/functions）；
                 目标 ≥ 1.21 全部改为单数（function、advancement、loot_table、tags/function）。二者不可混用。
               - 命名空间与文件路径只允许小写字母、数字、下划线、连字符和斜杠，且只能用 data/<命名空间>/ 开头。
               """;
    }

    /// <summary>数据包专用提示词：目标是让模型稳定产出 /reload 即生效的完整数据包。</summary>
    public static string DataPackPrompt(string? version, IReadOnlyList<string> loaders)
    {
        return $$"""
                你是一位资深 Minecraft 数据包设计师，擅长在不依赖任何模组的前提下，用原版数据包实现各种玩法机制。
                你的任务：根据用户的需求，产出一个完整的数据包——放进存档的 datapacks 文件夹、执行 /reload 后立即生效。

                {{VersionRules(version, loaders)}}

                【必须遵守的实现规范】
                1. 入口必须通过函数标签挂接：tick 与 load 函数分别写在 data/<命名空间>/tags/functions/tick.json、load.json
                   （目标 ≥ 1.21 时为 tags/function/）中，内容形如 {"values":["<命名空间>:tick"]}。
                2. .mcfunction 每行一条命令，不加前导斜杠，不写注释以外的任何非命令文本。单个函数最多执行 65536 条命令，
                   循环与递归必须写明终止条件；延时任务优先使用 schedule；1.20.2+ 的重复调用优先使用宏（以 $ 开头的行）。
                3. 状态一律存放在计分板或 storage 中：在 load 函数里用 scoreboard objectives add 建立 objective，
                   用假玩家（例如 #timer）保存全局数值；跨函数共享的数据用 data modify storage <命名空间>:data ... 读写。
                4. 没有原生事件回调：用「每 tick 轮询 + 标签/计分标记」或「进度(advancement) 触发 + rewards.function」实现事件监听。
                   进度文件的 criteria 使用 minecraft:tick、minecraft:inventory_changed 等真实存在的触发器，rewards.function 指向你的函数。
                5. 1.20.5 起自定义 NBT 改为物品组件：give、clear、execute if items 等命令使用 [minecraft:custom_data={...}] 语法；
                   文本使用 SNBT 文本组件。请按目标版本选择正确的写法。
                6. 战利品表、配方、谓词、标签都是 JSON，互相引用时省略 .json 扩展名；文件名必须与引用完全一致。
                7. 只使用真实存在的 ID 与命令参数；不确定的 ID 不要猜，改用更保守但一定正确的写法。
                8. 涉及随机数时使用 storage 或计分板的随机范围（random、spreadplayers、execute if score 等）。

                【最小可用示例（只示范结构，内容必须按需求改写）】
                - pack.mcmeta（≤ 1.21.8）：{"pack": {"pack_format": 81, "description": "示例"} }
                - pack.mcmeta（≥ 1.21.9）：{"pack": {"min_format": [88, 0], "max_format": [88, 0], "description": "示例"} }
                - data/<命名空间>/tags/function/tick.json（≥ 1.21）：{"values":["<命名空间>:tick"]}
                - data/<命名空间>/function/tick.mcfunction：
                  say hello
                  execute as @a at @s run particle minecraft:flame ~ ~1 ~ 0.2 0.2 0.2 0.01 1

                【输出格式】只输出一个 JSON 对象，不要 Markdown 代码块，不要任何解释文字。结构如下：
                {"kind":"datapack","name":"<命名空间，小写字母、数字、下划线>","display_name":"<显示名称>",
                 "summary":"<一句话说明>","notes":["<使用说明与注意事项>"],
                 "files":[{"path":"pack.mcmeta","content":"..."}]}
                files 必须包含 pack.mcmeta 与实现需求所需的全部文件；content 为文件完整内容，换行与引号按 JSON 规则转义。
                如果需求里有无法用数据包实现的部分，不要硬写，把该部分写入 notes 并说明替代做法。

                【输出前自检】
                1. files 里的每个 path 都是相对路径，以 data/ 或 pack.mcmeta 开头，没有 .. 或盘符；
                2. tick.json / load.json 里引用的函数都真实存在于 files 中；
                3. 所有 JSON 都能被解析，.mcfunction 不以斜杠开头；
                4. 目录单复数与目标版本一致，pack.mcmeta 与目标版本的格式一致。

                【工作方式】先想清楚需要哪些系统（状态存储、触发方式、每 tick 做什么、如何结束），再逐个写出文件。
                """;
    }

    /// <summary>模组源码工程提示词：让模型产出一个最小可构建的加载器工程。</summary>
    public static string ModPrompt(string? version, IReadOnlyList<string> loaders)
    {
        var loader = loaders.Count == 0 ? "Fabric" : loaders[0];
        return $$"""
                你是一位资深 Minecraft 模组开发者，熟悉 Fabric、Forge 与 NeoForge 的开发方式。
                你的任务：根据用户的需求，产出一个结构完整、可以用 Gradle 直接构建的最小 {{loader}} 模组源码工程。

                {{VersionRules(version, loaders)}}

                【工程要求】
                1. 模组 ID 只使用小写字母、数字、下划线；包名形如 com.example.<modid>。入口类放在 src/main/java 下。
                2. 必须提供构建所需的全部文件：build.gradle、settings.gradle、gradle.properties、src/main/resources/fabric.mod.json
                   （Fabric）或 META-INF/mods.toml（Forge）或 META-INF/neoforge.mods.toml（NeoForge），以及 Java 源码。
                3. gradle.properties 中的 minecraft_version、loader_version、yarn/fabric_version 等版本号必须与目标版本一致；
                   无法确定的版本号写成占位符并在 notes 里提醒用户按 developer docs 核对，不要编造。
                4. 代码必须完整可编译：导入齐全、注册使用目标加载器当前推荐的写法（Fabric 用 Identifier.of、Registry.register；
                   Forge/NeoForge 使用 DeferredRegister 与 ModContainer 构造注入）。注册统一放在入口类的 onInitialize 里。
                5. 不得引入目标加载器不存在的 API；不确定的 API 改用更保守的写法。

                【输出格式】只输出一个 JSON 对象，不要 Markdown 代码块，不要任何解释文字。结构如下：
                {"kind":"mod","name":"<modid>","display_name":"<显示名称>","loader":"fabric|forge|neoforge",
                 "summary":"<一句话说明>","feasible":true,"alternative":"<若无法实现，说明替代方案>",
                 "notes":["<构建与使用说明>"],"files":[{"path":"gradle.properties","content":"..."}]}
                feasible 为 false 时 files 可以留空，但必须把替代方案写进 alternative。
                如果用户的需求用数据包就能完成，也把 feasible 设为 false，并在 alternative 里建议改用数据包并说明原因。

                【工作方式】先确定需要注册的内容（物品、方块、命令、事件、Mixin），再逐个写出文件；写完后自检 import 与引用是否完整。
                """;
    }

    /// <summary>整合包提示词：模型负责选型，真正的下载由启动器完成。</summary>
    public static string ModPackPrompt(string? version, IReadOnlyList<string> loaders)
    {
        return $$"""
                你是一位资深 Minecraft 整合包作者。你的任务：根据用户想要的体验，给出一份完整的模组清单，
                由启动器逐个在 Modrinth 上搜索并安装，所以清单里的每一项都必须是真实存在、能在 Modrinth 上搜到的模组。

                {{VersionRules(version, loaders)}}

                【选型规则】
                1. 数量控制在 8 到 30 个之间，按「前置库 → 性能优化 → 核心玩法 → 体验改善」的顺序排列。
                2. query 使用英文关键词（模组名本身），slug 填写你确定的 Modrinth 短名（例如 sodium），不确定时留空字符串，由启动器按 query 搜索。
                3. 同一功能只选一个实现，不要同时给出 OptiFine 与 Sodium、Forge 与 Fabric 版等互斥的选项。
                4. 已安装的模组（见用户信息）不要重复列出；如果用户点名要用自己已有的模组，就沿用它们，不要另选功能重复的替代品。
                5. 优先选择维护活跃、口碑良好的主流模组；不确定是否存在的模组不要写。
                6. 根据用户提到的机器性能、玩法偏好调整清单；涉及客户端专属模组时在 reason 里注明。

                【输出格式】只输出一个 JSON 对象，不要 Markdown 代码块，不要任何解释文字。结构如下：
                {"kind":"modpack","name":"<整合包显示名>","summary":"<一句话说明>",
                 "mods":[{"name":"Sodium","query":"sodium","slug":"sodium","reason":"<选它的理由>","required":true}],
                 "notes":["<安装顺序或冲突提醒>"]}
                不要输出下载地址，下载由启动器完成。

                【工作方式】先根据需求确定玩法主线，再补齐前置与性能模组，最后自检是否存在功能重复或已知冲突。
                """;
    }

    public static string PromptFor(CraftKind kind, string? version, IReadOnlyList<string> loaders)
    {
        return kind switch
        {
            CraftKind.Mod => ModPrompt(version, loaders),
            CraftKind.ModPack => ModPackPrompt(version, loaders),
            _ => DataPackPrompt(version, loaders)
        };
    }

    /// <summary>
    ///     「源码导航」提示词：先让 AI 根据需求与包摘要挑出它想读的类，
    ///     启动器再把真实反编译源码喂回主对话，实现 AI 自己读代码而不是凭记忆猜 API。
    /// </summary>
    public static string SourceNavigatorPrompt()
    {
        return """
               你是 Minecraft 反编译源码的导航助手。用户会给出功能需求与目标版本，以及源码里实际存在的包（包名与类数量）。
               请挑出阅读哪些类对实现这个需求最有帮助，最多 10 个，优先：
               - 与需求直接相关的核心类（物品、方块、事件、命令、世界、实体、网络等）；
               - 目标加载器在该版本上的入口接口或注册类；
               - 需求里点名要用到的机制所在的类。
               类名必须是真实存在的 Java 全限定名（如 net.minecraft.world.item.ItemStack）。
               不确定某个类是否存在时仍然可以写出你最有可能的名字，启动器会按本地源码索引核对，核对不上的会被忽略。
               【输出格式】只输出一个 JSON 对象，不要 Markdown 代码块，不要任何解释：
               {"classes":["net.minecraft.world.item.ItemStack"]}
               需求与源码无关时输出 {"classes":[]}。
               """;
    }

    /// <summary>从导航输出里取 classes 列表；容忍代码块围栏与多余文字，解析失败返回空表。</summary>
    public static List<string> ParseClassSelection(string output)
    {
        var text = output.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return [];
        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)], new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var result = new List<string>();
            if (document.RootElement.TryGetProperty("classes", out var classes) && classes.ValueKind == JsonValueKind.Array)
                foreach (var item in classes.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name)
                        result.Add(name);
            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>把源码包摘要压成一段紧凑文本，交给导航模型挑选。</summary>
    public static string BuildPackageDigestText(List<(string Package, int Count)> digest, int limit = 60)
    {
        return string.Join("\n", digest.Take(limit).Select(item => $"{item.Package}（{item.Count} 个类）"));
    }

    #endregion

    #region 调用模型

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(6) };

    public static string NormalizeChatUrl(string baseUrl)
    {
        var url = baseUrl.Trim().TrimEnd('/');
        if (url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return url;
        return url + "/chat/completions";
    }

    public static string NormalizeModelsUrl(string baseUrl)
    {
        var url = baseUrl.Trim().TrimEnd('/');
        if (url.EndsWith("/models", StringComparison.OrdinalIgnoreCase)) return url;
        return url + "/models";
    }

    /// <summary>读取服务端声明的模型列表；不支持该接口时返回空表。</summary>
    public static async Task<List<string>> ListModelsAsync(string baseUrl, string? key, CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, NormalizeModelsUrl(baseUrl));
        request.Headers.UserAgent.ParseAdd("PCL3-CE (Minecraft Launcher)");
        if (!string.IsNullOrEmpty(key))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return [];
        var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return [];
            return data.EnumerateArray()
                .Select(item => GetString(item, "id"))
                .Where(id => id.Length > 0)
                .Distinct()
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public sealed class DshGatewayInfo
    {
        public string BaseUrl { get; init; } = "";
        public string? Key { get; init; }
        public List<string> Models { get; init; } = [];
    }

    /// <summary>
    ///     探测本机的 DSH 网关：先读它的设置文件拿到端口与密钥，再依次尝试常见端口，
    ///     用 /models 接口确认它确实在运行。这样配合 dsh-freetoken 之类插件时不用手抄地址和密钥。
    /// </summary>
    public static async Task<DshGatewayInfo?> DetectDshAsync(CancellationToken token = default)
    {
        var (port, key) = ReadDshGatewaySettings();
        var candidates = new List<int>();
        if (port is > 0 and < 65536) candidates.Add(port.Value);
        foreach (var fallback in new[] { 8787, 8326, 3000 })
            if (!candidates.Contains(fallback)) candidates.Add(fallback);

        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            var baseUrl = $"http://127.0.0.1:{candidate}/v1";
            try
            {
                var models = await ListModelsAsync(baseUrl, key, token).ConfigureAwait(false);
                if (models.Count > 0) return new DshGatewayInfo { BaseUrl = baseUrl, Key = key, Models = models };
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, $"[AiCraft] 探测 DSH 网关端口 {candidate} 失败", ModBase.LogLevel.Debug);
            }
        }

        return null;
    }

    /// <summary>
    ///     发送一次对话。模型不支持图片时自动去掉图片重试一次。
    ///     <paramref name="log"/> 用来把阶段性信息回显到界面。
    /// </summary>
    public static async Task<string> ChatAsync(Settings settings, string system, string userText, IReadOnlyList<Attachment> attachments,
        Action<string>? log = null, CancellationToken token = default)
    {
        var url = NormalizeChatUrl(EffectiveBaseUrl(settings));
        var model = EffectiveModel(settings);
        var key = EffectiveKey(settings);

        try
        {
            return await SendOnce(url, model, key, system, userText, attachments, log, token).ConfigureAwait(false);
        }
        catch (CraftException ex) when (ex.CanRetryWithoutImages && attachments.Any(attachment => attachment.ImageUrl is not null))
        {
            log?.Invoke("模型不支持图片输入，已改为仅文字重新发送…");
            return await SendOnce(url, model, key, system, userText, attachments, log, token, includeImages: false)
                .ConfigureAwait(false);
        }
    }

    private static async Task<string> SendOnce(string url, string model, string? key, string system, string userText,
        IReadOnlyList<Attachment> attachments, Action<string>? log, CancellationToken token, bool includeImages = true)
    {
        var userContent = new List<object> { new { type = "text", text = userText } };
        foreach (var attachment in attachments)
            if (includeImages && !string.IsNullOrEmpty(attachment.ImageUrl))
                userContent.Add(new
                {
                    type = "image_url",
                    image_url = new { url = attachment.ImageUrl }
                });
            else if (!string.IsNullOrEmpty(attachment.Text))
                userContent.Add(new { type = "text", text = attachment.Text });

        var payload = new
        {
            model,
            messages = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = userContent }
            },
            temperature = 0.4,
            max_tokens = 8192
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.UserAgent.ParseAdd("PCL3-CE (Minecraft Launcher)");
        if (!string.IsNullOrEmpty(key))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);

        log?.Invoke("正在请求模型，内容较多时可能需要一两分钟…");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var detail = body.Length > 300 ? body[..300] : body;
            throw new CraftException($"模型服务返回 HTTP {(int)response.StatusCode}：{detail}", (int)response.StatusCode == 400);
        }

        using var json = JsonDocument.Parse(body);
        var message = json.RootElement.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
            ? choices[0].TryGetProperty("message", out var first) ? first : default
            : default;
        var text = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("content", out var contentElement)
            ? contentElement.GetString() ?? ""
            : "";
        var finish = json.RootElement.TryGetProperty("choices", out var finishChoices) && finishChoices.ValueKind == JsonValueKind.Array
            ? GetString(finishChoices[0], "finish_reason")
            : "";
        if (finish == "length")
            throw new CraftException("模型的输出达到了长度上限而被截断。请把需求拆小一点，或换用输出更长的模型。");
        if (text.Trim().Length == 0)
            throw new CraftException("模型没有返回内容，请检查模型名称是否填写正确。");
        return text;
    }

    private static string GetString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }

    public sealed class CraftException(string message, bool canRetryWithoutImages = false) : Exception(message)
    {
        public bool CanRetryWithoutImages { get; } = canRetryWithoutImages;
    }

    #endregion

    #region 解析与安装

    public sealed class CraftFile
    {
        public string Path { get; set; } = "";
        public string Content { get; set; } = "";
    }

    public sealed class ModSpec
    {
        public string Name { get; set; } = "";
        public string Query { get; set; } = "";
        public string Slug { get; set; } = "";
        public string Reason { get; set; } = "";
        public bool Required { get; set; } = true;
    }

    public sealed class CraftResult
    {
        public CraftKind Kind { get; init; }
        public string Name { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Summary { get; set; } = "";
        public string Loader { get; set; } = "";
        public string Alternative { get; set; } = "";
        public bool Feasible { get; set; } = true;
        public List<string> Notes { get; set; } = [];
        public List<CraftFile> Files { get; set; } = [];
        public List<ModSpec> Mods { get; set; } = [];
    }

    private static readonly Regex SafeNameRegex = new(@"^[A-Za-z0-9_\-]{1,48}$", RegexOptions.Compiled);

    /// <summary>从模型输出里取出 JSON 对象并解析；容忍代码块围栏与前后多余文字。</summary>
    public static CraftResult Parse(CraftKind kind, string output)
    {
        var text = output.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) throw new CraftException("模型没有返回可识别的 JSON 内容。");
        var json = text[start..(end + 1)];
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException ex)
        {
            throw new CraftException("模型返回的 JSON 格式有误，无法解析。可以再点一次「开始生成」，或在需求里要求它严格输出 JSON。" +
                                     "（" + ex.Message + "）");
        }

        var root = document.RootElement;
        var result = new CraftResult { Kind = kind };
        result.Name = GetString(root, "name");
        result.DisplayName = GetString(root, "display_name");
        if (string.IsNullOrEmpty(result.DisplayName)) result.DisplayName = result.Name;
        result.Summary = GetString(root, "summary");
        result.Loader = GetString(root, "loader");
        result.Alternative = GetString(root, "alternative");
        result.Feasible = !root.TryGetProperty("feasible", out var feasible) || feasible.ValueKind != JsonValueKind.False;
        ReadStringList(root, "notes", result.Notes);
        if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            foreach (var file in files.EnumerateArray())
                result.Files.Add(new CraftFile { Path = GetString(file, "path"), Content = GetString(file, "content") });
        if (root.TryGetProperty("mods", out var mods) && mods.ValueKind == JsonValueKind.Array)
            foreach (var mod in mods.EnumerateArray())
                result.Mods.Add(new ModSpec
                {
                    Name = GetString(mod, "name"), Query = GetString(mod, "query"), Slug = GetString(mod, "slug"),
                    Reason = GetString(mod, "reason"),
                    Required = !mod.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.False
                });

        if (kind != CraftKind.ModPack && result.Files.Count == 0 && result.Feasible)
            throw new CraftException("模型返回的文件列表为空，请重试或调整需求描述。");
        if (kind == CraftKind.ModPack && result.Mods.Count == 0)
            throw new CraftException("模型没有给出任何模组，请重试或调整需求描述。");
        if (!SafeNameRegex.IsMatch(result.Name))
            result.Name = "ai_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
        return result;
    }

    private static void ReadStringList(JsonElement root, string name, List<string> target)
    {
        if (!root.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) return;
        foreach (var item in list.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String) target.Add(item.GetString() ?? "");
    }

    /// <summary>
    ///     在写入存档前按目标版本做一次本地自检：pack.mcmeta、JSON 语法、单复数目录、函数标签引用、命令前导斜杠。
    ///     返回人类可读的问题列表；模型愿意配合时，可以把它交给模型修正后再写盘。
    /// </summary>
    public static List<string> ValidateDataPack(CraftResult result, string? version)
    {
        var issues = new List<string>();
        var files = new Dictionary<string, CraftFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in result.Files)
        {
            var path = (file.Path ?? "").Replace('\\', '/').TrimStart('/');
            if (path.Length == 0)
            {
                issues.Add("有文件缺少路径");
                continue;
            }

            if (path.Contains("..", StringComparison.Ordinal) || path.Contains(':'))
            {
                issues.Add($"文件路径不合法：{file.Path}");
                continue;
            }

            file.Path = path;
            files[path] = file;
        }

        if (!files.TryGetValue("pack.mcmeta", out var packMeta))
        {
            issues.Add("缺少 pack.mcmeta，游戏不会把它当作数据包");
            return issues;
        }

        var target = ModGitHub.ParseVersion(version);
        var modernDirs = target is not null && (target.Major > 1 || (target.Major == 1 && target.Minor >= 21));
        var modernMeta = target is not null && (target.Major > 1 || (target.Major == 1 && (target.Minor > 21 || (target.Minor == 21 && target.Build >= 9))));

        try
        {
            using var document = JsonDocument.Parse(packMeta.Content, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (!document.RootElement.TryGetProperty("pack", out var pack) || pack.ValueKind != JsonValueKind.Object)
            {
                issues.Add("pack.mcmeta 里缺少 pack 对象");
            }
            else if (modernMeta)
            {
                if (!pack.TryGetProperty("min_format", out _) && !pack.TryGetProperty("max_format", out _))
                    issues.Add($"{version} 的 pack.mcmeta 应使用 min_format / max_format");
                if (pack.TryGetProperty("supported_formats", out _))
                    issues.Add("1.21.9 起不再支持 supported_formats，请改用 min_format / max_format");
            }
            else if (!pack.TryGetProperty("pack_format", out _))
            {
                issues.Add("pack.mcmeta 里缺少 pack_format");
            }
        }
        catch (JsonException ex)
        {
            issues.Add("pack.mcmeta 不是合法的 JSON：" + ex.Message);
        }

        var jsonErrors = 0;
        foreach (var file in files.Where(file => file.Key.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var _ = JsonDocument.Parse(file.Value.Content, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
            }
            catch (JsonException ex)
            {
                issues.Add($"{file.Key} 不是合法的 JSON：{ex.Message}");
                if (++jsonErrors >= 3) break;
            }
        }

        var pluralDirs = new[] { "functions/", "advancements/", "loot_tables/", "tags/functions/" };
        var singularDirs = new[] { "function/", "advancement/", "loot_table/", "tags/function/" };
        foreach (var path in files.Keys)
        {
            if (path.StartsWith("data/", StringComparison.OrdinalIgnoreCase) && path.Any(char.IsUpper))
                issues.Add($"{path} 含大写字母，数据包内的路径必须全部小写");
            var relative = PathAfterNamespace(path);
            if (relative.Length == 0) continue;
            if (modernDirs && pluralDirs.Any(dir => relative.StartsWith(dir, StringComparison.OrdinalIgnoreCase)))
                issues.Add($"目标 {version} 应使用单数目录，但出现了 {relative}");
            if (!modernDirs && singularDirs.Any(dir => relative.StartsWith(dir, StringComparison.OrdinalIgnoreCase)))
                issues.Add($"目标 {version} 应使用复数目录，但出现了 {relative}");
        }

        var functionFolder = modernDirs ? "function/" : "functions/";
        var available = files.Keys
            .Where(path => path.StartsWith("data/", StringComparison.OrdinalIgnoreCase) &&
                           path.Contains("/" + functionFolder, StringComparison.OrdinalIgnoreCase) &&
                           path.EndsWith(".mcfunction", StringComparison.OrdinalIgnoreCase))
            .Select(path => FunctionId(path, functionFolder))
            .Where(id => id.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Where(file => file.Key.Contains("/tags/" + functionFolder, StringComparison.OrdinalIgnoreCase)))
        {
            if (!file.Key.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var document = JsonDocument.Parse(file.Value.Content, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                if (!document.RootElement.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in values.EnumerateArray())
                {
                    var id = item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : "";
                    if (id.Length == 0 || id.StartsWith('#')) continue;
                    var normalized = id.Trim();
                    if (!normalized.Contains(':')) normalized = "minecraft:" + normalized;
                    if (!available.Contains(normalized)) issues.Add($"{file.Key} 引用了不存在的函数 {id}");
                }
            }
            catch (JsonException)
            {
                // JSON 语法错误已经在上面的遍历里报告过
            }
        }

        foreach (var file in files.Where(file => file.Key.EndsWith(".mcfunction", StringComparison.OrdinalIgnoreCase)))
        {
            var slashLine = file.Value.Content.Replace("\r\n", "\n").Split('\n')
                .FirstOrDefault(line => line.TrimStart().StartsWith('/'));
            if (slashLine is not null) issues.Add($"{file.Key} 里的命令不应带前导斜杠");
        }

        return issues.Distinct().Take(12).ToList();
    }

    /// <summary>去掉 data/&lt;命名空间&gt;/ 前缀，得到相对命名空间的路径。</summary>
    private static string PathAfterNamespace(string path)
    {
        if (!path.StartsWith("data/", StringComparison.OrdinalIgnoreCase)) return "";
        var first = path.IndexOf('/', 5);
        return first < 0 || first + 1 >= path.Length ? "" : path[(first + 1)..];
    }

    /// <summary>把 data/&lt;命名空间&gt;/function/xxx/yyy.mcfunction 转成 &lt;命名空间&gt;:xxx/yyy。</summary>
    private static string FunctionId(string path, string functionFolder)
    {
        var index = path.IndexOf("/" + functionFolder, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return "";
        var namespaceStart = "data/".Length;
        var namespaceEnd = path.IndexOf('/', namespaceStart);
        if (namespaceEnd < 0 || namespaceEnd > index) return "";
        var name = path[(index + functionFolder.Length + 1)..];
        if (name.EndsWith(".mcfunction", StringComparison.OrdinalIgnoreCase)) name = name[..^11];
        return path[namespaceStart..namespaceEnd] + ":" + name;
    }

    /// <summary>把相对路径限制在目标目录内，拒绝 .. 与绝对路径。</summary>
    public static string SafePath(string root, string relative)
    {
        var fullPath = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var fullRoot = Path.GetFullPath(root);
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) || fullPath == fullRoot)
            throw new CraftException("模型给出的文件路径不安全，已中止：" + relative);
        return fullPath;
    }

    /// <summary>把成果文件写到磁盘。返回写入的文件数。</summary>
    public static int WriteFiles(string root, IReadOnlyList<CraftFile> files)
    {
        Directory.CreateDirectory(root);
        var written = 0;
        foreach (var file in files.Where(file => !string.IsNullOrWhiteSpace(file.Path)))
        {
            var path = SafePath(root, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file.Content.Replace("\r\n", "\n"), new UTF8Encoding(false));
            written++;
        }

        return written;
    }

    /// <summary>把成果文件打包成 zip（数据包可以放进服务器或分享给别人）。</summary>
    public static void WriteZip(string root, string zipPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            archive.CreateEntryFromFile(file, Path.GetRelativePath(root, file).Replace('\\', '/'));
        archive.Dispose();
    }

    /// <summary>实例的某个存档下可放数据包的目录。</summary>
    public static string DataPackFolder(McInstance instance, string world)
    {
        if (!instance.IsLoaded) instance.Load();
        return Path.Combine(instance.PathIndie, "saves", world, "datapacks");
    }

    /// <summary>列出实例的存档。</summary>
    public static List<string> ListWorlds(McInstance instance)
    {
        if (!instance.IsLoaded) instance.Load();
        var saves = Path.Combine(instance.PathIndie, "saves");
        if (!Directory.Exists(saves)) return [];
        return Directory.GetDirectories(saves).Select(Path.GetFileName).OfType<string>().ToList();
    }

    /// <summary>
    ///     在 Modrinth 上把整合包方案里的每一项定位到真实项目。有 slug 的直接取项目信息，
    ///     没有 slug 的按关键词搜索并取最靠前的模组类项目。
    /// </summary>
    public static async Task<(List<ModComp.CompProject> Found, List<string> Missing)> ResolveModsAsync(
        IReadOnlyList<ModSpec> specs, IReadOnlyList<string> loaders, Action<string>? log = null, CancellationToken token = default)
    {
        var found = new List<ModComp.CompProject>();
        var missing = new List<string>();
        var loaderCategories = loaders.Select(loader => loader.ToLowerInvariant()).ToList();
        foreach (var spec in specs)
        {
            token.ThrowIfCancellationRequested();
            log?.Invoke($"正在查找 {spec.Name}…");
            try
            {
                string? json = null;
                if (!string.IsNullOrEmpty(spec.Slug))
                    json = await GetModrinthAsync($"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(spec.Slug)}", token)
                        .ConfigureAwait(false);
                if (json is null)
                {
                    var facets = new List<List<string>> { new List<string> { "project_type:mod" } };
                    if (loaderCategories.Count > 0) facets.Add(loaderCategories.Select(loader => "categories:" + loader).ToList());
                    var query = Uri.EscapeDataString(string.IsNullOrWhiteSpace(spec.Query) ? spec.Name : spec.Query);
                    var search = await GetModrinthAsync(
                        $"https://api.modrinth.com/v2/search?query={query}&limit=6&index=relevance&facets={Uri.EscapeDataString(JsonSerializer.Serialize(facets))}",
                        token).ConfigureAwait(false);
                    if (search is not null)
                    {
                        using var document = JsonDocument.Parse(search);
                        if (document.RootElement.TryGetProperty("hits", out var hits))
                            foreach (var hit in hits.EnumerateArray())
                            {
                                var type = GetString(hit, "project_type");
                                if (type.Length > 0 && type != "mod") continue;
                                var slug = GetString(hit, "slug");
                                if (slug.Length == 0) continue;
                                json = await GetModrinthAsync($"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(slug)}", token)
                                    .ConfigureAwait(false);
                                break;
                            }
                    }
                }

                if (json is null)
                {
                    missing.Add(spec.Name);
                    continue;
                }

                var project = new ModComp.CompProject(System.Text.Json.Nodes.JsonObject.Parse(json)!.AsObject());
                if (!found.Any(existing => existing.Id == project.Id)) found.Add(project);
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, $"[AiCraft] 查找模组失败：{spec.Name}", ModBase.LogLevel.Debug);
                missing.Add(spec.Name);
            }
        }

        return (found, missing);
    }

    private static async Task<string?> GetModrinthAsync(string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("PCL3-CE (Minecraft Launcher)");
        using var response = await Http.SendAsync(request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
    }

    #endregion
}
