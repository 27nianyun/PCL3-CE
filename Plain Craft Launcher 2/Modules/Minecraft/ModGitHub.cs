using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PCL.Core.UI;
using PCL.Network;
using PCL.Network.Loaders;

namespace PCL;

/// <summary>
///     从 GitHub 仓库安装模组：
///     1. 解析仓库 / Release / 资产链接，列出所有 Release 的 jar 资产；
///     2. 按目标实例的游戏版本与加载器给资产打分，挑出最合适的一个；没有标注适配的资产时自动退回最新的 jar，
///        连 Release 都没有时下载源码包并从中提取已编译的 jar；
///     3. 与 Watt Toolkit 联动：检测安装与加速状态，按需拉起它；未加速时自动改走镜像前缀下载。
/// </summary>
public static class ModGitHub
{
    public const string WattToolkitUrl = "https://steampp.net/";

    /// <summary>未加速或直连失败时依次尝试的镜像前缀，拼在原始链接前面即可。</summary>
    private static readonly string[] Mirrors = ["https://ghproxy.net/", "https://gh-proxy.com/", "https://ghfast.top/"];

    /// <summary>这些后缀是源码、文档或开发包，不是能放进 mods 的模组。</summary>
    private static readonly string[] NonRuntimeHints = ["-sources", "-javadoc", "-api", "-dev"];

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All
        })
        { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PCL3-CE (Minecraft Launcher)");
        return client;
    }

    #region 数据结构

    /// <summary>用户输入解析出的仓库定位。</summary>
    public sealed class RepoLink
    {
        public string Owner = "";
        public string Repo = "";
        /// <summary>链接里直接指定的版本标签（可能为空）。</summary>
        public string? Tag;
        /// <summary>链接里直接指定的资产文件名（可能为空）。</summary>
        public string? AssetName;

        public string DisplayName => Owner + "/" + Repo;
        public string Url => $"https://github.com/{Owner}/{Repo}";
    }

    public sealed class ReleaseAsset
    {
        public string Name = "";
        public string Url = "";
        public long Size = -1;
        public string Tag = "";
        public string ReleaseName = "";
        public DateTime Published;
        public bool Prerelease;

        public string SizeText => Size < 0 ? "大小未知" : ModMemoryOptimize.FormatBytes(Size);
    }

    /// <summary>一个候选资产及其与目标实例的匹配情况。</summary>
    public sealed class AssetChoice
    {
        public ReleaseAsset Asset = new();
        public double Score;
        public bool VersionMatched;
        public bool LoaderMatched;
        public bool LoaderConflicted;
        public bool VersionConflicted;

        public string Verdict
        {
            get
            {
                if (LoaderConflicted) return "加载器不符，仍可尝试";
                if (VersionConflicted) return "版本不符，仍可尝试";
                if (VersionMatched && LoaderMatched) return "版本与加载器匹配";
                if (VersionMatched) return "版本匹配";
                return "未标注适配，按最新版下载";
            }
        }
    }

    /// <summary>jar 内声明的基本信息。</summary>
    public sealed class JarInfo
    {
        public string ModId = "";
        public string Version = "";
        public string McRange = "";
        public string Loader = "";
    }

    #endregion

    #region 链接解析

    private static readonly Regex LinkRegex = new(
        @"^(?:https?://)?(?:www\.)?github\.com/([^/\s#?]+)/([^/\s#?]+)(?:/([^#?]*))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ShortRegex = new(@"^([A-Za-z0-9_.\-]+)/([A-Za-z0-9_.\-]+)$", RegexOptions.Compiled);

    /// <summary>支持仓库主页、Release 页、资产直链与 owner/repo 简写。</summary>
    public static RepoLink? Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var text = input.Trim().TrimEnd('/');
        var match = LinkRegex.Match(text);
        if (match.Success)
        {
            var repo = match.Groups[2].Value;
            if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];
            var link = new RepoLink { Owner = match.Groups[1].Value, Repo = repo };
            var parts = match.Groups[3].Value.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 && parts[0].Equals("releases", StringComparison.OrdinalIgnoreCase))
            {
                if (parts[1].Equals("download", StringComparison.OrdinalIgnoreCase) && parts.Length >= 4)
                {
                    link.Tag = Uri.UnescapeDataString(parts[2]);
                    link.AssetName = Uri.UnescapeDataString(parts[^1]);
                }
                else if (parts[1].Equals("tag", StringComparison.OrdinalIgnoreCase))
                {
                    link.Tag = Uri.UnescapeDataString(parts[2]);
                }
            }
            else if (parts.Length >= 2 &&
                     (parts[0].Equals("tree", StringComparison.OrdinalIgnoreCase) || parts[0].Equals("blob", StringComparison.OrdinalIgnoreCase)))
            {
                link.Tag = Uri.UnescapeDataString(parts[1]);
            }

            return link;
        }

        var brief = ShortRegex.Match(text);
        return brief.Success
            ? new RepoLink { Owner = brief.Groups[1].Value, Repo = brief.Groups[2].Value }
            : null;
    }

    /// <summary>可选的 GitHub 访问令牌：环境变量 GITHUB_TOKEN，或启动器目录下 PCL\github_token.txt。用于提高 API 限额。</summary>
    public static string? ReadToken()
    {
        try
        {
            var env = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
            var file = Path.Combine(ModBase.exePath, "PCL", "github_token.txt");
            return File.Exists(file) ? File.ReadAllText(file).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    #endregion

    #region Watt Toolkit

    /// <summary>查找 Watt Toolkit（原 Steam++）的可执行文件。</summary>
    public static bool IsWattToolkitInstalled(out string? exePath)
    {
        exePath = null;
        try
        {
            const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
            using var machine = Registry.LocalMachine.OpenSubKey(uninstall);
            exePath = FindInUninstall(machine);
            if (exePath is not null) return true;
            using var machine32 = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
            exePath = FindInUninstall(machine32);
            if (exePath is not null) return true;
            using var user = Registry.CurrentUser.OpenSubKey(uninstall);
            exePath = FindInUninstall(user);
            if (exePath is not null) return true;

            foreach (var process in Process.GetProcessesByName("Steam++"))
            {
                try
                {
                    var path = process.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        exePath = path;
                        return true;
                    }
                }
                catch
                {
                    // 以管理员身份运行的进程读不到路径，继续用其它方式判断
                }
                finally
                {
                    process.Dispose();
                }
            }

            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam++", "Steam++.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam++", "Steam++.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Steam++", "Steam++.exe")
            };
            foreach (var candidate in candidates)
                if (File.Exists(candidate))
                {
                    exePath = candidate;
                    return true;
                }
        }
        catch
        {
            // 注册表或进程不可读时视为未安装
        }

        return false;
    }

    private static string? FindInUninstall(RegistryKey? root)
    {
        if (root is null) return null;
        foreach (var name in root.GetSubKeyNames())
        {
            using var key = root.OpenSubKey(name);
            if (key?.GetValue("DisplayName") is not string display) continue;
            if (!display.Contains("Watt Toolkit") && !display.Contains("Steam++")) continue;
            if (key.GetValue("DisplayIcon") is not string icon) continue;
            var path = icon.Split(',')[0].Trim().Trim('"');
            if (File.Exists(path)) return path;
        }

        return null;
    }

    private static readonly Regex HostsGitHubRegex = new(
        @"^\s*127\.0\.0\.1\s+.*\bgithub(?:usercontent)?\.com\b", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>Watt Toolkit 的加速方式是把 GitHub 域名指向本机反代，所以看 hosts 和加速进程即可判断。</summary>
    public static bool IsWattToolkitAccelerating()
    {
        try
        {
            using var accelerator = Process.GetProcessesByName("Steam++.Accelerator").FirstOrDefault();
            if (accelerator is not null) return true;
            var hosts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");
            return File.Exists(hosts) && HostsGitHubRegex.IsMatch(File.ReadAllText(hosts));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>拉起 Watt Toolkit；加速开关需要用户在它的界面里点「一键加速」。</summary>
    public static bool StartWattToolkit(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return false;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[GitHub] 启动 Watt Toolkit 失败", ModBase.LogLevel.Debug);
            return false;
        }
    }

    /// <summary>等待加速生效，最长约 45 秒，每秒检查一次。</summary>
    public static Task<bool> WaitForAccelerationAsync(CancellationToken token = default)
    {
        return Task.Run(() =>
        {
            for (var i = 0; i < 45; i++)
            {
                if (token.IsCancellationRequested) return false;
                if (IsWattToolkitAccelerating()) return true;
                Thread.Sleep(1000);
            }

            return false;
        }, token);
    }

    #endregion

    #region 网络请求

    private static HttpRequestMessage BuildRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!url.Contains("api.github.com")) return request;
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        var token = ReadToken();
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    /// <summary>读取文本内容；非 2xx 时抛出带状态码的异常。</summary>
    public static async Task<string> GetStringAsync(string url, CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        using var response = await Http.SendAsync(BuildRequest(url), HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)response.StatusCode}", null, response.StatusCode);
        return body;
    }

    /// <summary>为同一个文件准备多个下载地址：原始地址在前，其后是镜像。加速已开启时只用原始地址。</summary>
    public static List<string> BuildUrls(string url, bool useMirror)
    {
        var result = new List<string> { url };
        if (!useMirror || !url.Contains("github.com")) return result;
        foreach (var mirror in Mirrors)
            result.Add(mirror + url);
        return result;
    }

    #endregion

    #region 获取 Release

    /// <summary>优先走 GitHub API；被限流或网络不通时退回网页，只取最近几个版本的资产。</summary>
    public static async Task<List<ReleaseAsset>> GetAssetsAsync(RepoLink link, int page = 1, CancellationToken token = default)
    {
        var direct = false;
        if (IsWattToolkitAccelerating() || !string.IsNullOrEmpty(ReadToken())) direct = true;
        try
        {
            return await GetAssetsFromApiAsync(link, direct, page, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[GitHub] API 获取 Release 失败，改用网页解析", ModBase.LogLevel.Debug);
        }

        try
        {
            return page > 1 ? [] : await GetAssetsFromWebAsync(link, direct, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[GitHub] 网页解析 Release 失败", ModBase.LogLevel.Debug);
            throw new Exception("无法获取这个仓库的 Release。请确认链接正确、仓库不是私有的；也可以勾选「自动加速」后重试。");
        }
    }

    private static async Task<List<ReleaseAsset>> GetAssetsFromApiAsync(RepoLink link, bool direct, int page, CancellationToken token)
    {
        var url = $"https://api.github.com/repos/{link.Owner}/{link.Repo}/releases?per_page=50&page={Math.Max(1, page)}";
        List<string> candidates = direct ? [url] : [.. Mirrors.Select(mirror => mirror + url), url];
        string json = "";
        foreach (var candidate in candidates)
        {
            try
            {
                json = await GetStringAsync(candidate, token).ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, $"[GitHub] 请求失败：{candidate}", ModBase.LogLevel.Debug);
            }
        }

        if (json.Length == 0) throw new HttpRequestException("GitHub API 不可用");
        if (json.Contains("Not Found", StringComparison.Ordinal)) throw new Exception("仓库不存在，或者是私有仓库。");

        var result = new List<ReleaseAsset>();
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new HttpRequestException("GitHub API 返回了意外内容");
        foreach (var release in document.RootElement.EnumerateArray())
        {
            var tag = GetString(release, "tag_name");
            var releaseName = GetString(release, "name");
            DateTime.TryParse(GetString(release, "published_at"), out var published);
            var prerelease = release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = GetString(asset, "name");
                var download = GetString(asset, "browser_download_url");
                if (name.Length == 0 || download.Length == 0) continue;
                result.Add(new ReleaseAsset
                {
                    Name = name, Url = download, Tag = tag, ReleaseName = releaseName, Published = published, Prerelease = prerelease,
                    Size = asset.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : -1
                });
            }
        }

        return result;
    }

    private static string GetString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }

    private static readonly Regex FeedTagRegex = new(@"href=""" + Regex.Escape("https://github.com") + @"/[^""]+/releases/tag/([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex ExpandedAssetRegex = new(@"href=""(/[^""<>]+/releases/download/[^""<>]+)""", RegexOptions.Compiled);

    /// <summary>不经 API：先读 releases.atom 拿到最近的标签，再逐个读取展开的资产列表。</summary>
    private static async Task<List<ReleaseAsset>> GetAssetsFromWebAsync(RepoLink link, bool direct, CancellationToken token)
    {
        var assets = new List<ReleaseAsset>();
        var feedUrl = link.Url + "/releases.atom";
        List<string> feedCandidates = direct ? [feedUrl] : [.. Mirrors.Select(mirror => mirror + feedUrl), feedUrl];
        var feed = "";
        foreach (var candidate in feedCandidates)
        {
            try
            {
                feed = await GetStringAsync(candidate, token).ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, $"[GitHub] 读取 Release 订阅失败：{candidate}", ModBase.LogLevel.Debug);
            }
        }

        if (feed.Length == 0) throw new HttpRequestException("无法访问 GitHub");
        var tags = FeedTagRegex.Matches(feed)
            .Select(match => Uri.UnescapeDataString(match.Groups[1].Value))
            .Where(tag => tag.Length > 0)
            .Distinct()
            .Take(6)
            .ToList();
        if (tags.Count == 0) throw new Exception("这个仓库没有任何 Release，可以改用「下载源码并提取 jar」。");

        foreach (var tag in tags)
        {
            token.ThrowIfCancellationRequested();
            var pageUrl = $"{link.Url}/releases/expanded_assets/{Uri.EscapeDataString(tag)}";
            List<string> pageCandidates = direct ? [pageUrl] : [.. Mirrors.Select(mirror => mirror + pageUrl), pageUrl];
            var page = "";
            foreach (var candidate in pageCandidates)
            {
                try
                {
                    page = await GetStringAsync(candidate, token).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex)
                {
                    ModBase.Log(ex, $"[GitHub] 读取 {tag} 的资产列表失败", ModBase.LogLevel.Debug);
                }
            }

            if (page.Length == 0) continue;
            foreach (Match match in ExpandedAssetRegex.Matches(page))
            {
                var path = Uri.UnescapeDataString(match.Groups[1].Value);
                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 7) continue;
                var name = string.Join('/', parts.Skip(6));
                if (name.Length == 0) continue;
                var download = "https://github.com" + path;
                if (assets.Any(asset => asset.Url == download)) continue;
                assets.Add(new ReleaseAsset { Name = name, Url = download, Tag = tag, ReleaseName = tag });
            }
        }

        return assets;
    }

    /// <summary>仓库没有 Release 时，下载源码包，从中提取已编译的模组 jar。返回提取出的 jar 路径。</summary>
    public static async Task<string?> ExtractJarFromSourceAsync(RepoLink link, string workFolder, CancellationToken token = default)
    {
        Directory.CreateDirectory(workFolder);
        var useMirror = !IsWattToolkitAccelerating();
        var source = string.IsNullOrEmpty(link.Tag)
            ? $"https://api.github.com/repos/{link.Owner}/{link.Repo}/zipball"
            : $"https://github.com/{link.Owner}/{link.Repo}/archive/refs/tags/{link.Tag}.zip";
        var zipPath = Path.Combine(workFolder, "source.zip");
        var lastError = "";
        foreach (var url in BuildUrls(source, useMirror))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(180));
                using var response = await Http.SendAsync(BuildRequest(url), HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    lastError = $"HTTP {(int)response.StatusCode}";
                    continue;
                }

                await using (var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
                await using (var file = File.Create(zipPath))
                    await stream.CopyToAsync(file, timeout.Token).ConfigureAwait(false);
                lastError = "";
                break;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        if (lastError.Length > 0)
        {
            HintService.Hint("源码包下载失败：" + lastError, HintType.Error);
            return null;
        }

        try
        {
            return PickJarFromZip(zipPath, workFolder);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[GitHub] 解析源码包失败", ModBase.LogLevel.Hint);
            HintService.Hint("源码包无法解析：" + ex.Message, HintType.Error);
            return null;
        }
    }

    private static string? PickJarFromZip(string zipPath, string workFolder)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var candidates = archive.Entries
            .Where(entry => entry.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            .Where(entry => !NonRuntimeHints.Any(hint => entry.Name.Contains(hint, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(entry => entry.Length)
            .ToList();
        var folder = Path.Combine(workFolder, "extracted");
        foreach (var entry in candidates)
        {
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, Path.GetFileName(entry.Name));
            entry.ExtractToFile(target, true);
            if (DescribeJar(target) is not null) return target;
        }

        return null;
    }

    #endregion

    #region jar 信息与兼容性

    /// <summary>读取 jar 里 fabric.mod.json / mods.toml / neoforge.mods.toml / quilt.mod.json 声明的信息；不是模组时返回 null。</summary>
    public static JarInfo? DescribeJar(string jarPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(jarPath);
            ZipArchiveEntry? Entry(string name) =>
                archive.GetEntry(name) ?? archive.Entries.FirstOrDefault(entry => entry.FullName.EndsWith("/" + name, StringComparison.Ordinal));

            var fabric = Entry("fabric.mod.json");
            if (fabric is not null)
            {
                using var stream = fabric.Open();
                using var json = JsonDocument.Parse(stream);
                var root = json.RootElement;
                return new JarInfo
                {
                    Loader = "Fabric",
                    ModId = GetString(root, "id"),
                    Version = GetString(root, "version"),
                    McRange = root.TryGetProperty("depends", out var depends) ? GetString(depends, "minecraft") : ""
                };
            }

            var quilt = Entry("quilt.mod.json");
            if (quilt is not null)
            {
                using var stream = quilt.Open();
                using var json = JsonDocument.Parse(stream);
                var loader = json.RootElement.TryGetProperty("quilt_loader", out var quiltLoader) ? quiltLoader : default;
                return new JarInfo
                {
                    Loader = "Quilt",
                    ModId = GetString(loader, "id"),
                    Version = GetString(loader, "version"),
                    McRange = loader.ValueKind == JsonValueKind.Object && loader.TryGetProperty("depends", out var depends)
                        ? GetString(depends, "minecraft")
                        : ""
                };
            }

            var toml = Entry("META-INF/neoforge.mods.toml");
            var loaderName = "NeoForge";
            if (toml is null)
            {
                toml = Entry("META-INF/mods.toml");
                loaderName = "Forge";
            }

            if (toml is null) return null;
            string text;
            using (var reader = new StreamReader(toml.Open()))
                text = reader.ReadToEnd();
            return new JarInfo
            {
                Loader = loaderName,
                ModId = Regex.Match(text, @"modId\s*=\s*""([^""]+)""").Groups[1].Value,
                Version = Regex.Match(text, @"(?m)^\s*version\s*=\s*""([^""]+)""").Groups[1].Value,
                McRange = FindTomlMinecraftRange(text)
            };
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[GitHub] 读取 jar 信息失败：{jarPath}", ModBase.LogLevel.Debug);
            return null;
        }
    }

    private static string FindTomlMinecraftRange(string text)
    {
        var blocks = Regex.Split(text, @"(?=\[\[dependencies\.[^\]]+\]\])");
        foreach (var block in blocks)
        {
            if (!block.Contains("modId=\"minecraft\"", StringComparison.Ordinal) &&
                !block.Contains("modId='minecraft'", StringComparison.Ordinal)) continue;
            var range = Regex.Match(block, @"versionRange\s*=\s*[""']([^""']+)[""']");
            if (range.Success) return range.Groups[1].Value;
        }

        return "";
    }

    /// <summary>粗略判断 jar 声明的游戏版本范围是否包含目标版本；判断不了时返回 null。</summary>
    public static bool? IsVersionInRange(string range, Version target)
    {
        if (string.IsNullOrWhiteSpace(range) || range is "*" or ">=0" or "[0,)") return true;
        var cleaned = range.Trim();
        var interval = Regex.Match(cleaned, @"^([\[\(])\s*([\d.]*)\s*,\s*([\d.]*)\s*([\]\)])$");
        if (interval.Success)
        {
            var lower = interval.Groups[2].Value;
            var upper = interval.Groups[3].Value;
            if (lower.Length > 0 && Version.TryParse(lower, out var low))
                if (target < low || (target == low && interval.Groups[1].Value == "(")) return false;
            if (upper.Length > 0 && Version.TryParse(upper, out var high))
                if (target > high || (target == high && interval.Groups[4].Value == ")")) return false;
            return true;
        }

        var wildcard = Regex.Match(cleaned, @"^(\d+)\.(\d+)(?:\.x|\.\*)?$");
        if (wildcard.Success)
            return target.Major == int.Parse(wildcard.Groups[1].Value) && target.Minor == int.Parse(wildcard.Groups[2].Value);

        var evaluated = false;
        foreach (var part in cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var op = Regex.Match(part, @"^(>=|<=|>|<|=)\s*([\d.]+)$");
            if (!op.Success || !Version.TryParse(op.Groups[2].Value, out var bound)) continue;
            evaluated = true;
            var result = op.Groups[1].Value switch
            {
                ">=" => target >= bound,
                "<=" => target <= bound,
                ">" => target > bound,
                "<" => target < bound,
                _ => target == bound
            };
            if (!result) return false;
        }

        // 每一条比较都成立才算兼容；一条都没读懂则无法判断
        return evaluated ? true : null;
    }

    #endregion

    #region 版本匹配

    private static readonly Regex VersionTokenRegex = new(@"(?<![\d.])(\d{1,2})\.(\d{1,2})(?:\.(\d{1,2}))?(?!\.?\d)", RegexOptions.Compiled);

    /// <summary>找出一段文字里像 Minecraft 版本的数字段。</summary>
    public static List<Version> FindMcVersions(string text)
    {
        var result = new List<Version>();
        foreach (Match match in VersionTokenRegex.Matches(text))
        {
            var major = int.Parse(match.Groups[1].Value);
            var minor = int.Parse(match.Groups[2].Value);
            var looksLikeMinecraft = (major == 1 && minor is >= 6 and <= 25) || (major is >= 20 and <= 40 && minor >= 1);
            if (!looksLikeMinecraft) continue;
            var version = match.Groups[3].Success
                ? new Version(major, minor, int.Parse(match.Groups[3].Value))
                : new Version(major, minor);
            if (!result.Contains(version)) result.Add(version);
        }

        return result;
    }

    public static Version? ParseVersion(string? text)
    {
        var match = VersionTokenRegex.Match(text ?? "");
        if (!match.Success) return null;
        return match.Groups[3].Success
            ? new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value))
            : new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
    }

    /// <summary>从文件名里认出标注的加载器。NeoForge 里含 forge，需要先排除。</summary>
    public static List<string> FindLoaders(string text)
    {
        var lower = text.ToLowerInvariant();
        var loaders = new List<string>();
        var withoutNeo = lower.Replace("neoforge", " ").Replace("neo-forge", " ");
        if (withoutNeo != lower) loaders.Add("NeoForge");
        if (withoutNeo.Contains("forge")) loaders.Add("Forge");
        if (lower.Contains("fabric")) loaders.Add("Fabric");
        if (lower.Contains("quilt")) loaders.Add("Quilt");
        if (lower.Contains("liteloader") || lower.Contains("lite loader")) loaders.Add("LiteLoader");
        return loaders;
    }

    /// <summary>
    ///     给每个 jar 资产打分：版本与加载器都对上最高；标注了其它版本或加载器则降权；完全没标注的排在中间，
    ///     保证「没有合适的版本」时也会自动挑出最新的可用 jar。
    /// </summary>
    public static List<AssetChoice> RankAssets(IEnumerable<ReleaseAsset> assets, string? mcVersion, IEnumerable<string> instanceLoaders)
    {
        var target = ParseVersion(mcVersion);
        var loaders = instanceLoaders.ToList();
        var choices = new List<AssetChoice>();
        var ordered = assets.OrderByDescending(asset => asset.Published).ToList();
        for (var index = 0; index < ordered.Count; index++)
        {
            var asset = ordered[index];
            if (!asset.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
            var choice = new AssetChoice { Asset = asset };
            var text = asset.Name + " " + asset.ReleaseName + " " + asset.Tag;
            var score = 0d;

            foreach (var hint in NonRuntimeHints)
                if (asset.Name.Contains(hint, StringComparison.OrdinalIgnoreCase))
                    score -= 8;
            if (asset.Prerelease) score -= 1.5;
            if (asset.Name.Contains("SNAPSHOT", StringComparison.OrdinalIgnoreCase)) score -= 2;

            var declared = FindMcVersions(text);
            if (target is not null && declared.Count > 0)
            {
                if (declared.Any(version => version.Major == target.Major && version.Minor == target.Minor &&
                                             (version.Build < 0 || target.Build < 0 || version.Build == target.Build)))
                {
                    choice.VersionMatched = true;
                    score += 6;
                }
                else if (declared.Any(version => version.Major == target.Major && version.Minor == target.Minor))
                {
                    score += 2;
                }
                else
                {
                    choice.VersionConflicted = true;
                    score -= 3;
                }
            }

            var assetLoaders = FindLoaders(asset.Name);
            if (loaders.Count > 0 && assetLoaders.Count > 0)
            {
                if (assetLoaders.Any(loaders.Contains))
                {
                    choice.LoaderMatched = true;
                    score += 4;
                }
                else
                {
                    choice.LoaderConflicted = true;
                    score -= 6;
                }
            }
            else if (loaders.Count > 0 || assetLoaders.Count == 0)
            {
                // 有一方没标注，按通用处理
                choice.LoaderMatched = true;
            }

            // 越靠前越新，略微偏好新版本
            score += Math.Max(0, 6 - index) * 0.1;
            choice.Score = score;
            choices.Add(choice);
        }

        return choices.OrderByDescending(choice => choice.Score).ToList();
    }

    /// <summary>读取实例的游戏版本与加载器名称，供匹配使用。</summary>
    public static (string? Version, List<string> Loaders) DescribeInstance(McInstance instance)
    {
        if (!instance.IsLoaded) instance.Load();
        var info = instance.Info;
        var loaders = new List<string>();
        if (info?.HasFabric == true || info?.HasLegacyFabric == true) loaders.Add("Fabric");
        if (info?.HasForge == true || info?.HasCleanroom == true) loaders.Add("Forge");
        if (info?.HasNeoForge == true) loaders.Add("NeoForge");
        if (info?.HasQuilt == true) loaders.Add("Quilt");
        if (info?.HasLiteLoader == true) loaders.Add("LiteLoader");
        return (info?.VanillaName, loaders);
    }

    #endregion

    #region 安装

    /// <summary>把文件下载到实例的 mods 目录，复用任务栏下载器显示进度。返回目标路径。</summary>
    public static string StartInstall(McInstance instance, IReadOnlyList<string> urls, string fileName, string title)
    {
        if (!instance.IsLoaded) instance.Load();
        var modsFolder = Path.Combine(instance.PathIndie, "mods");
        Directory.CreateDirectory(modsFolder);
        var target = Path.Combine(modsFolder, Path.GetFileName(fileName));
        var file = new DownloadFile(urls, target, new ModBase.FileChecker(minSize: 1024L), true);
        var loader = new ModLoader.LoaderCombo<int>(title,
            new List<ModLoader.LoaderBase>
            {
                new LoaderDownload(title, new List<DownloadFile> { file }) { ProgressWeight = 10, block = true }
            })
        {
            OnStateChanged = ModDownloadLib.LoaderStateChangedHintOnly
        };
        ModBase.RunInUi(() =>
        {
            loader.Start(1);
            ModLoader.LoaderTaskbarAdd(loader);
            ModMain.frmMain.BtnExtraDownload.ShowRefresh();
        });
        return target;
    }

    /// <summary>把本地已有的 jar 复制进实例的 mods 目录。</summary>
    public static string CopyIntoMods(McInstance instance, string sourceJar)
    {
        if (!instance.IsLoaded) instance.Load();
        var modsFolder = Path.Combine(instance.PathIndie, "mods");
        Directory.CreateDirectory(modsFolder);
        var target = Path.Combine(modsFolder, Path.GetFileName(sourceJar));
        File.Copy(sourceJar, target, true);
        return target;
    }

    #endregion
}
