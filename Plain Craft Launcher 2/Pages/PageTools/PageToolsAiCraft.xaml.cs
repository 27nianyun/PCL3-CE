using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCL.Core.UI;

namespace PCL;

/// <summary>
///     AI 定制页。先让用户在数据包、模组、整合包之间做选择（并给出对比与推荐），
///     再把文字、图片、视频等需求交给模型，最后把模型的结果落地：写入存档、写出工程或安装模组。
/// </summary>
public partial class PageToolsAiCraft
{
    private ModAiCraft.CraftKind _kind = ModAiCraft.CraftKind.DataPack;
    private readonly List<string> _attachments = [];
    private ModAiCraft.CraftResult? _result;
    private List<ModComp.CompProject> _foundMods = [];
    private string _modProjectFolder = "";
    private string _dataPackFolder = "";
    private bool _settingsLoaded;
    private bool _sourceCheckTouched;
    /// <summary>本次生成时 AI 实际读到的源码类（写进结果备注展示给用户）。</summary>
    private List<string> _sourceClasses = [];

    private static readonly (string Title, string Desc)[] KindTexts =
    [
        ("数据包：原版就能用的「玩法脚本」",
         "优势：最轻量、兼容性最好，不需要模组加载器，AI 出错也只影响这一个存档，删掉就恢复原样。" +
         "AI 会直接写出全部文件，安装到存档后执行 /reload 即可生效。" +
         "适合：新配方、新进度、小游戏机制、定时事件、自定义掉落。"),
        ("模组：真正的新内容",
         "优势：能突破命令的限制，新增方块、物品、维度、界面，甚至改写底层逻辑，可以做成独立作品分享。" +
         "AI 会写出一份完整的源码工程（按实例的加载器，默认 Fabric），用 IDEA 或 VS Code 打开并执行 gradlew build 就能得到 jar。" +
         "适合：想要全新内容或深度改动。注意：AI 不能替你编译，首次构建需要 JDK 17+ 并联网下载依赖。"),
        ("整合包：按需求配好的模组清单",
         "优势：不用自己挑模组，AI 会按玩法主线、机器性能和加载器选型，并说明每个模组的理由；启动器负责在 Modrinth 上逐个找到、自动补全前置并安装。" +
         "适合：想直接开玩、不想自己搭配。")
    ];

    private const string RecommendText =
        "怎么选：只想快速实现一个小玩法（计分、定时、掉落、小游戏）→ 选数据包；" +
        "需要新方块、新物品、新维度或界面 → 选模组；想直接开玩、不想逐个挑模组 → 选整合包。\n" +
        "拿不准时先选数据包，它最轻、最容易撤销；确实做不了再升级到模组。";

    private static readonly (string Row, string DataPack, string Mod, string ModPack)[] CompareRows =
    [
        ("本质", "一堆 JSON 与 .mcfunction 文本文件，放进存档的 datapacks 文件夹",
         "用 Java 编写的程序（jar），需要 Forge / Fabric / NeoForge 等加载器",
         "一组模组、配置与数据的集合，通常连游戏版本一起打包"),
        ("能做什么", "新配方、战利品、进度、计分玩法、由命令组合出的机制、修改世界生成",
         "新增方块 / 物品 / 维度 / 界面，改写游戏底层逻辑，与其他程序交互",
         "一站式获得完整的玩法体验，模组之间已经搭配好"),
        ("做不到什么", "不能添加真正的新方块或界面，复杂逻辑受命令限制，每 tick 计算有上限",
         "开发门槛高，需要写代码与编译，游戏版本更新后要跟进维护",
         "体积大、启动慢，可能夹带不喜欢的模组，难以精简"),
        ("需要什么", "原版即可，不需要加载器", "对应的模组加载器；开发时还需要 JDK", "通常绑定一个 Minecraft 版本与加载器"),
        ("兼容与性能", "最轻量；跨版本需按 pack_format 调整", "依赖加载器与版本，冲突时可能崩溃",
         "由作者统一测试，兼容性最稳但最占资源"),
        ("优势", "改坏了删掉就恢复，不污染游戏本体；分享只需一个 zip",
         "能力上限最高，可以做成独立模组发布", "开箱即玩，省去选型与排查冲突的时间"),
        ("上手难度", "低：会写命令就能做", "高：需要 Java 与 Gradle", "低：一键安装"),
        ("推荐场景", "想要小而美的玩法、活动或服务器玩法", "想要全新内容或深度改动", "想直接开玩，不想自己搭配")
    ];

    public PageToolsAiCraft()
    {
        InitializeComponent();
        BuildCompareTable();
        PageEnter += RefreshAll;
        Loaded += (_, _) => RefreshAll();
    }

    private void RefreshAll()
    {
        var current = (ComboInstance.SelectedItem as MyComboBoxItem)?.Tag?.ToString();
        ComboInstance.Items.Clear();
        foreach (var instance in SymbioTools.EnumerateAllInstances())
            ComboInstance.Items.Add(new MyComboBoxItem { Content = instance.Name, Tag = instance.PathInstance });
        if (!string.IsNullOrEmpty(current))
            foreach (MyComboBoxItem item in ComboInstance.Items)
                if (item.Tag?.ToString() == current)
                {
                    ComboInstance.SelectedItem = item;
                    break;
                }

        if (ComboInstance.SelectedItem is null && ComboInstance.Items.Count > 0) ComboInstance.SelectedIndex = 0;
        UpdateInstanceLabel();
        UpdateSourceState();
        ApplyKindText();
        if (_settingsLoaded) return;
        _settingsLoaded = true;
        LoadSettings();
    }

    private McInstance? GetSelectedInstance()
    {
        var item = ComboInstance.SelectedItem as MyComboBoxItem;
        return item is null
            ? null
            : SymbioTools.EnumerateAllInstances().FirstOrDefault(instance => instance.PathInstance == item.Tag?.ToString());
    }

    #region 种类切换与对比表

    private void Kind_Changed(object sender, ModBase.RouteEventArgs e)
    {
        if (!IsLoaded) return;
        _kind = RadioMod.Checked ? ModAiCraft.CraftKind.Mod
            : RadioModPack.Checked ? ModAiCraft.CraftKind.ModPack
            : ModAiCraft.CraftKind.DataPack;
        ApplyKindText();
    }

    /// <summary>页面首次进入时没有任何切换事件，需要主动填一次说明文字。</summary>
    private void ApplyKindText()
    {
        var (title, desc) = KindTexts[(int)_kind];
        LabKindTitle.Text = title;
        LabKindDesc.Text = desc;
        LabRecommend.Text = RecommendText;
        // 整合包按模组名选型，用不上源码；数据包与模组都能受益
        PanSourceRow.Visibility = _kind == ModAiCraft.CraftKind.ModPack ? Visibility.Collapsed : Visibility.Visible;
        // 写模组时源码最有价值：源码就绪且用户没手动改过勾选时，自动替用户勾上
        if (!_sourceCheckTouched && _kind == ModAiCraft.CraftKind.Mod && CheckReadSource.Checked != true)
            CheckReadSource.Checked = ModMcSource.IsReady(SelectedInstanceVersion());    }

    private void BuildCompareTable()
    {
        var gray = (Brush)Application.Current.FindResource("ColorBrushGray3");
        var text = (Brush)Application.Current.FindResource("ColorBrush1");
        var accent = (Brush)Application.Current.FindResource("ColorBrush3");
        var titles = new[] { "", "数据包", "模组", "整合包" };
        for (var column = 0; column < 4; column++)
        {
            var headerBlock = new TextBlock
            {
                Text = titles[column], FontSize = 12.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 12, 8),
                Foreground = column == 0 ? gray : accent
            };
            Grid.SetRow(headerBlock, 0);
            Grid.SetColumn(headerBlock, column);
            GridCompare.Children.Add(headerBlock);
        }
        for (var row = 0; row < CompareRows.Length; row++)
        {
            var lines = CompareRows[row];
            var cells = new[] { lines.Row, lines.DataPack, lines.Mod, lines.ModPack };
            for (var column = 0; column < 4; column++)
            {
                var block = new TextBlock
                {
                    Text = cells[column], FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 12, 10),
                    Foreground = column == 0 ? accent : text,
                    FontWeight = column == 0 ? FontWeights.SemiBold : FontWeights.Normal
                };
                Grid.SetRow(block, row + 1);
                Grid.SetColumn(block, column);
                GridCompare.Children.Add(block);
            }
        }
    }

    #endregion

    #region 实例与附件

    private void ComboInstance_Changed(object sender, SelectionChangedEventArgs e)
    {
        _dataPackFolder = "";
        UpdateInstanceLabel();
        UpdateSourceState();
    }

    /// <summary>当前实例的游戏版本；取不到时返回 null。</summary>
    private string? SelectedInstanceVersion()
    {
        var instance = GetSelectedInstance();
        return instance is null ? null : ModGitHub.DescribeInstance(instance).Version;
    }

    /// <summary>刷新「AI 读源码」一行：源码就绪时自动可读，未就绪时引导去源码页生成。</summary>
    private void UpdateSourceState()
    {
        var version = SelectedInstanceVersion();
        if (string.IsNullOrEmpty(version))
        {
            LabSourceState.Text = "还没有选择实例。AI 读源码需要先知道游戏版本，且该版本已完成反编译。";
            BtnGoSource.Visibility = Visibility.Collapsed;
            return;
        }

        if (ModMcSource.IsReady(version))
        {
            LabSourceState.Text = $"{version} 的反编译源码已就绪（共 {ModMcSource.CountClasses(version)} 个类）。" +
                                  "勾选后 AI 会先根据需求从源码里挑出相关类读完再写，API 与签名以真实源码为准。";
            BtnGoSource.Visibility = Visibility.Collapsed;
        }
        else
        {
            LabSourceState.Text = $"{version} 的反编译源码还没有生成。先到「源码查阅」页生成（需要 Java 17+），AI 就能读到真实源码；不生成也可以直接让 AI 凭经验写。";
            BtnGoSource.Visibility = Visibility.Visible;
        }
    }

    private void CheckReadSource_Change(object sender, bool user)
    {
        if (user) _sourceCheckTouched = true;
    }

    private void BtnGoSource_Click(object sender, ModBase.RouteEventArgs e)
    {
        ModMain.frmMain.PageChange(FormMain.PageType.Tools, FormMain.PageSubType.ToolsMcSource);
    }

    private void UpdateInstanceLabel()
    {
        var instance = GetSelectedInstance();
        if (instance is null)
        {
            LabInstance.Text = "还没有游戏实例";
            return;
        }

        var (version, loaders) = ModGitHub.DescribeInstance(instance);
        LabInstance.Text = version + (loaders.Count > 0 ? " / " + string.Join(" / ", loaders) : " / 原版");
    }

    private void BtnAttach_Click(object sender, ModBase.RouteEventArgs e)
    {
        var files = SystemDialogs.SelectFiles("图片、视频与文本|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.mp4;*.mkv;*.webm;*.mov;*.txt;*.md;*.json;*.mcfunction",
            "选择要发给 AI 的图片、视频或文件");
        foreach (var file in files)
            if (!_attachments.Contains(file))
                _attachments.Add(file);
        RefreshAttachmentLabel();
    }

    private void BtnClearAttach_Click(object sender, ModBase.RouteEventArgs e)
    {
        _attachments.Clear();
        RefreshAttachmentLabel();
    }

    private void RefreshAttachmentLabel()
    {
        LabAttachments.Text = _attachments.Count == 0
            ? "可以附上截图、视频或参考文件；视频会自动抽取几帧画面（需要系统里有 ffmpeg），没有 ffmpeg 时请用文字描述画面内容。"
            : "已附上：" + string.Join("、", _attachments.Select(Path.GetFileName));
    }

    #endregion

    #region 生成

    private void BtnGenerate_Click(object sender, ModBase.RouteEventArgs e)
    {
        var prompt = TextPrompt.Text?.Trim() ?? "";
        if (prompt.Length == 0 && _attachments.Count == 0)
        {
            HintService.Hint("先用一句话描述你想要的功能。", HintType.Error);
            return;
        }

        var instance = GetSelectedInstance();
        var (version, loaders) = instance is null ? (null, new List<string>()) : ModGitHub.DescribeInstance(instance);
        var installed = _kind == ModAiCraft.CraftKind.DataPack ? new List<string>() : GetInstalledModNames(instance);

        var attachments = ModAiCraft.PrepareAttachments(_attachments, out var attachmentSummary);
        var user = new System.Text.StringBuilder();
        user.AppendLine("【我的需求】");
        user.AppendLine(prompt.Length > 0 ? prompt : "（见附件）");
        if (attachmentSummary.Length > 0) user.AppendLine("\n【附件说明】" + attachmentSummary);
        user.AppendLine($"\n【当前实例】Minecraft {version ?? "未指定"}，加载器：{(loaders.Count > 0 ? string.Join("/", loaders) : "原版")}");
        if (installed.Count > 0) user.AppendLine("\n【实例里已安装的模组】" + string.Join("、", installed));
        user.AppendLine("\n请严格按照系统提示里的 JSON 结构输出。");

        var settings = CollectSettings();
        BtnGenerate.IsEnabled = false;
        LabProgress.Text = "正在把需求交给模型，内容较多时可能需要一两分钟…";
        PanResult.Visibility = Visibility.Collapsed;
        var kind = _kind;
        var system = ModAiCraft.PromptFor(kind, version, loaders);
        var userText = user.ToString();
        // 依赖属性的读取有线程亲和限制，先进 UI 线程取好勾选状态
        var readSource = CheckReadSource.Checked == true && kind != ModAiCraft.CraftKind.ModPack && !string.IsNullOrEmpty(version);
        ModBase.RunInNewThread(() =>
        {
            try
            {
                void Log(string line) => ModBase.RunInUi(() => LabProgress.Text = line);

                // AI 读源码：先让模型挑类，再把真实反编译源码并入附件
                _sourceClasses = [];
                if (readSource)
                {
                    var sourceAttachments = FetchSourceContext(settings, userText, version!, Log);
                    if (sourceAttachments.Count > 0) attachments = [.. attachments, .. sourceAttachments];
                }

                var output = ModAiCraft.ChatAsync(settings, system, userText, attachments, Log).GetAwaiter().GetResult();
                ModAiCraft.CraftResult result;
                try
                {
                    result = ModAiCraft.Parse(kind, output);
                }
                catch (ModAiCraft.CraftException ex) when (kind == ModAiCraft.CraftKind.DataPack)
                {
                    Log("模型返回的内容不是合法 JSON，正在让它重新输出…");
                    var retryText = userText + "\n\n【上一次输出无法解析】" + ex.Message + "\n请严格只输出一个合法的 JSON 对象。";
                    output = ModAiCraft.ChatAsync(settings, system, retryText, []).GetAwaiter().GetResult();
                    result = ModAiCraft.Parse(kind, output);
                }

                if (kind == ModAiCraft.CraftKind.DataPack && result.Feasible) result = RepairDataPack(settings, system, userText, version, result, Log);
                ModBase.RunInUi(() => ShowResult(result, instance));
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[AiCraft] 生成失败", ModBase.LogLevel.Debug);
                ModBase.RunInUi(() =>
                {
                    LabProgress.Text = "生成失败：" + ex.Message;
                    HintService.Hint("生成失败：" + ex.Message, HintType.Error);
                });
            }
            finally
            {
                ModBase.RunInUi(() => BtnGenerate.IsEnabled = true);
            }
        }, "AiCraft Generate");
    }

    /// <summary>把本地自检发现的问题交回模型修正一次，并把结果写进 notes 展示给用户。</summary>
    private static ModAiCraft.CraftResult RepairDataPack(ModAiCraft.Settings settings, string system, string userText,
        string? version, ModAiCraft.CraftResult result, Action<string> log)
    {
        var issues = ModAiCraft.ValidateDataPack(result, version);
        if (issues.Count == 0)
        {
            result.Notes.Insert(0, "✓ 已通过本地自检：pack.mcmeta、JSON、目录命名与函数引用都正常。");
            return result;
        }

        log($"自检发现 {issues.Count} 个问题，正在让 AI 修正…");
        try
        {
            var repair = new System.Text.StringBuilder();
            repair.AppendLine("【你上一次的输出存在以下问题】");
            foreach (var issue in issues) repair.AppendLine("- " + issue);
            repair.AppendLine();
            repair.AppendLine("请保持原需求不变，修正以上全部问题，并重新输出完整的 JSON（输出全部文件，不要只给差异，也不要解释）。");
            repair.AppendLine();
            repair.AppendLine(userText);
            var output = ModAiCraft.ChatAsync(settings, system, repair.ToString(), []).GetAwaiter().GetResult();
            var repaired = ModAiCraft.Parse(ModAiCraft.CraftKind.DataPack, output);
            if (!repaired.Feasible || repaired.Files.Count == 0) return result;
            var repairedIssues = ModAiCraft.ValidateDataPack(repaired, version);
            if (repairedIssues.Count < issues.Count)
            {
                result = repaired;
                issues = repairedIssues;
            }
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[AiCraft] 自动修正失败，保留首次结果", ModBase.LogLevel.Debug);
        }

        if (issues.Count == 0) result.Notes.Insert(0, "✓ 已通过本地自检：pack.mcmeta、JSON、目录命名与函数引用都正常。");
        else result.Notes.InsertRange(0, issues.Select(issue => "⚠ 自检未通过：" + issue));
        return result;
    }

    /// <summary>
    ///     AI 读源码：先发一轮「导航」请求让模型根据需求挑出想读的类，
    ///     启动器在本地反编译索引里核对并读出真实源码，作为附件并回主对话。
    ///     任何一步失败都安静降级为「不读源码」，不影响正常生成。
    /// </summary>
    private List<ModAiCraft.Attachment> FetchSourceContext(ModAiCraft.Settings settings, string userText,
        string version, Action<string> log)
    {
        try
        {
            if (!ModMcSource.IsReady(version))
            {
                log($"{version} 的反编译源码还没有生成，本次不读源码；可以先到「源码查阅」页生成后再试。");
                return [];
            }

            log("正在让 AI 挑选要阅读的源码类…");
            var navigatorUser = "【功能需求】\n" + userText +
                                $"\n\n【目标版本 {version} 的源码包（包名 → 类数量）】\n" +
                                ModAiCraft.BuildPackageDigestText(ModMcSource.PackageDigest(version)) +
                                "\n\n请按系统提示挑出对实现需求最有帮助的类，输出 JSON。";
            var output = ModAiCraft.ChatAsync(settings, ModAiCraft.SourceNavigatorPrompt(), navigatorUser, [], log)
                .GetAwaiter().GetResult();
            var names = ModAiCraft.ParseClassSelection(output);
            if (names.Count == 0)
            {
                log("AI 没有挑出需要阅读的源码类，继续按经验生成。");
                return [];
            }

            var paths = ModMcSource.ResolveClasses(ModMcSource.Index(version), names);
            if (paths.Count == 0)
            {
                log("AI 挑选的类没有在本地源码里找到，继续按经验生成。");
                return [];
            }

            _sourceClasses = paths.Select(ModMcSource.ToClassName).ToList();
            var context = ModMcSource.BuildAiContext(version, paths);
            if (context.Length == 0) return [];
            var skipped = names.Count - paths.Count;
            log($"已为 AI 准备 {paths.Count} 个类的源码" + (skipped > 0 ? $"（另有 {skipped} 个类名没匹配到本地源码，已忽略）" : "") + "…");
            return [new ModAiCraft.Attachment
            {
                Name = "minecraft-source",
                Text = "【Minecraft 反编译源码参考】以下是针对本需求挑选的类的真实源码。" +
                       "写代码时优先使用这里出现的真实类、方法与签名，不要凭记忆发明不存在的类或方法；" +
                       "需要的类不在参考里时，按目标版本的公开 API 保守实现。\n" + context
            }];
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[AiCraft] 读取源码参考失败", ModBase.LogLevel.Debug);
            log("读取源码参考失败，继续按经验生成。");
            return [];
        }
    }

    /// <summary>实例 mods 文件夹里的模组文件名（去掉扩展名）。</summary>
    private static List<string> GetInstalledModNames(McInstance? instance)
    {
        if (instance is null) return [];
        try
        {
            var mods = Path.Combine(instance.PathIndie, "mods");
            if (!Directory.Exists(mods)) return [];
            return Directory.GetFiles(mods, "*.jar").Select(Path.GetFileNameWithoutExtension).OfType<string>().Take(120).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string NormalizeModName(string name)
    {
        return new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    /// <summary>模组名与本地 jar 名做归一化比较，用来判断「这个模组已经装过了」。</summary>
    private static bool IsInstalledAlready(IReadOnlyList<string> installed, ModAiCraft.ModSpec spec)
    {
        var target = NormalizeModName(string.IsNullOrEmpty(spec.Slug) ? spec.Name : spec.Slug);
        if (target.Length < 4) return false;
        return installed.Any(name =>
        {
            var local = NormalizeModName(name);
            return local.Length >= 4 && (local.Contains(target) || target.Contains(local));
        });
    }

    private void ShowResult(ModAiCraft.CraftResult result, McInstance? instance)
    {
        _result = result;
        _foundMods = [];
        LabProgress.Text = "";
        PanResult.Visibility = Visibility.Visible;
        LabResultTitle.Text = result.DisplayName + (string.IsNullOrEmpty(result.Summary) ? "" : "　—　" + result.Summary);
        var notes = new List<string>(result.Notes);
        if (_sourceClasses.Count > 0)
            notes.Insert(0, "✓ 本次 AI 已阅读 Minecraft 反编译源码：" + string.Join("、", _sourceClasses));
        if (!result.Feasible && result.Alternative.Length > 0)
            notes.Insert(0, "这个需求不适合用「" + (result.Kind == ModAiCraft.CraftKind.Mod ? "模组" : "当前方式") + "」实现：" + result.Alternative);
        LabResultNotes.Text = notes.Count == 0 ? "" : string.Join("\n", notes.Select(note => "· " + note));
        PanDataPack.Visibility = result.Kind == ModAiCraft.CraftKind.DataPack ? Visibility.Visible : Visibility.Collapsed;
        PanMod.Visibility = result.Kind == ModAiCraft.CraftKind.Mod ? Visibility.Visible : Visibility.Collapsed;
        PanModPack.Visibility = result.Kind == ModAiCraft.CraftKind.ModPack ? Visibility.Visible : Visibility.Collapsed;

        if (result.Kind == ModAiCraft.CraftKind.DataPack && instance is not null)
        {
            ComboWorld.Items.Clear();
            foreach (var world in ModAiCraft.ListWorlds(instance))
                ComboWorld.Items.Add(new MyComboBoxItem { Content = world, Tag = world });
            if (ComboWorld.Items.Count > 0) ComboWorld.SelectedIndex = 0;
            BtnInstallDataPack.IsEnabled = ComboWorld.Items.Count > 0;
            if (ComboWorld.Items.Count == 0)
                HintService.Hint("这个实例还没有存档。先进入游戏创建一个世界，再安装数据包；也可以直接导出 zip。", HintType.Info);
        }

        if (result.Kind == ModAiCraft.CraftKind.ModPack)
        {
            var installedMods = GetInstalledModNames(instance);
            var reused = result.Mods.Where(spec => IsInstalledAlready(installedMods, spec)).Select(spec => spec.Name).ToList();
            var pending = result.Mods.Where(spec => !reused.Contains(spec.Name)).ToList();
            LabMods.Text = reused.Count > 0
                ? $"AI 推荐了 {result.Mods.Count} 个模组，其中 {reused.Count} 个已经装过（沿用），正在到 Modrinth 上确认其余模组…"
                : $"AI 推荐了 {result.Mods.Count} 个模组，正在逐个到 Modrinth 上确认是否存在…";
            var loaders = instance is null ? new List<string>() : ModGitHub.DescribeInstance(instance).Loaders;
            ModBase.RunInNewThread(() =>
            {
                var (found, missing) = ModAiCraft.ResolveModsAsync(pending, loaders,
                    line => ModBase.RunInUi(() => LabMods.Text = line)).GetAwaiter().GetResult();
                _foundMods = found;
                ModBase.RunInUi(() =>
                {
                    var lines = result.Mods.Select(mod =>
                    {
                        var status = reused.Contains(mod.Name) ? "　（沿用已安装）"
                            : missing.Contains(mod.Name) ? "　（未找到，需手动安装）"
                            : "　（将安装）";
                        return "· " + mod.Name + (string.IsNullOrEmpty(mod.Reason) ? "" : " — " + mod.Reason) + status;
                    });
                    if (missing.Count > 0) lines = lines.Append($"共有 {missing.Count} 个没有在 Modrinth 上找到，已跳过。");
                    LabMods.Text = string.Join("\n", lines);
                    BtnInstallModPack.IsEnabled = found.Count > 0;
                    HintService.Hint(found.Count > 0
                            ? $"已确认 {found.Count} 个模组可以安装。"
                            : reused.Count > 0 ? "清单里的模组都已经在实例里了。" : "没有可以自动安装的模组。",
                        found.Count > 0 ? HintType.Success : HintType.Info);
                });
            }, "AiCraft Resolve");
        }
    }

    #endregion

    #region 落地

    private void BtnInstallDataPack_Click(object sender, ModBase.RouteEventArgs e)
    {
        if (_result is null || GetSelectedInstance() is not { } instance) return;
        var world = (ComboWorld.SelectedItem as MyComboBoxItem)?.Content?.ToString();
        if (string.IsNullOrEmpty(world)) return;
        try
        {
            var folder = Path.Combine(ModAiCraft.DataPackFolder(instance, world), _result.Name);
            if (Directory.Exists(folder) &&
                ModMain.MyMsgBox($"存档「{world}」里已经有同名数据包 {_result.Name}。\n\n覆盖会先删掉旧文件再写入新生成的内容，是否继续？",
                    "覆盖数据包", "覆盖", "取消") != 1) return;
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            var count = ModAiCraft.WriteFiles(folder, _result.Files);
            _dataPackFolder = folder;
            LabProgress.Text = $"已把 {count} 个文件写入存档「{world}」。进入该存档后执行 /reload 即可生效。";
            HintService.Hint($"数据包已安装到存档「{world}」，进入游戏后执行 /reload。", HintType.Success);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[AiCraft] 写入数据包失败", ModBase.LogLevel.Hint);
            HintService.Hint("写入失败：" + ex.Message, HintType.Error);
        }
    }

    private void BtnExportDataPack_Click(object sender, ModBase.RouteEventArgs e)
    {
        if (_result is null) return;
        var path = SystemDialogs.SelectSaveFile("导出数据包", _result.Name + ".zip", "数据包压缩文件|*.zip");
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var temp = Path.Combine(Path.GetTempPath(), "pcl-aicraft-" + Guid.NewGuid().ToString("N"), _result.Name);
            ModAiCraft.WriteFiles(temp, _result.Files);
            ModAiCraft.WriteZip(temp, path);
            HintService.Hint("已导出：" + path, HintType.Success);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[AiCraft] 导出数据包失败", ModBase.LogLevel.Hint);
            HintService.Hint("导出失败：" + ex.Message, HintType.Error);
        }
    }

    private void BtnWriteMod_Click(object sender, ModBase.RouteEventArgs e)
    {
        if (_result is null) return;
        try
        {
            _modProjectFolder = Path.Combine(ModBase.exePath, "PCL", "AiCraft", "projects", _result.Name);
            var count = ModAiCraft.WriteFiles(_modProjectFolder, _result.Files);
            BtnOpenMod.IsEnabled = true;
            LabProgress.Text = $"已写入 {count} 个文件到 {_modProjectFolder}。用 IDEA 或 VS Code 打开后执行 gradlew build。";
            HintService.Hint("源码工程已生成。", HintType.Success);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[AiCraft] 写入模组工程失败", ModBase.LogLevel.Hint);
            HintService.Hint("写入失败：" + ex.Message, HintType.Error);
        }
    }

    private void BtnOpenMod_Click(object sender, ModBase.RouteEventArgs e)
    {
        if (Directory.Exists(_modProjectFolder)) ModBase.OpenExplorer(_modProjectFolder + @"\");
    }

    private void BtnInstallModPack_Click(object sender, ModBase.RouteEventArgs e)
    {
        if (_result is null || GetSelectedInstance() is not { } instance) return;
        if (_foundMods.Count == 0)
        {
            HintService.Hint("没有可以自动安装的模组。", HintType.Warning);
            return;
        }

        ModFavInstaller.InstallToInstance(_foundMods, instance);
    }

    #endregion

    #region 模型设置

    private const string CustomHint =
        "填写任意 OpenAI 兼容的服务：接口地址形如 https://api.deepseek.com/v1，模型例如 deepseek-chat。密钥在本机加密保存，不会上传。";

    private const string DshHint =
        "DSH（DeepSeek Harness）自带一个 OpenAI 兼容的本地网关，配合 dsh-freetoken 等插件可以使用免费额度。" +
        "点「检测本机 DSH 网关」会自动读取 DSH 的端口与密钥并列出可用模型；也可以手动填写它的地址与密钥。" +
        "免费通道有速率限制，长任务建议改用自己的 API。";

    private void Provider_Changed(object sender, ModBase.RouteEventArgs e)
    {
        if (!IsLoaded || !_settingsLoaded) return;
        ApplyProviderFields(RadioDsh.Checked);
    }

    private void ApplyProviderFields(bool dsh)
    {
        LabProviderHint.Text = dsh ? DshHint : CustomHint;
        if (!_settingsLoaded) return;
        var settings = ModAiCraft.Load();
        TextBaseUrl.Text = dsh ? settings.DshBaseUrl : settings.BaseUrl;
        ComboModel.Text = dsh ? settings.DshModel : settings.Model;
        BoxKey.Password = ModAiCraft.Unprotect(settings.EncryptedKey) ?? "";
    }

    private void LoadSettings()
    {
        var settings = ModAiCraft.Load();
        var dsh = settings.Provider == "dsh";
        RadioDsh.Checked = dsh;
        RadioCustom.Checked = !dsh;
        LabProviderHint.Text = dsh ? DshHint : CustomHint;
        TextBaseUrl.Text = dsh ? settings.DshBaseUrl : settings.BaseUrl;
        ComboModel.Text = dsh ? settings.DshModel : settings.Model;
        BoxKey.Password = ModAiCraft.Unprotect(settings.EncryptedKey) ?? "";
    }

    /// <summary>以当前界面为准组装设置，不落盘。</summary>
    private ModAiCraft.Settings CollectSettings()
    {
        var settings = ModAiCraft.Load();
        var dsh = RadioDsh.Checked;
        settings.Provider = dsh ? "dsh" : "custom";
        if (dsh)
        {
            settings.DshBaseUrl = TextBaseUrl.Text.Trim();
            settings.DshModel = ComboModel.Text.Trim();
        }
        else
        {
            settings.BaseUrl = TextBaseUrl.Text.Trim();
            settings.Model = ComboModel.Text.Trim();
        }

        settings.EncryptedKey = ModAiCraft.Protect(BoxKey.Password);
        return settings;
    }

    /// <summary>把模型列表填进可编辑下拉框；当前模型不在列表里时保留它，并额外加进选项。</summary>
    private void FillModels(IEnumerable<string> models, string? prefer = null)
    {
        var current = (prefer ?? ComboModel.Text ?? "").Trim();
        var list = models.Where(model => model.Length > 0).Distinct().ToList();
        ComboModel.Items.Clear();
        foreach (var model in list)
            ComboModel.Items.Add(new MyComboBoxItem { Content = model });
        if (current.Length > 0 && !list.Contains(current))
            ComboModel.Items.Insert(0, new MyComboBoxItem { Content = current });
        if (current.Length > 0) ComboModel.Text = current;
        else if (list.Count > 0) ComboModel.Text = list[0];
    }

    private void BtnDetectDsh_Click(object sender, ModBase.RouteEventArgs e)
    {
        BtnDetectDsh.IsEnabled = false;
        LabProviderHint.Text = "正在探测本机 DSH 网关…";
        ModBase.RunInNewThread(() =>
        {
            string message;
            var ok = false;
            try
            {
                var info = ModAiCraft.DetectDshAsync().GetAwaiter().GetResult();
                if (info is null)
                {
                    message = "没有找到正在运行的 DSH 网关。请先在 DSH 里安装并启用 openai-gateway / dsh-freetoken，再回来重试。";
                }
                else
                {
                    ok = true;
                    var preferred = info.Models.FirstOrDefault(model => model.Contains("free", StringComparison.OrdinalIgnoreCase))
                                    ?? info.Models[0];
                    ModBase.RunInUi(() =>
                    {
                        RadioDsh.Checked = true;
                        TextBaseUrl.Text = info.BaseUrl;
                        FillModels(info.Models, preferred);
                        if (!string.IsNullOrEmpty(info.Key)) BoxKey.Password = info.Key;
                    });
                    message = $"已连接 {info.BaseUrl}，共 {info.Models.Count} 个模型。已优先选择免费模型，可在模型栏里改选。";
                }
            }
            catch (Exception ex)
            {
                message = "检测失败：" + ex.Message;
            }

            ModBase.RunInUi(() =>
            {
                BtnDetectDsh.IsEnabled = true;
                LabProviderHint.Text = message;
                HintService.Hint(message, ok ? HintType.Success : HintType.Warning);
            });
        }, "AiCraft Detect DSH");
    }

    private void BtnListModels_Click(object sender, ModBase.RouteEventArgs e)
    {
        var baseUrl = TextBaseUrl.Text.Trim();
        if (baseUrl.Length == 0)
        {
            HintService.Hint("先填写接口地址。", HintType.Error);
            return;
        }

        var key = BoxKey.Password;
        BtnListModels.IsEnabled = false;
        LabProviderHint.Text = "正在获取模型列表…";
        ModBase.RunInNewThread(() =>
        {
            string message;
            var ok = false;
            try
            {
                var models = ModAiCraft.ListModelsAsync(baseUrl, key).GetAwaiter().GetResult();
                if (models.Count == 0)
                {
                    message = "服务端没有返回模型列表（有些服务不提供 /models 接口），请直接手填模型名。";
                }
                else
                {
                    ok = true;
                    ModBase.RunInUi(() => FillModels(models));
                    message = $"获取到 {models.Count} 个模型，已填入下拉框。";
                }
            }
            catch (Exception ex)
            {
                message = "获取模型列表失败：" + ex.Message;
            }

            ModBase.RunInUi(() =>
            {
                BtnListModels.IsEnabled = true;
                LabProviderHint.Text = message;
                HintService.Hint(message, ok ? HintType.Success : HintType.Warning);
            });
        }, "AiCraft List Models");
    }

    private void BtnSaveSettings_Click(object sender, ModBase.RouteEventArgs e)
    {
        ModAiCraft.Save(CollectSettings());
        HintService.Hint("模型设置已保存。", HintType.Success);
    }

    private void BtnTestSettings_Click(object sender, ModBase.RouteEventArgs e)
    {
        var settings = CollectSettings();
        BtnTestSettings.IsEnabled = false;
        LabProviderHint.Text = "正在连接模型服务…";
        ModBase.RunInNewThread(() =>
        {
            string message;
            try
            {
                var reply = ModAiCraft.ChatAsync(settings, "你是一个连通性测试助手，只回复两个字：正常。", "请回复", []).GetAwaiter().GetResult();
                message = "连接成功，模型回复：" + reply.Trim();
            }
            catch (Exception ex)
            {
                message = "连接失败：" + ex.Message;
            }

            ModBase.RunInUi(() =>
            {
                BtnTestSettings.IsEnabled = true;
                LabProviderHint.Text = message;
                HintService.Hint(message, message.StartsWith("连接成功") ? HintType.Success : HintType.Error);
            });
        }, "AiCraft Test");
    }

    #endregion
}
