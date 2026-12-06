using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PCL.Core.Minecraft.ResourceProject;
using PCL.Network;
using PCL.Network.Loaders;
using LocalCompFile = PCL.ModLocalComp.LocalCompFile;

namespace PCL;

/// <summary>
///     收藏模组的跨整合包联动：
///     1. 扫描整合包（Modrinth .mrpack / CurseForge 整合包 / 普通 jar 整合包），把其中的模组识别成资源项目 ID，
///        直接写入资源收藏夹，不必先安装整合包；
///     2. 把收藏的项目一键安装到指定实例，按实例的游戏版本与加载器挑选文件，并自动补全必需前置。
///     所有网络请求都在后台线程进行，UI 反馈沿用任务栏下载器与 Hint。
/// </summary>
public static class ModFavInstaller
{
    #region 扫描整合包

    /// <summary>一次整合包扫描的结果。</summary>
    public sealed class ModpackScanResult
    {
        public string FilePath { get; set; } = "";
        public string PackName { get; set; } = "";

        /// <summary>识别到的清单格式：Modrinth / CurseForge / 本地文件。</summary>
        public string Format { get; set; } = "";

        public string MinecraftVersion { get; set; } = "";
        public string Loader { get; set; } = "";

        /// <summary>整合包里模组 jar 的总数。</summary>
        public int ModFileCount { get; set; }

        /// <summary>已识别为资源项目的 ID（Modrinth 乱序 ID / CurseForge 数字 ID）。</summary>
        public List<string> ProjectIds { get; } = new();

        /// <summary>只有 jar、无法对应到任何资源站的文件名。</summary>
        public List<string> UnrecognizedFiles { get; } = new();

        public int ModrinthCount => ProjectIds.Count(id => !ModComp.CompRequest.IsFromCurseForge(id));
        public int CurseForgeCount => ProjectIds.Count(ModComp.CompRequest.IsFromCurseForge);

        public bool HasAny => ProjectIds.Count > 0;
    }

    /// <summary>从 Modrinth CDN 链接中提取项目 ID 与版本 ID。</summary>
    private static readonly Regex ModrinthCdnRegex = new(
        @"modrinth\.com/data/([^/]+)/versions/([^/]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>扫描整合包文件，识别其中的模组项目。同步执行，请在后台线程调用。</summary>
    public static ModpackScanResult Scan(string filePath)
    {
        var result = new ModpackScanResult
        {
            FilePath = filePath,
            PackName = Path.GetFileNameWithoutExtension(filePath)
        };

        using var archive = ZipFile.OpenRead(filePath);
        var entries = archive.Entries;

        var modrinthIndex = entries.FirstOrDefault(entry =>
            entry.FullName.EndsWith("modrinth.index.json", StringComparison.OrdinalIgnoreCase));
        if (modrinthIndex is not null)
        {
            ScanModrinthIndex(archive, modrinthIndex, result);
            if (result.HasAny || result.ModFileCount > 0) return result;
        }

        var manifest = entries.FirstOrDefault(entry =>
            entry.FullName.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase));
        if (manifest is not null)
        {
            ScanCurseForgeManifest(archive, manifest, result);
            if (result.HasAny) return result;
        }

        // 没有可用清单，或者清单里没有项目信息（如 HMCL 导出包）：退回按 jar 哈希反查
        ScanJarFiles(archive, result);
        return result;
    }

    private static void ScanModrinthIndex(ZipArchive archive, ZipArchiveEntry entry, ModpackScanResult result)
    {
        result.Format = "Modrinth";
        var json = (JsonObject)ModBase.GetJson(ModBase.ReadFile(entry.Open()));
        var name = json["name"]?.ToString();
        if (!string.IsNullOrWhiteSpace(name)) result.PackName = name;

        if (json["dependencies"] is JsonObject dependencies)
        {
            result.MinecraftVersion = dependencies["minecraft"]?.ToString() ?? "";
            if (dependencies["fabric-loader"] is not null) result.Loader = "Fabric";
            else if (dependencies["quilt-loader"] is not null) result.Loader = "Quilt";
            else if (dependencies["neoforge"] is not null || dependencies["neo-forge"] is not null) result.Loader = "NeoForge";
            else if (dependencies["forge"] is not null) result.Loader = "Forge";
        }

        if (json["files"] is not JsonArray files) return;
        foreach (var node in files)
        {
            if (node is not JsonObject file) continue;
            var path = (file["path"]?.ToString() ?? "").Replace('\\', '/');
            if (!path.Contains("mods/", StringComparison.OrdinalIgnoreCase) ||
                !path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;

            result.ModFileCount++;
            if (file["env"] is JsonObject env &&
                string.Equals(env["client"]?.ToString(), "unsupported", StringComparison.OrdinalIgnoreCase)) continue;

            var projectId = ExtractModrinthProjectId(file["downloads"] as JsonArray);
            if (projectId is null)
            {
                result.UnrecognizedFiles.Add(Path.GetFileName(path));
                continue;
            }

            AddProjectId(result, projectId);
        }
    }

    private static string? ExtractModrinthProjectId(JsonArray? downloads)
    {
        if (downloads is null) return null;
        foreach (var node in downloads)
        {
            var url = node?.ToString() ?? "";
            var match = ModrinthCdnRegex.Match(url);
            if (match.Success) return match.Groups[1].Value;
        }

        return null;
    }

    private static void ScanCurseForgeManifest(ZipArchive archive, ZipArchiveEntry entry, ModpackScanResult result)
    {
        JsonObject json;
        try
        {
            json = (JsonObject)ModBase.GetJson(ModBase.ReadFile(entry.Open()));
        }
        catch
        {
            return;
        }

        // 只处理 CurseForge 结构；HMCL 等其它 manifest.json 没有项目信息，继续按 jar 反查
        if (json["files"] is not JsonArray files || json["minecraft"] is not JsonObject minecraft) return;

        var name = json["name"]?.ToString();
        if (!string.IsNullOrWhiteSpace(name)) result.PackName = name;
        result.MinecraftVersion = minecraft["version"]?.ToString() ?? "";
        if (minecraft["modLoaders"] is JsonArray modLoaders)
            foreach (var node in modLoaders)
            {
                var id = (node?["id"]?.ToString() ?? "").ToLowerInvariant();
                if (id.StartsWith("forge-")) result.Loader = "Forge";
                else if (id.StartsWith("neoforge-")) result.Loader = "NeoForge";
                else if (id.StartsWith("fabric-")) result.Loader = "Fabric";
                else if (id.StartsWith("quilt-")) result.Loader = "Quilt";
            }

        var found = 0;
        var unknown = new List<string>();
        foreach (var node in files)
        {
            if (node is not JsonObject file) continue;
            result.ModFileCount++;
            var projectId = file["projectID"]?.ToString() ?? "0";
            if (string.IsNullOrEmpty(projectId) || projectId == "0")
            {
                unknown.Add(file["fileName"]?.ToString() ?? "未知文件");
                continue;
            }

            found++;
            AddProjectId(result, projectId);
        }

        // 没有任何项目信息时（多半是 HMCL 等其它启动器的清单），交给 jar 哈希反查处理
        if (found == 0)
        {
            result.ModFileCount = 0;
            result.UnrecognizedFiles.Clear();
            return;
        }

        result.Format = "CurseForge";
        result.UnrecognizedFiles.AddRange(unknown);
    }

    /// <summary>把整合包内的 mods/*.jar 解压到临时目录，用哈希反查 Modrinth 与 CurseForge。</summary>
    private static void ScanJarFiles(ZipArchive archive, ModpackScanResult result)
    {
        result.Format = string.IsNullOrWhiteSpace(result.Format) ? "本地文件" : result.Format;

        var jarEntries = archive.Entries
            .Where(entry => entry.FullName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                            && entry.Length > 0
                            && entry.FullName.Replace('\\', '/')
                                .Contains("mods/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (jarEntries.Count == 0) return;
        result.ModFileCount = jarEntries.Count;

        var tempRoot = Path.Combine(ModBase.pathTemp ?? Path.GetTempPath(), "ModpackFavScan",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var files = new List<(string Name, LocalCompFile File)>();
            var index = 0;
            foreach (var entry in jarEntries)
            {
                var fileName = Path.GetFileName(entry.FullName);
                var target = Path.Combine(tempRoot, $"{index++}_{fileName}");
                try
                {
                    entry.ExtractToFile(target, true);
                    files.Add((fileName, new LocalCompFile(target)));
                }
                catch (Exception ex)
                {
                    ModBase.Log(ex, $"[ModFav] 解压整合包内模组失败：{entry.FullName}", ModBase.LogLevel.Debug);
                }
            }

            if (files.Count == 0) return;

            // Modrinth：SHA1 批量反查
            var sha1Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var hashes = new List<string>();
                foreach (var (_, file) in files)
                {
                    try
                    {
                        var hash = file.ModrinthHash;
                        if (!string.IsNullOrWhiteSpace(hash)) hashes.Add(hash);
                    }
                    catch
                    {
                        // 单个文件读取失败不影响整体
                    }
                }

                foreach (var batch in hashes.Chunk(200))
                {
                    var body = $"{{\"hashes\":[{string.Join(",", batch.Select(hash => $"\"{hash}\""))}],\"algorithm\":\"sha1\"}}";
                    var response = (JsonObject)ModBase.GetJson(ModDownload.DlModRequest(
                        "https://api.modrinth.com/v2/version_files", "POST", body, "application/json"));
                    foreach (var pair in response)
                    {
                        var projectId = pair.Value?["project_id"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(projectId)) sha1Map[pair.Key] = projectId;
                    }
                }
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[ModFav] Modrinth 哈希反查失败", ModBase.LogLevel.Debug);
            }

            // CurseForge：指纹批量反查（API Key 由全局签名层注入）
            var fingerprintMap = new Dictionary<uint, string>();
            try
            {
                var fingerprints = new List<uint>();
                foreach (var (_, file) in files)
                {
                    try
                    {
                        var fingerprint = file.CurseForgeHash;
                        if (fingerprint != 0) fingerprints.Add(fingerprint);
                    }
                    catch
                    {
                        // 忽略
                    }
                }

                foreach (var batch in fingerprints.Chunk(200))
                {
                    var body = $"{{\"fingerprints\":[{string.Join(",", batch)}]}}";
                    var response = (JsonObject)ModBase.GetJson(ModDownload.DlModRequest(
                        "https://api.curseforge.com/v1/fingerprints/432", "POST", body, "application/json"));
                    if (response["data"]?["exactMatches"] is not JsonArray matches) continue;
                    foreach (var node in matches)
                    {
                        if (node is not JsonObject match) continue;
                        var projectId = match["file"]?["modId"]?.ToString() ?? match["id"]?.ToString();
                        var fingerprint = match["file"]?["fileFingerprint"]?.GetValue<uint>() ?? 0u;
                        if (fingerprint != 0 && !string.IsNullOrWhiteSpace(projectId))
                            fingerprintMap[fingerprint] = projectId;
                    }
                }
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[ModFav] CurseForge 指纹反查失败", ModBase.LogLevel.Debug);
            }

            foreach (var (name, file) in files)
            {
                string? projectId = null;
                try
                {
                    if (sha1Map.TryGetValue(file.ModrinthHash ?? "", out var modrinthId)) projectId = modrinthId;
                    else if (fingerprintMap.TryGetValue(file.CurseForgeHash, out var curseForgeId))
                        projectId = curseForgeId;
                }
                catch
                {
                    // 忽略
                }

                if (string.IsNullOrWhiteSpace(projectId)) result.UnrecognizedFiles.Add(name);
                else AddProjectId(result, projectId);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, true);
            }
            catch
            {
                // 临时目录清理失败不影响结果
            }
        }
    }

    private static void AddProjectId(ModpackScanResult result, string projectId)
    {
        projectId = projectId.Trim();
        if (string.IsNullOrWhiteSpace(projectId)) return;
        if (result.ProjectIds.Contains(projectId, StringComparer.OrdinalIgnoreCase)) return;
        result.ProjectIds.Add(projectId);
    }

    #endregion

    #region 导入收藏夹

    /// <summary>
    ///     把扫描结果写入收藏夹；同名收藏夹会追加而不是新建。
    ///     返回该收藏夹，以及本次新增的项目数。
    /// </summary>
    public static (ModComp.CompFavorites.FavData Folder, int Added) ImportToFavorites(
        ModpackScanResult scan, string? folderName = null)
    {
        var name = string.IsNullOrWhiteSpace(folderName) ? $"整合包：{scan.PackName}" : folderName.Trim();
        if (string.IsNullOrWhiteSpace(name)) name = "整合包导入";

        var favorites = ModComp.CompFavorites.FavoritesList;
        var folder = favorites.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (folder is null)
        {
            folder = ModComp.CompFavorites.GetNewFav(name, null);
            favorites.Add(folder);
        }

        var added = 0;
        foreach (var projectId in scan.ProjectIds)
        {
            folder.Favs ??= new HashSet<string>();
            if (folder.Favs.Add(projectId))
                added++;
        }

        ModComp.CompFavorites.Save();
        return (folder, added);
    }

    #endregion

    #region 安装到实例

    /// <summary>
    ///     把选中的收藏项目安装到指定实例，自动挑选适配实例版本与加载器的文件，并补全必需前置。
    ///     同步执行（含网络请求），请在后台线程调用；下载任务会挂到任务栏。
    /// </summary>
    public static void InstallToInstance(IReadOnlyList<ModComp.CompProject> projects, McInstance instance)
    {
        if (projects is null || projects.Count == 0 || instance is null) return;

        if (!instance.IsLoaded) instance.Load();
        var info = instance.Info;
        var minecraftVersion = info?.VanillaName ?? "";
        var modsFolder = Path.Combine(instance.PathIndie, "mods");
        Directory.CreateDirectory(modsFolder);

        var targetLoaders = new List<ModComp.CompLoaderType>();
        if (info?.HasForge == true) targetLoaders.Add(ModComp.CompLoaderType.Forge);
        if (info?.HasCleanroom == true) targetLoaders.Add(ModComp.CompLoaderType.Forge);
        if (info?.HasFabric == true || info?.HasLegacyFabric == true) targetLoaders.Add(ModComp.CompLoaderType.Fabric);
        if (info?.HasQuilt == true) targetLoaders.Add(ModComp.CompLoaderType.Quilt);
        if (info?.HasNeoForge == true) targetLoaders.Add(ModComp.CompLoaderType.NeoForge);
        if (info?.HasLiteLoader == true) targetLoaders.Add(ModComp.CompLoaderType.LiteLoader);

        var installedFiles = new HashSet<string>(
            Directory.EnumerateFiles(modsFolder).Select(Path.GetFileName).OfType<string>(),
            StringComparer.OrdinalIgnoreCase);
        var installedProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var identity in ModCompDependency.ScanInstalledMods(modsFolder))
                if (!string.IsNullOrWhiteSpace(identity.SourceProjectId))
                    installedProjects.Add(identity.SourceProjectId);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[ModFav] 扫描实例已安装模组失败", ModBase.LogLevel.Debug);
        }

        var mainDownloads = new List<(string Name, DownloadFile File, string ProjectName)>();
        var dependencyReferences = new List<ModDependencyReference>();
        var skipped = new List<string>();
        var alreadyInstalled = new List<string>();

        ModBase.RunInUi(() => HintService.Hint(
            $"正在解析 {projects.Count} 个模组的版本信息，请稍候…", HintType.Info));

        // 逐个项目请求文件列表比较慢，限制到 4 并发缩短等待；结果写回时加锁
        var resultLock = new object();
        Parallel.ForEach(projects, new ParallelOptions { MaxDegreeOfParallelism = 4 }, project =>
        {
            if (project.Type != ModComp.CompType.Mod)
            {
                lock (resultLock) skipped.Add($"{project.RawName}（不是模组）");
                return;
            }

            if (installedProjects.Contains(project.Id))
            {
                lock (resultLock) alreadyInstalled.Add(project.RawName);
                return;
            }

            List<ModComp.CompFile> files;
            try
            {
                files = ModComp.CompFilesGet(project.Id, project.FromCurseForge);
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, $"[ModFav] 获取资源文件失败：{project.RawName}", ModBase.LogLevel.Debug);
                lock (resultLock) skipped.Add($"{project.RawName}（获取文件列表失败，可能是 CurseForge API Key 未配置）");
                return;
            }

            var candidate = files
                .Where(file => file.Available && file.Type == ModComp.CompType.Mod)
                .Where(file => ModComp.IsInstanceSuitableForFile(instance, file,
                    file.ModLoaders.Count > 0 ? file.ModLoaders : project.ModLoaders))
                .OrderByDescending(file => file.Status == ModComp.CompFileStatus.Release)
                .ThenByDescending(file => file.ReleaseDate)
                .FirstOrDefault();

            if (candidate is null)
            {
                lock (resultLock) skipped.Add($"{project.RawName}（没有适配 {minecraftVersion} 的版本）");
                return;
            }

            var fileName = ModComp.CompFileNameGet(project, candidate);
            if (installedFiles.Contains(fileName))
            {
                lock (resultLock) alreadyInstalled.Add(project.RawName);
                return;
            }

            var source = project.FromCurseForge ? "CurseForge" : "Modrinth";
            lock (resultLock)
            {
                mainDownloads.Add((fileName, candidate.ToNetFile(Path.Combine(modsFolder, fileName)),
                    project.RawName));
                foreach (var dependencyId in candidate.Dependencies)
                    if (!string.IsNullOrWhiteSpace(dependencyId))
                        dependencyReferences.Add(new ModDependencyReference
                        {
                            ProjectId = dependencyId,
                            Source = source,
                            IsRequired = true
                        });
            }
        });

        // 自动补全必需前置（只装必要依赖，可选前置不打扰用户）
        var dependencyDownloads = new List<(string Filename, DownloadFile File)>();
        var unresolved = new List<string>();
        if (dependencyReferences.Count > 0 && !string.IsNullOrWhiteSpace(minecraftVersion))
            try
            {
                var request = new ModDependencyRequest
                {
                    TargetMinecraftVersion = minecraftVersion,
                    TargetLoaders = targetLoaders.Select(loader => loader.ToString()).Distinct().ToList(),
                    RequiredDependencies = dependencyReferences
                        .DistinctBy(reference => reference.Source + "|" + reference.ProjectId)
                        .ToList(),
                    InstalledMods = ModCompDependency.ScanInstalledMods(modsFolder),
                    ProjectResolver = ModCompDependency.ResolveProjectFiles
                };
                var result = new ModDependencyResolver().Resolve(request);
                dependencyDownloads = ModCompDependency.BuildDependencyDownloads(result, modsFolder)
                    .Where(item => !installedFiles.Contains(item.Filename))
                    .ToList();
                unresolved = result.Unresolved
                    .Select(item => $"{item.Source} / {item.ProjectId}")
                    .ToList();
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[ModFav] 依赖解析失败", ModBase.LogLevel.Hint);
                unresolved.Add("依赖解析过程出错，可稍后使用「自动获取前置」重试");
            }

        var allDownloads = mainDownloads.Select(item => item.File)
            .Concat(dependencyDownloads.Select(item => item.File))
            .ToList();

        if (allDownloads.Count == 0)
        {
            var message = new StringBuilder();
            if (alreadyInstalled.Count > 0) message.AppendLine($"已安装、无需重复下载：{alreadyInstalled.Count} 个");
            if (skipped.Count > 0)
            {
                message.AppendLine();
                message.AppendLine("以下项目未能安装：");
                foreach (var item in skipped.Take(8)) message.AppendLine(" · " + item);
                if (skipped.Count > 8) message.AppendLine($" · 等共 {skipped.Count} 个");
            }

            ModBase.RunInUi(() => HintService.Hint(
                message.Length > 0 ? message.ToString().Trim() : "没有需要下载的内容。",
                skipped.Count > 0 ? HintType.Warning : HintType.Success));
            return;
        }

        // 安装前确认
        var confirm = ModBase.RunInUiWait(() =>
        {
            var text = new StringBuilder();
            text.AppendLine($"目标实例：{instance.Name}（{minecraftVersion}" +
                            (targetLoaders.Count > 0 ? " / " + string.Join(" / ", targetLoaders) : "") + "）");
            text.AppendLine();
            text.AppendLine($"将下载 {mainDownloads.Count} 个模组，并自动补全 {dependencyDownloads.Count} 个前置：");
            foreach (var item in mainDownloads.Take(10)) text.AppendLine(" · " + item.ProjectName);
            if (mainDownloads.Count > 10) text.AppendLine($" · 等共 {mainDownloads.Count} 个");
            if (dependencyDownloads.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("前置：" + string.Join("、", dependencyDownloads.Take(8).Select(item => item.Filename)));
                if (dependencyDownloads.Count > 8) text.AppendLine($"（共 {dependencyDownloads.Count} 个）");
            }

            if (alreadyInstalled.Count > 0)
            {
                text.AppendLine();
                text.AppendLine($"已安装、将跳过 {alreadyInstalled.Count} 个。");
            }

            if (skipped.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("以下项目无法安装：");
                foreach (var item in skipped.Take(6)) text.AppendLine(" · " + item);
                if (skipped.Count > 6) text.AppendLine($" · 等共 {skipped.Count} 个");
            }

            if (unresolved.Count > 0)
            {
                text.AppendLine();
                text.AppendLine($"有 {unresolved.Count} 个前置无法自动解析，需要手动补充：");
                foreach (var item in unresolved.Take(6)) text.AppendLine(" · " + item);
            }

            return ModMain.MyMsgBox(text.ToString().Trim(), "安装收藏模组到实例", "开始安装", "取消");
        });
        if (confirm != 1) return;

        var loader = new ModLoader.LoaderCombo<int>(
            $"安装收藏模组 → {instance.Name}",
            new List<ModLoader.LoaderBase>
            {
                new LoaderDownload("下载模组与前置", allDownloads)
                {
                    ProgressWeight = 10,
                    block = true
                }
            })
        {
            OnStateChanged = ModDownloadLib.LoaderStateChangedHintOnly
        };

        ModBase.RunInUi(() =>
        {
            loader.Start(1);
            ModLoader.LoaderTaskbarAdd(loader);
            ModMain.frmMain.BtnExtraDownload.ShowRefresh();
            ModMain.frmMain.BtnExtraDownload.Ribble();
            HintService.Hint(
                $"已开始向「{instance.Name}」安装 {mainDownloads.Count} 个模组" +
                (dependencyDownloads.Count > 0 ? $"与 {dependencyDownloads.Count} 个前置" : "") + "。",
                HintType.Success);
        });
    }

    /// <summary>弹出实例选择框，返回用户选中的实例；取消或没有实例时返回 null。</summary>
    public static McInstance? PickInstance(string title = "选择要安装到的实例")
    {
        var needLoad = ModInstanceList.mcInstanceListLoader.State != ModBase.LoadState.Finished;
        if (needLoad)
            ModLoader.LoaderFolderRun(ModInstanceList.mcInstanceListLoader, ModFolder.mcFolderSelected,
                ModLoader.LoaderFolderRunType.ForceRun, 1, "versions\\", true);

        var instances = ModInstanceList.mcInstanceList.Values
            .SelectMany(list => list)
            .Where(instance => instance is not null)
            .ToList();
        if (instances.Count == 0)
        {
            HintService.Hint("还没有任何游戏实例，请先创建一个。", HintType.Error);
            return null;
        }

        var current = ModInstanceList.McMcInstanceSelected;
        if (current is not null)
            instances = instances.OrderBy(instance => instance == current ? 0 : 1)
                .ThenBy(instance => instance.Name).ToList();
        else
            instances = instances.OrderBy(instance => instance.Name).ToList();

        var index = ModBase.RunInUiWait(() =>
        {
            var options = instances.Select(instance => (IMyRadio)new MyRadioBox
            {
                Text = string.IsNullOrWhiteSpace(instance.Info?.VanillaName)
                    ? instance.Name
                    : $"{instance.Name}（{instance.Info.VanillaName}）"
            }).ToList();
            return ModMain.MyMsgBoxSelect(options, title, button2: "取消");
        });

        if (index is null) return null;
        return instances[(int)index];
    }

    #endregion
}
