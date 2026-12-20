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

    private static readonly (string Title, string Desc)[] KindTexts =
    [
        ("数据包：原版就能用的「玩法脚本」",
         "AI 会直接写出全部文件，安装到存档后执行 /reload 即可生效，不需要写代码，也不需要模组加载器。" +
         "适合：新配方、新进度、小游戏机制、定时事件、自定义掉落。"),
        ("模组：真正的新内容",
         "AI 会写出一份完整的源码工程（按实例的加载器，默认 Fabric），用 IDEA 或 VS Code 打开并执行 gradlew build 就能得到 jar。" +
         "适合：新增方块、维度、界面，或修改底层机制。注意：AI 不能替你编译，首次构建需要 JDK 17+ 并联网下载依赖。"),
        ("整合包：按需求配好的模组清单",
         "AI 负责选型并说明理由，启动器负责在 Modrinth 上逐个找到、按实例版本匹配文件并自动补全前置，然后安装。" +
         "适合：想直接开玩、不想自己挑模组。")
    ];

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
        var (title, desc) = KindTexts[(int)_kind];
        LabKindTitle.Text = title;
        LabKindDesc.Text = desc;
    }

    /// <summary>页面首次进入时没有任何切换事件，需要主动填一次说明文字。</summary>
    private void ApplyKindText()
    {
        var (title, desc) = KindTexts[(int)_kind];
        LabKindTitle.Text = title;
        LabKindDesc.Text = desc;
        ApplyKindText();
    }

    private void BuildCompareTable()
    {
        var header = (Brush)Application.Current.FindResource("ColorBrushGray3");
        var text = (Brush)Application.Current.FindResource("ColorBrush1");
        var accent = (Brush)Application.Current.FindResource("ColorBrush3");
        var titles = new[] { "", "数据包", "模组", "整合包" };
        for (var column = 0; column < 4; column++)
            GridCompare.Children.Add(new TextBlock
            {
                Text = titles[column], FontSize = 12.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 12, 8),
                Foreground = column == 0 ? header : accent
            });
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
        var installed = new List<string>();
        if (instance is not null && _kind != ModAiCraft.CraftKind.DataPack)
        {
            try
            {
                var mods = Path.Combine(instance.PathIndie, "mods");
                if (Directory.Exists(mods))
                    installed = Directory.GetFiles(mods, "*.jar").Select(Path.GetFileNameWithoutExtension).Take(80).ToList();
            }
            catch
            {
                // 读不到已安装模组不影响生成
            }
        }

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
        ModBase.RunInNewThread(() =>
        {
            try
            {
                var output = ModAiCraft.ChatAsync(settings, ModAiCraft.PromptFor(kind, version, loaders), user.ToString(), attachments,
                    line => ModBase.RunInUi(() => LabProgress.Text = line)).GetAwaiter().GetResult();
                var result = ModAiCraft.Parse(kind, output);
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

    private void ShowResult(ModAiCraft.CraftResult result, McInstance? instance)
    {
        _result = result;
        _foundMods = [];
        LabProgress.Text = "";
        PanResult.Visibility = Visibility.Visible;
        LabResultTitle.Text = result.DisplayName + (string.IsNullOrEmpty(result.Summary) ? "" : "　—　" + result.Summary);
        var notes = new List<string>(result.Notes);
        if (!result.Feasible && result.Alternative.Length > 0)
            notes.Insert(0, "这个需求不适合用「" + (_kind == ModAiCraft.CraftKind.Mod ? "模组" : "当前方式") + "」实现：" + result.Alternative);
        LabResultNotes.Text = notes.Count == 0 ? "" : string.Join("\n", notes.Select(note => "· " + note));
        PanDataPack.Visibility = _kind == ModAiCraft.CraftKind.DataPack ? Visibility.Visible : Visibility.Collapsed;
        PanMod.Visibility = _kind == ModAiCraft.CraftKind.Mod ? Visibility.Visible : Visibility.Collapsed;
        PanModPack.Visibility = _kind == ModAiCraft.CraftKind.ModPack ? Visibility.Visible : Visibility.Collapsed;

        if (_kind == ModAiCraft.CraftKind.DataPack && instance is not null)
        {
            ComboWorld.Items.Clear();
            foreach (var world in ModAiCraft.ListWorlds(instance))
                ComboWorld.Items.Add(new MyComboBoxItem { Content = world, Tag = world });
            if (ComboWorld.Items.Count > 0) ComboWorld.SelectedIndex = 0;
            BtnInstallDataPack.IsEnabled = ComboWorld.Items.Count > 0;
            if (ComboWorld.Items.Count == 0)
                HintService.Hint("这个实例还没有存档。先进入游戏创建一个世界，再安装数据包；也可以直接导出 zip。", HintType.Info);
        }

        if (_kind == ModAiCraft.CraftKind.ModPack)
        {
            LabMods.Text = $"AI 推荐了 {result.Mods.Count} 个模组，正在逐个到 Modrinth 上确认是否存在…";
            var loaders = instance is null ? new List<string>() : ModGitHub.DescribeInstance(instance).Loaders;
            ModBase.RunInNewThread(() =>
            {
                var (found, missing) = ModAiCraft.ResolveModsAsync(result.Mods, loaders,
                    line => ModBase.RunInUi(() => LabMods.Text = line)).GetAwaiter().GetResult();
                _foundMods = found;
                ModBase.RunInUi(() =>
                {
                    var lines = result.Mods.Select(mod =>
                        "· " + mod.Name + (string.IsNullOrEmpty(mod.Reason) ? "" : " — " + mod.Reason) +
                        (missing.Contains(mod.Name) ? "　（未找到，需手动安装）" : ""));
                    if (missing.Count > 0) lines = lines.Append($"共有 {missing.Count} 个没有在 Modrinth 上找到，已跳过。");
                    LabMods.Text = string.Join("\n", lines);
                    BtnInstallModPack.IsEnabled = found.Count > 0;
                    if (found.Count > 0) HintService.Hint($"已确认 {found.Count} 个模组可以安装。", HintType.Success);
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
        "接口地址与端口以 DSH 的实际监听为准；密钥留空时会自动读取 用户目录\\.dsh\\openai-gateway\\api-key。" +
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
        TextModel.Text = dsh ? settings.DshModel : settings.Model;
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
        TextModel.Text = dsh ? settings.DshModel : settings.Model;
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
            settings.DshModel = TextModel.Text.Trim();
        }
        else
        {
            settings.BaseUrl = TextBaseUrl.Text.Trim();
            settings.Model = TextModel.Text.Trim();
        }

        settings.EncryptedKey = ModAiCraft.Protect(BoxKey.Password);
        return settings;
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
