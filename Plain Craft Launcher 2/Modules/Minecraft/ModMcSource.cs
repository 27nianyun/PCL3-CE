using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using PCL.Core.UI;

namespace PCL;

/// <summary>
///     在本机生成并浏览 Minecraft 的源代码。
///     使用开源工具 MinecraftDecompiler：它从 Mojang 官方服务器下载对应版本的客户端与官方混淆映射，
///     在用户本机完成去混淆与反编译，结果只保存在本地，不对外分发。
/// </summary>
public static class ModMcSource
{
    public const string ToolVersion = "3.3.2";
    public const string ToolUrl =
        "https://github.com/MaxPixelStudios/MinecraftDecompiler/releases/download/v3.3.2/MinecraftDecompiler.jar";

    /// <summary>不下载任何东西也能看源码的在线站点（在浏览器里本地反编译）。</summary>
    public const string OnlineViewerUrl = "https://mcsrc.dev/";

    /// <summary>直接打开指定版本的源码浏览器；版本号非法时退回站点首页。</summary>
    public static string OnlineViewerFor(string? version)
    {
        return IsVersionValid(version)
            ? OnlineViewerUrl + "1/" + Uri.EscapeDataString(version!.Trim()) + "/"
            : OnlineViewerUrl;
    }

    private static readonly Regex VersionRegex = new(@"^[A-Za-z0-9._\-]{1,32}$", RegexOptions.Compiled);

    public static string Root => Path.Combine(ModBase.exePath, "PCL", "McSource");

    public static string ToolPath => Path.Combine(Root, "MinecraftDecompiler.jar");

    /// <summary>某个版本的源码目录。目录存在且含有 .java 文件即视为生成完成。</summary>
    public static string SourceFolder(string version)
    {
        return Path.Combine(Root, version + "-src");
    }

    public static bool IsVersionValid(string? version)
    {
        return !string.IsNullOrWhiteSpace(version) && VersionRegex.IsMatch(version);
    }

    public static bool IsReady(string version)
    {
        try
        {
            var folder = SourceFolder(version);
            return Directory.Exists(folder) &&
                   Directory.EnumerateFiles(folder, "*.java", SearchOption.AllDirectories).Take(1).Any();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>已经生成好源码的版本。</summary>
    public static List<string> ListReadyVersions()
    {
        try
        {
            if (!Directory.Exists(Root)) return [];
            return Directory.GetDirectories(Root)
                .Where(path => path.EndsWith("-src", StringComparison.Ordinal))
                .Select(path => Path.GetFileName(path)[..^4])
                .Where(IsReady)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>确保反编译工具已经下载到本地。</summary>
    public static async Task EnsureToolAsync(CancellationToken token = default)
    {
        Directory.CreateDirectory(Root);
        if (File.Exists(ToolPath) && new FileInfo(ToolPath).Length > 1_000_000) return;
        var useMirror = !ModGitHub.IsWattToolkitAccelerating();
        Exception? last = null;
        foreach (var url in ModGitHub.BuildUrls(ToolUrl, useMirror))
        {
            try
            {
                var bytes = await DownloadBytesAsync(url, token).ConfigureAwait(false);
                if (bytes.Length < 1_000_000) throw new Exception("下载到的文件不完整");
                await File.WriteAllBytesAsync(ToolPath, bytes, token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                ModBase.Log(ex, $"[McSource] 下载反编译工具失败：{url}", ModBase.LogLevel.Debug);
            }
        }

        throw new Exception("反编译工具下载失败，请检查网络或开启加速后重试。" + (last is null ? "" : "（" + last.Message + "）"));
    }

    private static async Task<byte[]> DownloadBytesAsync(string url, CancellationToken token)
    {
        using var client = new System.Net.Http.HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PCL3-CE (Minecraft Launcher)");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(180));
        return await client.GetByteArrayAsync(url, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>找一个 Java 17 或更高的运行环境；反编译工具要求 Java 17+。</summary>
    public static string? FindJava17()
    {
        try
        {
            var entries = ModJava.Javas.SelectSuitableJavaAsync(new Version(17, 0), null).GetAwaiter().GetResult();
            var path = entries.Length > 0 ? entries[0].Installation.JavaExePath : null;
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[McSource] 启动器未找到 Java 17+", ModBase.LogLevel.Debug);
        }

        var candidates = new List<string>();
        var home = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrEmpty(home)) candidates.Add(Path.Combine(home, "bin", "java.exe"));
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            candidates.Add(Path.Combine(folder.Trim(), "java.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    ///     启动反编译。输出目录若已有残留会先清掉，避免把半成品当成完成品。
    ///     返回已启动的进程，调用方订阅 OutputDataReceived / Exited 即可。
    /// </summary>
    public static Process StartDecompile(string javaPath, string version, string mappedJar, string sourceFolder)
    {
        if (!IsVersionValid(version)) throw new Exception("版本号格式不正确");
        Directory.CreateDirectory(Path.GetDirectoryName(mappedJar)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sourceFolder)!);
        if (Directory.Exists(sourceFolder)) Directory.Delete(sourceFolder, true);

        var start = new ProcessStartInfo
        {
            FileName = javaPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Root
        };
        foreach (var arg in new[]
                 {
                     "-Dfile.encoding=UTF-8", "-jar", ToolPath, "--version", version, "--side", "CLIENT",
                     "--decompile", "--output", mappedJar, "--decompiled-output", sourceFolder
                 })
            start.ArgumentList.Add(arg);

        return new Process { StartInfo = start, EnableRaisingEvents = true };
    }

    #region 浏览

    /// <summary>列出全部源码文件的相对路径（统一用 / 分隔，便于转成类名）。</summary>
    public static List<string> Index(string version)
    {
        var folder = SourceFolder(version);
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "*.java", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string ToClassName(string relativePath)
    {
        return relativePath.EndsWith(".java", StringComparison.Ordinal)
            ? relativePath[..^5]
            : relativePath;
    }

    /// <summary>按类名搜索：简单名完全相同最靠前，其次前缀、包含，最后是包路径里包含。</summary>
    public static List<string> Search(IEnumerable<string> index, string? query, int limit = 300)
    {
        var list = index.ToList();
        if (string.IsNullOrWhiteSpace(query)) return list.Take(limit).ToList();
        var lower = query.Trim().ToLowerInvariant().Replace('.', '/');
        return list
            .Select(path =>
            {
                var name = path[(path.LastIndexOf('/') + 1)..];
                var rank = name.Equals(lower, StringComparison.OrdinalIgnoreCase) ? 0
                    : name.StartsWith(lower, StringComparison.OrdinalIgnoreCase) ? 1
                    : name.Contains(lower, StringComparison.OrdinalIgnoreCase) ? 2
                    : path.Contains(lower, StringComparison.OrdinalIgnoreCase) ? 3
                    : int.MaxValue;
                return (path, rank);
            })
            .Where(item => item.rank != int.MaxValue)
            .OrderBy(item => item.rank).ThenBy(item => item.path, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.path)
            .Take(limit)
            .ToList();
    }

    /// <summary>读取一份源码；拒绝越出源码目录的路径。</summary>
    public static string? ReadSource(string version, string relativePath)
    {
        var folder = Path.GetFullPath(SourceFolder(version));
        var path = Path.GetFullPath(Path.Combine(folder, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
        return File.ReadAllText(path);
    }

    /// <summary>源码里的类总数，用于界面展示。</summary>
    public static int CountClasses(string version)
    {
        try
        {
            return Directory.EnumerateFiles(SourceFolder(version), "*.java", SearchOption.AllDirectories).Count();
        }
        catch
        {
            return 0;
        }
    }

    #endregion

    #region 给 AI 读

    /// <summary>包摘要：包名 → 类数量，按数量倒序。用来让 AI 自己挑要看的包。</summary>
    public static List<(string Package, int Count)> PackageDigest(string version)
    {
        var folder = SourceFolder(version);
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "*.java", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/'))
            .Select(path =>
            {
                var index = path.LastIndexOf('/');
                return index < 0 ? "(default)" : path[..index];
            })
            .GroupBy(package => package)
            .OrderByDescending(group => group.Count())
            .Select(group => (group.Key, group.Count()))
            .ToList();
    }

    /// <summary>
    ///     把 AI 给出的类名解析成本地源码路径。支持点号或斜杠分隔、可带 .java 后缀；
    ///     全限定名找不到时退回按简单类名匹配，包前缀一致者优先。
    /// </summary>
    public static List<string> ResolveClasses(IReadOnlyList<string> index, IEnumerable<string> classNames, int limit = 10)
    {
        var result = new List<string>();
        var byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in index)
        {
            var name = path[(path.LastIndexOf('/') + 1)..];
            if (!name.EndsWith(".java", StringComparison.OrdinalIgnoreCase)) continue;
            name = name[..^5];
            if (!byName.TryGetValue(name, out var list)) byName[name] = list = [];
            list.Add(path);
        }

        foreach (var className in classNames)
        {
            if (result.Count >= limit) break;
            var normalized = (className ?? "").Trim().Replace('.', '/').TrimEnd('/');
            if (normalized.EndsWith(".java", StringComparison.OrdinalIgnoreCase)) normalized = normalized[..^5];
            if (normalized.Length == 0) continue;
            string? path = null;
            if (byName.TryGetValue(normalized[(normalized.LastIndexOf('/') + 1)..], out var candidates))
            {
                // 简单名相同者中优先取包前缀与 AI 给出的全限定名一致的
                path = candidates.FirstOrDefault(candidate =>
                           candidate.StartsWith(normalized, StringComparison.OrdinalIgnoreCase)) ?? candidates[0];
            }

            if (path is not null && !result.Contains(path, StringComparer.OrdinalIgnoreCase)) result.Add(path);
        }

        return result;
    }

    /// <summary>
    ///     把选中的类源码拼成一段可交给模型的文本：每类带全限定名标题，单类截断、总量截断，保证请求体不失控。
    /// </summary>
    public static string BuildAiContext(string version, IReadOnlyList<string> paths, int perClassLimit = 7000, int totalLimit = 48000)
    {
        var buffer = new StringBuilder();
        var remaining = totalLimit;
        foreach (var path in paths)
        {
            if (remaining <= 500) break;
            var source = ReadSource(version, path);
            if (string.IsNullOrEmpty(source)) continue;
            source = source.Replace("\r\n", "\n");
            var header = $"=== {ToClassName(path)} ===\n";
            var chunk = header + (source.Length > perClassLimit
                ? source[..perClassLimit] + $"\n…（这个类共 {source.Length} 字符，此处截断）"
                : source) + "\n\n";
            if (chunk.Length > remaining) chunk = chunk[..remaining] + "\n…（源码参考已达上限，后面的类省略）";
            buffer.Append(chunk);
            remaining -= chunk.Length;
        }

        return buffer.ToString();
    }

    #endregion
}
