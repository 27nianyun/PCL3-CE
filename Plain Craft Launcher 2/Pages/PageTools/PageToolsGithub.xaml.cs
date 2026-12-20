using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using PCL.Core.UI;

namespace PCL;

/// <summary>GitHub 模组安装页：解析仓库、挑选资产、联动 Watt Toolkit 加速并安装到实例。</summary>
public partial class PageToolsGithub
{
    private List<ModGitHub.AssetChoice> _choices = new();
    private ModGitHub.RepoLink? _link;
    private CancellationTokenSource? _pendingBoost;

    public PageToolsGithub()
    {
        InitializeComponent();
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
        RefreshWatt();
    }

    private McInstance? GetSelectedInstance()
    {
        var item = ComboInstance.SelectedItem as MyComboBoxItem;
        return item is null
            ? null
            : SymbioTools.EnumerateAllInstances().FirstOrDefault(instance => instance.PathInstance == item.Tag?.ToString());
    }

    /// <summary>切换实例后按新版本/加载器重新排序已获取的资产，避免用旧实例的匹配结果安装。</summary>
    private void ComboInstance_Changed(object sender, SelectionChangedEventArgs e)
    {
        var link = _link;
        if (!IsLoaded || _choices.Count == 0 || link is null) return;
        var instance = GetSelectedInstance();
        var (version, loaders) = instance is null ? (null, new List<string>()) : ModGitHub.DescribeInstance(instance);
        _choices = ModGitHub.RankAssets(_choices.Select(choice => choice.Asset), version, loaders);
        RenderChoices(link, instance, version, loaders);
    }

    private void RefreshWatt()
    {
        var installed = ModGitHub.IsWattToolkitInstalled(out var exe);
        var accelerating = ModGitHub.IsWattToolkitAccelerating();
        LabWatt.Text = !installed
            ? "状态：未检测到 Watt Toolkit。可以点右侧按钮前往官网下载，安装后勾选 GitHub 加速即可。"
            : accelerating
                ? "状态：Watt Toolkit 加速已开启，GitHub 请求将自动走加速。"
                : "状态：已安装 Watt Toolkit，但加速未开启。点「启动 Watt Toolkit」，在它的「网络加速」里勾选 GitHub 并点击「一键加速」。";
        BtnWattLaunch.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        if (installed && !string.IsNullOrEmpty(exe)) BtnWattLaunch.ToolTip = exe;
    }

    private void BtnWattRefresh_Click(object sender, ModBase.RouteEventArgs e) => RefreshWatt();

    private void BtnWattLaunch_Click(object sender, ModBase.RouteEventArgs e)
    {
        if (!ModGitHub.IsWattToolkitInstalled(out var exe))
        {
            HintService.Hint("没有找到 Watt Toolkit，请先安装。", HintType.Warning);
            return;
        }

        if (!ModGitHub.StartWattToolkit(exe))
        {
            HintService.Hint("启动失败，请手动打开 Watt Toolkit。", HintType.Error);
            return;
        }

        HintService.Hint("已启动 Watt Toolkit，请在它的「网络加速」中开启 GitHub 加速。", HintType.Info);
        _pendingBoost?.Cancel();
        _pendingBoost = new CancellationTokenSource();
        var token = _pendingBoost.Token;
        ModBase.RunInNewThread(async () =>
        {
            var ok = await ModGitHub.WaitForAccelerationAsync(token);
            if (token.IsCancellationRequested) return;
            ModBase.RunInUi(() =>
            {
                RefreshWatt();
                HintService.Hint(ok ? "加速已生效。" : "等待加速超时，下载时会改走镜像。", ok ? HintType.Success : HintType.Warning);
            });
        }, "Watt Toolkit Wait");
    }

    private void BtnWattSite_Click(object sender, ModBase.RouteEventArgs e)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(ModGitHub.WattToolkitUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[GitHub] 打开 Watt Toolkit 官网失败", ModBase.LogLevel.Hint);
        }
    }

    /// <summary>自动加速：已装 Watt Toolkit 但没开时，询问并等待它开启。</summary>
    private bool EnsureBoostAsync()
    {
        if (CheckAutoBoost.Checked != true) return true;
        if (ModGitHub.IsWattToolkitAccelerating()) return true;
        if (!ModGitHub.IsWattToolkitInstalled(out var exe)) return true;

        var choice = ModBase.RunInUiWait(() => ModMain.MyMsgBox(
            "检测到已安装 Watt Toolkit，但还没有开启加速。\n是否现在启动它？启动后请在 Watt Toolkit 中点击「一键加速」，这里会自动等待加速生效（最长 45 秒）。\n\n选择「跳过」则直接使用镜像下载。",
            "自动加速", "启动并等待", "跳过"));
        if (choice != 1) return true;
        ModBase.RunInUi(() => LabStatus.Text = "正在等待 Watt Toolkit 加速生效…");
        if (!ModGitHub.StartWattToolkit(exe)) return true;
        var waited = ModGitHub.WaitForAccelerationAsync().GetAwaiter().GetResult();
        ModBase.RunInUi(RefreshWatt);
        return true;
    }

    private void BtnFetch_Click(object sender, ModBase.RouteEventArgs e)
    {
        var link = ModGitHub.Parse(TextRepo.Text);
        if (link is null)
        {
            HintService.Hint("请输入有效的 GitHub 链接，或「所有者/仓库名」。", HintType.Error);
            return;
        }

        _link = link;
        LabRepoLink.Text = link.Url;
        PanRepoLinks.Visibility = Visibility.Visible;
        BtnOpenReleases.IsEnabled = true;

        var instance = GetSelectedInstance();
        BtnFetch.IsEnabled = false;
        PanAssets.Children.Clear();
        _choices = [];
        BtnInstall.IsEnabled = false;
        LabJarInfo.Text = "";
        LabStatus.Text = $"正在获取 {link.DisplayName} 的 Release…";
        ModBase.RunInNewThread(async () =>
        {
            try
            {
                EnsureBoostAsync();
                var description = instance is null ? (null, new List<string>()) : ModGitHub.DescribeInstance(instance);
                var assets = await ModGitHub.GetAssetsAsync(link);
                if (!string.IsNullOrEmpty(link.AssetName))
                    assets = assets.Where(asset => asset.Name == link.AssetName || asset.Url == link.AssetName).ToList();
                _choices = ModGitHub.RankAssets(assets, description.Item1, description.Item2);

                // 最近 50 个 Release 都不适配旧版本实例时，继续往后翻页找，最多看 150 个
                for (var page = 2; page <= 3 && _choices.Count > 0 && _choices[0].VersionConflicted; page++)
                {
                    var more = await ModGitHub.GetAssetsAsync(link, page);
                    if (more.Count == 0) break;
                    assets.AddRange(more.Where(asset => assets.All(existing => existing.Url != asset.Url)));
                    _choices = ModGitHub.RankAssets(assets, description.Item1, description.Item2);
                }
                ModBase.RunInUi(() => RenderChoices(link, instance, description.Item1, description.Item2));
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[GitHub] 解析仓库失败", ModBase.LogLevel.Debug);
                ModBase.RunInUi(() =>
                {
                    LabStatus.Text = "解析失败：" + ex.Message;
                    HintService.Hint("解析失败：" + ex.Message, HintType.Error);
                });
            }
            finally
            {
                ModBase.RunInUi(() => BtnFetch.IsEnabled = true);
            }
        }, "GitHub Fetch");
    }

    private void BtnOpenRepo_Click(object sender, ModBase.RouteEventArgs e)
    {
        var link = _link ?? ModGitHub.Parse(TextRepo.Text);
        if (link is not null) ModBase.OpenWebsite(link.Url);
    }

    private void BtnOpenReleases_Click(object sender, ModBase.RouteEventArgs e)
    {
        var link = _link ?? ModGitHub.Parse(TextRepo.Text);
        if (link is not null) ModBase.OpenWebsite(link.Url + "/releases");
    }

    private void RenderChoices(ModGitHub.RepoLink link, McInstance? instance, string? version, List<string> loaders)
    {
        if (_choices.Count == 0)
        {
            // Release 里没有 jar 是常态：很多作者只在 Modrinth / CurseForge 发布
            LabStatus.Text = $"{link.DisplayName} 的 Release 里没有附带 jar 文件。不少作者只在 Modrinth 或 CurseForge 上发布，" +
                             "可以点「到下载页搜索这个模组」，用仓库名去搜；如果作者把编译好的 jar 直接放在仓库里，" +
                             "可以点「下载源码并提取 jar」。";
            BtnSearchModrinth.Visibility = Visibility.Visible;
            return;
        }

        BtnSearchModrinth.Visibility = Visibility.Collapsed;
        var target = string.IsNullOrEmpty(version) ? "" : $"，目标 {version}" +
                                                            (loaders.Count > 0 ? " / " + string.Join("/", loaders) : "");
        var top = _choices[0];
        var fallback = !top.VersionMatched && !top.LoaderConflicted && !top.VersionConflicted;
        LabStatus.Text = $"找到 {_choices.Count} 个可安装的文件{target}。已按适配程度排序，默认选中第一个：" +
                         $"{top.Asset.Name}（{top.Verdict}）。" +
                         (fallback ? "\n没有找到明确标注适配当前实例的版本，已自动选择最新的可用 jar；安装后会再核对一次声明信息。" : "");
        foreach (var choice in _choices.Take(8))
        {
            var asset = choice.Asset;
            var published = asset.Published == DateTime.MinValue ? "" : "，" + asset.Published.ToString("yyyy-MM-dd");
            var radio = new MyRadioBox
            {
                Text = $"{asset.Name}　（{asset.SizeText}{published}）— {choice.Verdict}",
                Margin = new Thickness(0, 2, 0, 2),
                Tag = choice,
                Checked = ReferenceEquals(choice, _choices[0])
            };
            PanAssets.Children.Add(radio);
        }

        BtnInstall.IsEnabled = true;
    }

    private ModGitHub.AssetChoice? GetSelectedChoice()
    {
        return PanAssets.Children.OfType<MyRadioBox>()
            .Where(radio => radio.Checked)
            .Select(radio => radio.Tag as ModGitHub.AssetChoice)
            .FirstOrDefault() ?? _choices.FirstOrDefault();
    }

    private void BtnSearchModrinth_Click(object sender, ModBase.RouteEventArgs e)
    {
        var link = ModGitHub.Parse(TextRepo.Text);
        HintService.Hint($"已切换到模组下载页，搜索「{link?.Repo ?? "这个模组"}」即可找到 Modrinth 上的版本。", HintType.Info);
        ModMain.frmMain.PageChange(FormMain.PageType.Download, FormMain.PageSubType.DownloadMod);
    }

    private void BtnInstall_Click(object sender, ModBase.RouteEventArgs e)
    {
        var instance = GetSelectedInstance();
        if (instance is null)
        {
            HintService.Hint("请先选择要安装到的实例。", HintType.Error);
            return;
        }

        var choice = GetSelectedChoice();
        if (choice is null) return;
        var asset = choice.Asset;
        if (!instance.IsLoaded) instance.Load();
        var existing = Path.Combine(instance.PathIndie, "mods", asset.Name);
        var message = $"将把 {asset.Name} 下载到「{instance.Name}」的 mods 文件夹。";
        if (choice.LoaderConflicted || choice.VersionConflicted)
            message += "\n\n注意：这个文件标注的适配信息与实例不一致，安装后可能无法启动游戏。";
        if (File.Exists(existing)) message += "\n\nmods 里已有同名文件，将被覆盖。";
        if (ModMain.MyMsgBox(message, "安装 GitHub 模组", "安装", "取消") != 1) return;

        var useMirror = CheckAutoBoost.Checked == true && !ModGitHub.IsWattToolkitAccelerating();
        var target = ModGitHub.StartInstall(instance, ModGitHub.BuildUrls(asset.Url, useMirror), asset.Name,
            $"GitHub 模组 → {instance.Name}");
        HintService.Hint("已加入下载队列，下载完成后会自动放进 mods 文件夹。", HintType.Info);

        // 下载完成后读取 jar 里声明的版本，给出兼容性提示
        ModBase.RunInNewThread(() =>
        {
            var stable = 0;
            for (var i = 0; i < 900; i++)
            {
                Thread.Sleep(1000);
                if (!File.Exists(target)) continue;
                var length = new FileInfo(target).Length;
                if (length < 1024) continue;
                stable++;
                if (stable < 3) continue;

                var info = ModGitHub.DescribeJar(target);
                ModBase.RunInUi(() => DescribeInstalled(instance, asset.Name, info));
                return;
            }
        }, "GitHub Verify");
    }

    private void DescribeInstalled(McInstance instance, string fileName, ModGitHub.JarInfo? info)
    {
        if (info is null)
        {
            LabJarInfo.Text = $"{fileName} 已安装。未能读取它声明的适配信息，进入游戏后请留意是否正常加载。";
            return;
        }

        var (version, _) = ModGitHub.DescribeInstance(instance);
        var range = ModGitHub.ParseVersion(version ?? "");
        var compatible = range is null || string.IsNullOrEmpty(info.McRange)
            ? (bool?)null
            : ModGitHub.IsVersionInRange(info.McRange, range);
        var text = $"已安装 {info.ModId} {info.Version}（{info.Loader}，适配 Minecraft {info.McRange}）。";
        if (compatible == false) text += "它与当前实例的版本不一致，可能无法加载。";
        LabJarInfo.Text = text;
        HintService.Hint(compatible == false
                ? $"{info.ModId} 已安装，但它声明适配 {info.McRange}，与实例 {version} 不一致。"
                : $"{info.ModId} {info.Version} 已安装。",
            compatible == false ? HintType.Warning : HintType.Success);
    }

    /// <summary>仓库没有 Release 时，下载源码包并提取其中已编译的 jar。</summary>
    private void BtnSource_Click(object sender, ModBase.RouteEventArgs e)
    {
        var link = ModGitHub.Parse(TextRepo.Text);
        if (link is null)
        {
            HintService.Hint("请先填写 GitHub 仓库链接。", HintType.Error);
            return;
        }

        var instance = GetSelectedInstance();
        if (instance is null)
        {
            HintService.Hint("请先选择要安装到的实例。", HintType.Error);
            return;
        }

        BtnSource.IsEnabled = false;
        LabStatus.Text = $"正在下载 {link.DisplayName} 的源码包并查找已编译的 jar…";
        var work = Path.Combine(ModBase.exePath, "PCL", "GitHubSource");
        ModBase.RunInNewThread(() =>
        {
            string? jar = null;
            var error = "";
            try
            {
                EnsureBoostAsync();
                jar = ModGitHub.ExtractJarFromSourceAsync(link, work).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            var found = jar;
            ModBase.RunInUi(() =>
            {
                BtnSource.IsEnabled = true;
                if (found is null)
                {
                    LabStatus.Text = "源码包里没有找到已编译的模组 jar。" + (error.Length > 0 ? "（" + error + "）" : "") +
                                     "这类仓库需要自行用 Gradle 编译，暂时无法自动安装。";
                    HintService.Hint(LabStatus.Text, HintType.Warning);
                    return;
                }

                var info = ModGitHub.DescribeJar(found);
                var name = Path.GetFileName(found);
                if (ModMain.MyMsgBox($"在源码里找到 {name}" + (info is null ? "" : $"（{info.ModId} {info.Version}，适配 {info.McRange}）") +
                                     $"\n\n是否复制到「{instance.Name}」的 mods 文件夹？", "提取到实例", "安装", "取消") != 1) return;
                var target = ModGitHub.CopyIntoMods(instance, found);
                HintService.Hint($"已安装 {name}。", HintType.Success);
                LabStatus.Text = "已从源码包提取并安装：" + target;
            });
        }, "GitHub Source");
    }
}
