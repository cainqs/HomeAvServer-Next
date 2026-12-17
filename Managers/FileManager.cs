using Managers.Helper;
using Managers.Settings;
using System.Text;
using System.Text.RegularExpressions;
using System.Linq;
using Task = System.Threading.Tasks.Task;
using Managers.Models;
using Newtonsoft.Json;
using System.Diagnostics;
using JavLibraryCrawler;
using JavVideo = JavLibraryCrawler.Models.Video;
using JavVideoSaveRequest = JavLibraryCrawler.Models.VideoSaveRequest;
using JavCommonModelRequest = JavLibraryCrawler.Models.CommonModelRequest;
using JavRenameResult = JavLibraryCrawler.Services.RenameResult;
using JavVideoSummary = JavLibraryCrawler.Services.DatabaseService.VideoSummary;

namespace Managers
{
    public class FileManager
    {
        /// <summary>
        /// JavLibrary / JavBus 的 title 经常已经以 番号 开头（如 "ADN-799 朝、..."）。
        /// 拼名时如果直接 `<code>-" + title` 会变成 "ADN-799-ADN-799 朝、..."，重号。
        /// 这里把开头已存在的 code 段（以及可选的 " -" / " " 分隔符）剥掉。
        /// </summary>
        private static string StripLeadingCode(string title, string code)
        {
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(code)) return title;
            var t = title.TrimStart();
            // 大小写不敏感地剥 "code" + 可选分隔符
            if (t.StartsWith(code, StringComparison.OrdinalIgnoreCase))
            {
                t = t.Substring(code.Length);
                t = t.TrimStart(' ', '-', '　', ':', '：', '_');
            }
            return t;
        }

        public static event DataReceivedEventHandler Output;

        public static async Task<bool> RemoveFolders(string folder, decimal size = 0.5m, IProgress<(int total, int current, string info)> progress = null)
        {
            try
            {
                // 语义是「把大于（含等于）sizeGB 的视频文件移到回收目录，留下小于的」。
                // Utility.GetFiles 的 sizeLimitGB 参数语义即为「下限」：只返回 >= 阈值的文件，直接复用。
                var files = await Utility.GetFiles(folder: folder, sizeLimitGB: size, allDirectory: true, onlyVideo: true);
                int index = 0;
                int total = files.Count;

                progress?.Report((total, index, $"找到{total}个文件"));

                if (files != null && files.Any())
                {
                    var removeFolder = Path.Combine(GetDestRoot(folder, false), FolderSetting.RemoveFolder) + Path.DirectorySeparatorChar;

                    if (!Directory.Exists(removeFolder))
                    {
                        Directory.CreateDirectory(removeFolder);

                        progress?.Report((total, index, $"创建文件夹 {removeFolder}"));
                    }

                    foreach (var file in files)
                    {
                        var res = Utility.MoveFileIfExistsAddNumber(file.FullName, removeFolder);

                        progress?.Report((total, ++index, $"移动 {file.FullName} -> {res}"));
                    }
                }

                progress?.Report((total, total, "✅ 清理完成"));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[FileManager.RemoveFolders] {ex.Message}");
                return false;
            }

            return true;
        }

        public static async Task<bool> RenameAvs(string folder, IProgress<(int total, int current, string info)> progress = null)
            => await BatchRenameCoreAsync(folder, ResolveRenameTargetAsync, progress);

        /// <summary>
        /// 批量重命名共享核心（约束 5：WinForms 本地 / remote-客户端共用，单一实现不漂移）。
        /// 带缺载：本地扫描 + 移动 + 进度提示都在 <b>本机</b> 完成；只有「逐文件重命名解析」
        /// 由 <paramref name="resolver"/> 提供——本地模式传 <see cref="ResolveRenameTargetAsync"/>（本机 DB/搜索），
        /// remote 模式由 <c>Backend.RenameAvs</c> 传一个打远端 <c>/api/rename/resolve</c> 的函数。
        /// </summary>
        public static async Task<bool> BatchRenameCoreAsync(string folder, Func<string, Task<RenameTarget>> resolver, IProgress<(int total, int current, string info)> progress = null)
        {
            int total = 0;
            int current = 0;

            var moveFolder = Path.Combine(GetDestRoot(folder, false), FolderSetting.RenamedFolder) + Path.DirectorySeparatorChar;

            folder = folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar;
            moveFolder = moveFolder.EndsWith(Path.DirectorySeparatorChar) ? moveFolder : moveFolder + Path.DirectorySeparatorChar;

            if (!Directory.Exists(moveFolder))
            {
                Directory.CreateDirectory(moveFolder);
            }

            Dictionary<string, int> moveReocrd = new();

            var filesToBeProcessed = await Utility.GetFiles(folder: folder, sizeLimitGB: 0m, allDirectory: false, onlyVideo: true);
            filesToBeProcessed = filesToBeProcessed.OrderBy(x => x.Name).ThenBy(x => x.Name.Length).ToList();
            total = filesToBeProcessed.Count;

            progress?.Report((total, current, $"获取到 {filesToBeProcessed.Count} 个文件"));

            if (filesToBeProcessed.Count == 0)
            {
                // 明确区分「路径不存在 / 顶层确实无视频」，依据应用本机视角给出原因（本地路径即为应用本机路径）
                if (!Directory.Exists(folder))
                {
                    progress?.Report((total, current, $"❌ 在本机找不到目录: {folder}。请确认该盘/目录已挂载且能在应用所在机器上访问。"));
                }
                else
                {
                    progress?.Report((total, current, "该目录顶层未识别到视频文件；若视频在子目录/子文件夹，请改用『手动重命名』逐个处理。"));
                }
            }

            foreach (var fileToBeProcessed in filesToBeProcessed)
            {
                var fileNameWithoutFormat = Path.GetFileNameWithoutExtension(fileToBeProcessed.FullName);

                progress?.Report((total, ++current, $"正在处理 {fileNameWithoutFormat} "));

                var target = await resolver(fileToBeProcessed.FullName);
                if (target == null)
                {
                    progress?.Report((total, current, $"\t{fileNameWithoutFormat} 解析失败"));
                    continue;
                }

                if (!string.IsNullOrEmpty(target.Message))
                {
                    progress?.Report((total, current, target.Message));
                }

                if (!target.ShouldRename || string.IsNullOrEmpty(target.NewNameWithoutExt))
                {
                    continue;
                }

                var newNameWithoutExt = target.NewNameWithoutExt;
                var extension = target.Extension ?? fileToBeProcessed.Extension;
                var hasSubtitle = target.HasSubtitle;
                var matchedCode = target.MatchedCode;

                // 防御剥号：DB/JavLibrary/JavBus 的 title 常自带番号前缀，若解析端（本机或远端旧二进制）
                // 拼名时没剥掉，会出现 "<code>-<code>-名称" 重号 → 统一还原成 "<code>-名称"。
                if (!string.IsNullOrEmpty(matchedCode) && !string.IsNullOrEmpty(newNameWithoutExt))
                {
                    var dupPrefix = matchedCode + "-" + matchedCode;
                    if (newNameWithoutExt.StartsWith(dupPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        newNameWithoutExt = matchedCode + newNameWithoutExt.Substring(dupPrefix.Length);
                    }
                }

                var uncensored = fileNameWithoutFormat.Contains("uncensored", StringComparison.OrdinalIgnoreCase) ? "-UNCENSORED" : "";
                var chinese = hasSubtitle ? "-C" : "";
                var tempFileFullName = (newNameWithoutExt + uncensored + chinese + extension).ToUpper();

                if (moveReocrd.ContainsKey(tempFileFullName))
                {
                    moveReocrd[tempFileFullName]++;

                    if (moveReocrd[tempFileFullName] == 2)
                    {
                        var oldFileMove = (newNameWithoutExt + uncensored + chinese + "-1" + extension).ToUpper();
                        try
                        {
                            File.Move(moveFolder + tempFileFullName, moveFolder + oldFileMove);

                            progress?.Report((total, current, $"\t{matchedCode} 移动 {moveFolder + tempFileFullName} -> {moveFolder + oldFileMove}"));
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[FileManager.RenameAvs.MoveOld] {ex.Message}");
                        }
                    }

                    tempFileFullName = (newNameWithoutExt + uncensored + chinese + "-" + moveReocrd[tempFileFullName] + extension).ToUpper();
                }
                else
                {
                    moveReocrd.Add(tempFileFullName, 1);
                }

                try
                {
                    var finalPath = Utility.MoveFileToFileIfExistsAddNumber(fileToBeProcessed.FullName, moveFolder + tempFileFullName);

                    progress?.Report((total, current, $"\t{matchedCode} 移动 {fileToBeProcessed.FullName} -> {finalPath}"));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[FileManager.RenameAvs.MoveFile] {ex.Message}");
                    progress?.Report((total, current, $"\t移动文件失败"));
                }
            }

            return true;
        }

        /// <summary>
        /// 逐文件的重命名解析（DB → JavLibrary → JavBus 回退，产出 <see cref="RenameTarget"/>）。
        /// <b>只依据文件名里的番号</b> 查库/搜索，不访问文件本体——因此既能本机运行（本地模式），
        /// 也能在远端（<c>/api/rename/resolve</c>）只凭客户端路径字符串跑。
        /// </summary>
        public static async Task<RenameTarget> ResolveRenameTargetAsync(string filePath)
        {
            var fileNameWithoutFormat = Path.GetFileNameWithoutExtension(filePath);
            var originalExtension = new FileInfo(filePath).Extension;

            var result = await SearchFileRenameAsync(filePath);

            string newNameWithoutExt = null;
            string extension = originalExtension;
            bool hasSubtitle = false;
            string matchedCode = null;

            if (result.IsSuccess && !string.IsNullOrEmpty(result.NewPath))
            {
                newNameWithoutExt = Path.GetFileNameWithoutExtension(result.NewPath);
                extension = Path.GetExtension(result.NewPath);
                hasSubtitle = result.HasSubtitle;
                matchedCode = result.MatchedCode;

                // newPath只有番号没有名称，视为无数据
                if (string.Equals(newNameWithoutExt, matchedCode, StringComparison.OrdinalIgnoreCase))
                {
                    var javResults = await SearchJavLibraryByCodeAsync(matchedCode);
                    var video = javResults?.FirstOrDefault(v => v.Code.Equals(matchedCode, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v.Title)) ?? javResults?.FirstOrDefault(v => !string.IsNullOrEmpty(v.Title));

                    if (video == null || string.IsNullOrEmpty(video.Title))
                    {
                        javResults = await SearchJavBusByCodeAsync(matchedCode);
                        video = javResults?.FirstOrDefault(v => v.Code.Equals(matchedCode, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v.Title)) ?? javResults?.FirstOrDefault(v => !string.IsNullOrEmpty(v.Title));

                        if (video == null || string.IsNullOrEmpty(video.Title))
                        {
                            return new RenameTarget { ShouldRename = false, MatchedCode = matchedCode, Message = $"\t{matchedCode} JavBus搜索也无标题,跳过" };
                        }

                        newNameWithoutExt = matchedCode + "-" + StripLeadingCode(video.Title, matchedCode);
                        return new RenameTarget { ShouldRename = true, NewNameWithoutExt = newNameWithoutExt, MatchedCode = matchedCode, HasSubtitle = hasSubtitle, Extension = extension, Message = $"\t{matchedCode} JavBus搜索成功" };
                    }

                    newNameWithoutExt = matchedCode + "-" + StripLeadingCode(video.Title, matchedCode);
                    return new RenameTarget { ShouldRename = true, NewNameWithoutExt = newNameWithoutExt, MatchedCode = matchedCode, HasSubtitle = hasSubtitle, Extension = extension, Message = $"\t{matchedCode} JavLibrary搜索成功" };
                }

                return new RenameTarget { ShouldRename = true, NewNameWithoutExt = newNameWithoutExt, MatchedCode = matchedCode, HasSubtitle = hasSubtitle, Extension = extension, Message = $"\t{matchedCode} 匹配成功" };
            }

            if (result.Error != null && result.Error.StartsWith("数据库中未找到番号"))
            {
                var codeMatch = Regex.Match(result.Error, @"数据库中未找到番号:\s*(.+)");
                var code = codeMatch.Success ? codeMatch.Groups[1].Value.Trim() : null;

                if (string.IsNullOrEmpty(code))
                {
                    return new RenameTarget { ShouldRename = false, Message = $"\t{Path.GetFileName(filePath)} 匹配失败: {result.Error}" };
                }

                var javResults = await SearchJavLibraryByCodeAsync(code);

                if (javResults != null && javResults.Count > 0)
                {
                    var video = javResults.FirstOrDefault(v => v.Code.Equals(code, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v.Title)) ?? javResults.FirstOrDefault(v => !string.IsNullOrEmpty(v.Title));

                    if (video == null || string.IsNullOrEmpty(video.Title))
                    {
                        javResults = await SearchJavBusByCodeAsync(code);
                        if (javResults != null && javResults.Count > 0)
                        {
                            video = javResults.FirstOrDefault(v => v.Code.Equals(code, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v.Title)) ?? javResults.FirstOrDefault(v => !string.IsNullOrEmpty(v.Title));
                        }

                        if (video == null || string.IsNullOrEmpty(video.Title))
                        {
                            return new RenameTarget { ShouldRename = false, MatchedCode = code, Message = $"\t{code} JavBus搜索也无标题,跳过" };
                        }

                        newNameWithoutExt = code + "-" + StripLeadingCode(video.Title, code);
                        matchedCode = code;
                        return new RenameTarget { ShouldRename = true, NewNameWithoutExt = newNameWithoutExt, MatchedCode = matchedCode, HasSubtitle = hasSubtitle, Extension = extension, Message = $"\t{code} JavBus搜索成功" };
                    }

                    newNameWithoutExt = code + "-" + StripLeadingCode(video.Title, code);
                    matchedCode = code;
                    return new RenameTarget { ShouldRename = true, NewNameWithoutExt = newNameWithoutExt, MatchedCode = matchedCode, HasSubtitle = hasSubtitle, Extension = extension, Message = $"\t{code} JavLibrary搜索成功" };
                }

                javResults = await SearchJavBusByCodeAsync(code);

                if (javResults != null && javResults.Count > 0)
                {
                    var video = javResults.FirstOrDefault(v => v.Code.Equals(code, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v.Title)) ?? javResults.FirstOrDefault(v => !string.IsNullOrEmpty(v.Title));

                    if (video == null || string.IsNullOrEmpty(video.Title))
                    {
                        return new RenameTarget { ShouldRename = false, MatchedCode = code, Message = $"\t{code} JavBus搜索也无标题,跳过" };
                    }

                    newNameWithoutExt = code + "-" + video.Title;
                    matchedCode = code;
                    return new RenameTarget { ShouldRename = true, NewNameWithoutExt = newNameWithoutExt, MatchedCode = matchedCode, HasSubtitle = hasSubtitle, Extension = extension, Message = $"\t{code} JavBus搜索成功" };
                }

                return new RenameTarget { ShouldRename = false, MatchedCode = code, Message = $"\t{code} JavLibrary和JavBus均未找到" };
            }

            return new RenameTarget { ShouldRename = false, Message = $"\t{Path.GetFileName(filePath)} 匹配失败: {result.Error}" };
        }

        /// <summary>
        /// 扫描文件夹中的视频文件，对缺少番号前缀的文件尝试补上番号。
        /// 例如 "Title.mp4" -> "SSIS-001-Title.mp4"
        /// </summary>
        public static async Task<(int fixedCount, int skippedCount, int failedCount, List<string> details)> FixMissingCodePrefixes(
            string folder,
            IProgress<(int total, int current, string message)> progress = null)
        {
            var details = new List<string>();
            int fixedCount = 0, skippedCount = 0, failedCount = 0;

            if (!Directory.Exists(folder))
            {
                details.Add($"文件夹不存在: {folder}");
                return (0, 0, 1, details);
            }

            var extensions = Utility.VideoExtensions.Split(';', StringSplitOptions.RemoveEmptyEntries);
            var files = new DirectoryInfo(folder).GetFiles()
                .Where(f => extensions.Contains(f.Extension, StringComparer.OrdinalIgnoreCase))
                .ToList();

            int total = files.Count;
            int current = 0;

            progress?.Report((total, current, $"找到 {total} 个视频文件"));

            foreach (var file in files)
            {
                current++;
                var fileNameWithoutExt = Path.GetFileNameWithoutExtension(file.Name);
                var extension = file.Extension;

                // 检查是否已有番号前缀
                var existingMatch = Utility.AvCodeRegex.Match(fileNameWithoutExt);
                if (existingMatch.Success && existingMatch.Index == 0)
                {
                    skippedCount++;
                    progress?.Report((total, current, $"\t{fileNameWithoutExt} 已有番号前缀,跳过"));
                    continue;
                }

                string foundCode = null;

                // 尝试从文件名中提取番号
                if (existingMatch.Success)
                {
                    var candidateCode = existingMatch.Value.ToUpperInvariant();
                    progress?.Report((total, current, $"\t{fileNameWithoutExt} 从文件名提取到疑似番号 {candidateCode},尝试验证"));

                    // 验证番号是否有效
                    var verifyResults = await SearchJavLibraryByCodeAsync(candidateCode);
                    if (verifyResults == null || verifyResults.Count == 0)
                    {
                        progress?.Report((total, current, $"\t{candidateCode} JavLibrary验证失败,尝试JavBus"));
                        verifyResults = await SearchJavBusByCodeAsync(candidateCode);
                    }

                    if (verifyResults != null && verifyResults.Count > 0)
                    {
                        foundCode = candidateCode;
                        progress?.Report((total, current, $"\t{candidateCode} 验证成功"));
                    }
                    else
                    {
                        progress?.Report((total, current, $"\t{candidateCode} 验证失败,非有效番号"));
                    }
                }

                // 文件名中无番号，尝试从数据库按标题搜索
                if (foundCode == null)
                {
                    progress?.Report((total, current, $"\t{fileNameWithoutExt} 文件名无番号,尝试数据库搜索"));

                    var dbResults = await QueryVideosAsync(name: fileNameWithoutExt);
                    if (dbResults != null && dbResults.Count > 0)
                    {
                        foundCode = dbResults[0].Code;
                        progress?.Report((total, current, $"\t{fileNameWithoutExt} 数据库匹配到番号 {foundCode}"));
                    }
                }

                if (foundCode == null)
                {
                    failedCount++;
                    var msg = $"\t{fileNameWithoutExt} 无法确定番号,跳过";
                    progress?.Report((total, current, msg));
                    details.Add(msg);
                    continue;
                }

                // 执行重命名
                var newName = foundCode + "-" + fileNameWithoutExt + extension;
                var newPath = Path.Combine(folder, newName);

                try
                {
                    if (File.Exists(newPath))
                    {
                        failedCount++;
                        var msg = $"\t{fileNameWithoutExt} 目标文件已存在: {newName}";
                        progress?.Report((total, current, msg));
                        details.Add(msg);
                        continue;
                    }

                    File.Move(file.FullName, newPath);
                    fixedCount++;
                    var successMsg = $"\t{fileNameWithoutExt} -> {newName}";
                    progress?.Report((total, current, successMsg));
                    details.Add(successMsg);
                }
                catch (Exception ex)
                {
                    failedCount++;
                    var msg = $"\t{fileNameWithoutExt} 重命名失败: {ex.Message}";
                    progress?.Report((total, current, msg));
                    details.Add(msg);
                }
            }

            progress?.Report((total, current, $"完成: 修复 {fixedCount}, 跳过 {skippedCount}, 失败 {failedCount}"));
            return (fixedCount, skippedCount, failedCount, details);
        }

        public static async Task<string> GetPossibleName(string filePath)
        {
            var result = await SearchFileRenameAsync(filePath);

            if (result.IsSuccess && !string.IsNullOrEmpty(result.MatchedCode))
            {
                return result.MatchedCode;
            }

            return Path.GetFileNameWithoutExtension(filePath);
        }

        public static async Task<(string matchedCode, bool hasSubtitle)> GetPossibleNameWithInfo(string filePath)
        {
            var result = await SearchFileRenameAsync(filePath);

            if (result.IsSuccess && !string.IsNullOrEmpty(result.MatchedCode))
            {
                return (result.MatchedCode, result.HasSubtitle);
            }

            return (Path.GetFileNameWithoutExtension(filePath), false);
        }

        public static async Task RemoveFileUuid(string folder, IProgress<string> progress = null)
        {
            if (Directory.Exists(folder))
            {
                var files = new DirectoryInfo(folder).GetFiles().ToList();

                foreach (var file in files)
                {
                    var toPath = "";

                    var split = file.Name.Split('+');

                    if (split.Length == 2)
                    {
                        var subSplit = split[0].Split('-');

                        if (subSplit.Length >= 5)
                        {
                            var uuid = $"{subSplit[0]}-{subSplit[1]}-{subSplit[2]}-{subSplit[3]}-{subSplit[4]}";

                            var videos = await QueryVideosAsync(uuid: uuid);

                            if (videos != null && videos.Count > 0)
                            {
                                var v = videos[0];
                                toPath = file.FullName.ToUpper().Replace("+", ".").Replace(v.Uuid.ToUpper(), v.Code + "-" + v.Title);
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(toPath))
                    {
                        if (progress != null)
                        {
                            progress.Report($"Move {file} to {toPath}");
                        }

                        File.Move(file.FullName, toPath);
                    }
                }
            }
        }

        public static async Task ChangeBackToNameFromUuid(string folder)
        {
            var localFiles = await Utility.GetFiles(folder: folder, sizeLimitGB: 0m, onlyVideo: false);

            foreach (var file in localFiles)
            {
                var split = file.Name.Split('+');
                if (split.Length == 2)
                {
                    var subSplit = split[0].Split('-');

                    if (subSplit.Length >= 5)
                    {
                        var uuid = $"{subSplit[0]}-{subSplit[1]}-{subSplit[2]}-{subSplit[3]}-{subSplit[4]}";

                        var videos = await QueryVideosAsync(uuid: uuid);

                        if (videos != null && videos.Count > 0)
                        {
                            var v = videos[0];
                            var newName = file.Name.Replace("+", ".").Replace(uuid, v.Code + "-" + v.Title, StringComparison.OrdinalIgnoreCase);

                            var localFile = localFiles.FirstOrDefault(x => x.Name.Equals(file.Name, StringComparison.OrdinalIgnoreCase));

                            if (localFile != null)
                            {
                                localFile.MoveTo(Path.Combine(localFile.DirectoryName, newName));
                            }
                        }
                    }
                }
            }
        }

        public static string GeneratePotPlayerPlayList(List<string> files, string playListFolder)
        {
            // 配置未提供合法目录时回退到系统临时目录，避免 Directory.CreateDirectory("") 抛 ArgumentException
            var folder = string.IsNullOrWhiteSpace(playListFolder) ? Path.GetTempPath() : playListFolder;
            var fileName = DateTime.Now.ToString("yyyyMMddHHmmss") + "PlayList.dpl";
            var sb = new StringBuilder();
            int index = 1;

            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
            }

            var filePath = Path.Combine(folder, fileName);

            sb.AppendLine("DAUMPLAYLIST");

            foreach (var f in files)
            {
                sb.AppendLine(string.Format("{0}*file*{1}", index++, f));
                sb.AppendLine("1*played*0");
            }

            using (StreamWriter sw = new(filePath))
            {
                sw.WriteLine(sb.ToString());
            }

            return filePath;
        }

        /// <summary>
        /// 在服务器上拉起本地 PotPlayer 播放文件。单文件直接播放，多文件先生成播放列表再播放。
        /// 供 WinForms（空格键）与 Web 管理端（/api/play）共用。
        /// </summary>
        public static bool PlayWithPotPlayer(List<string> files)
        {
            var existing = (files ?? new List<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f) && File.Exists(f))
                .ToList();

            if (existing.Count == 0)
            {
                return false;
            }

            // macOS：用 `open -a {PlayerApp}` 拉起本地播放器（默认 IINA），多文件直接传多个路径，
            // 不生成 .dpl 播放列表（IINA 原生支持多文件参数）。Windows 分支保持原样。
            if (OperatingSystem.IsMacOS())
            {
                var appName = string.IsNullOrWhiteSpace(FolderSetting.PlayerApp) ? "IINA" : FolderSetting.PlayerApp;
                var psi = new ProcessStartInfo
                {
                    FileName = "open",
                    UseShellExecute = false,
                };
                psi.ArgumentList.Add("-a");
                psi.ArgumentList.Add(appName);
                foreach (var file in existing)
                {
                    psi.ArgumentList.Add(file);
                }
                Process.Start(psi);
                return true;
            }

            var location = FolderSetting.PotPlayerLocation;
            if (string.IsNullOrWhiteSpace(location) || !File.Exists(location))
            {
                throw new FileNotFoundException($"PotPlayer 未找到: {location}");
            }

            var argument = existing.Count == 1
                ? existing[0]
                : GeneratePotPlayerPlayList(existing, FolderSetting.PotPlayerPlayListLocation);

            Process.Start(location, argument);
            return true;
        }

        // 扫描根：Windows 用盘符（原有行为）；非 Windows 用配置的 Management:ManagedDrives（完整挂载路径）。
        public static List<string> GetScanRoots()
        {
            if (OperatingSystem.IsWindows())
            {
                return Environment.GetLogicalDrives().ToList();
            }
            return ManagementSetting.ManagedDrives != null && ManagementSetting.ManagedDrives.Count > 0
                ? ManagementSetting.ManagedDrives
                : new List<string>();
        }

        // 目标根：Windows 用盘符根；非 Windows 下若路径属于某个配置根则返回该根，
        // 否则使用「所选文件夹的父目录」（传入文件路径时取所在文件夹的父目录），
        // 避免自由选择的目录回退到文件系统根 / 导致 /Remove、/Renamed 之类不可写位置。
        private static string GetDestRoot(string folder, bool isFile)
        {
            if (OperatingSystem.IsWindows())
            {
                return Path.GetPathRoot(folder);
            }

            var full = Path.GetFullPath(folder);
            if (ManagementSetting.ManagedDrives != null)
            {
                foreach (var root in ManagementSetting.ManagedDrives)
                {
                    if (string.IsNullOrWhiteSpace(root)) continue;
                    var r = root.EndsWith(Path.DirectorySeparatorChar) || root.EndsWith(Path.AltDirectorySeparatorChar)
                        ? root
                        : root + Path.DirectorySeparatorChar;
                    if (full.StartsWith(r, StringComparison.OrdinalIgnoreCase))
                    {
                        return root;
                    }
                }
            }

            return ResolveFreeDestRoot(full, isFile);
        }

        private static string ResolveFreeDestRoot(string fullPath, bool isFile)
        {
            // 未配置受管驱动器时：目录路径用自身、文件路径用所在目录，再取上一级作为整理根。
            var baseDir = isFile
                ? (Path.GetDirectoryName(fullPath) ?? fullPath)
                : fullPath;
            baseDir = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (baseDir.Length == 0) return fullPath;

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string parent;
            try
            {
                parent = Path.GetDirectoryName(baseDir);
            }
            catch
            {
                return baseDir;
            }
            if (string.IsNullOrWhiteSpace(parent)) return baseDir;

            var parentFull = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var filesystemRoot = Path.GetPathRoot(baseDir) ?? "";
            var rootNorm = filesystemRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // 父目录是文件系统根或 /Volumes 顶层（通常无写权限）时，退回所选目录自身。
            if (parentFull.Length == 0
                || string.Equals(parentFull, filesystemRoot, comparison)
                || (rootNorm.Length > 0 && string.Equals(parentFull, rootNorm, comparison))
                || string.Equals(parentFull, "/Volumes", comparison))
            {
                return baseDir;
            }
            return parentFull;
        }

        public static async Task<Dictionary<string, List<MyFileInfoWin>>> GetDuplicatedFilesForMerge(string folder, IProgress<(int total, int current)> progress = null)
        {
            Dictionary<string, List<MyFileInfoWin>> ret = new();

            if (Directory.Exists(folder))
            {
                var files = await Utility.GetFiles(folder: folder, sizeLimitGB: 0m, onlyVideo: true, allDirectory: false);

                int total = files.Count;
                int current = 0;

                progress?.Report((total, current));

                foreach (var file in files)
                {
                    progress?.Report((total, ++current));

                    var match = Utility.AvCodeRegex.Match(file.Name);
                    if (match.Success)
                    {
                        var key = match.Value.ToUpperInvariant();

                        if (ret.ContainsKey(key))
                        {
                            ret[key].Add(MyFileInfoWin.FromFileInfo(file));
                        }
                        else
                        {
                            ret.Add(key, new List<MyFileInfoWin> { MyFileInfoWin.FromFileInfo(file) });
                        }
                    }
                }
            }

            return ret;
        }

        public static async Task<Dictionary<string, List<MyFileInfoWin>>> GetDuplicatedFiles(List<string> folders, IProgress<(int total, int current)> progress = null)
        {
            Dictionary<string, List<MyFileInfoWin>> ret = new();

            var drivers = GetScanRoots();
            List<FileInfo> files = new();

            foreach (var driver in drivers)
            {
                foreach (var folder in folders)
                {
                    var targetFolder = Path.Combine(driver, folder);

                    if (Directory.Exists(targetFolder))
                    {
                        files.AddRange(await Utility.GetFiles(folder: targetFolder, sizeLimitGB: 0m, onlyVideo: true, allDirectory: false));
                    }
                }
            }

            int total = files.Count;
            int current = 0;

            progress?.Report((total, current));

            foreach (var file in files)
            {
                progress?.Report((total, ++current));

                var match = Utility.AvCodeRegex.Match(file.Name);
                if (match.Success)
                {
                    var key = match.Value.ToUpperInvariant();

                    if (ret.ContainsKey(key))
                    {
                        ret[key].Add(MyFileInfoWin.FromFileInfo(file));
                    }
                    else
                    {
                        ret.Add(key, new List<MyFileInfoWin> { MyFileInfoWin.FromFileInfo(file) });
                    }
                }
            }


            return ret.Where(x => x.Value.Count > 1).ToDictionary(x => x.Key, x => x.Value);
        }

        public static string DuplicateClear(Dictionary<string, List<MyFileInfoWin>> entity)
        {
            var files = entity.SelectMany(e => e.Value).ToList();
            return DuplicateClear(files, null);
        }

        /// <summary>对扁平文件列表执行去重清理：删除 IsDelete 文件、移动 ChangeName 文件到 NewFullName。返回错误消息（空=成功）。</summary>
        public static string DuplicateClear(List<MyFileInfoWin> files, Action<string> log = null)
        {
            StringBuilder sb = new();

            var deleteFiles = files
                .Where(i => !i.ChangeName && i.IsDelete && !string.IsNullOrWhiteSpace(i.FullName))
                .Select(i => i.FullName)
                .ToList();
            var renameFiles = files
                .Where(i => i.ChangeName && !string.IsNullOrWhiteSpace(i.NewFullName) && !string.IsNullOrWhiteSpace(i.FullName))
                .ToList();

            var logPath = Path.Combine(Path.GetTempPath(), $"DuplicateClear_{DateTime.Now:yyyyMMddHHmmss}.log");

            foreach (var d in deleteFiles)
            {
                try
                {
                    File.AppendAllText(logPath, $"DELETE\t{d}\n");
                    File.Delete(d);
                    File.AppendAllText(logPath, $"DELETE_OK\t{d}\n");
                    log?.Invoke($"🗑 删除 {d}");
                }
                catch (Exception ex)
                {
                    Log.Error($"[FileManager.DuplicateClear.Delete] {ex.Message}");
                    sb.AppendLine($"Delete file {d} failed");
                    log?.Invoke($"❌ 删除失败 {d}: {ex.Message}");
                }
            }

            foreach (var r in renameFiles)
            {
                try
                {
                    if (!r.FullName.Equals(r.NewFullName, StringComparison.OrdinalIgnoreCase))
                    {
                        File.AppendAllText(logPath, $"RENAME\t{r.FullName}\t{r.NewFullName}\n");
                        File.Move(r.FullName, r.NewFullName);
                        File.AppendAllText(logPath, $"RENAME_OK\t{r.FullName}\t{r.NewFullName}\n");
                    }
                    log?.Invoke($"✏ 重命名 {r.FullName} -> {r.NewFullName}");
                }
                catch (Exception ex)
                {
                    Log.Error($"[FileManager.DuplicateClear.Rename] {ex.Message}");
                    sb.AppendLine($"Rename {r.FullName} to {r.NewFullName} failed");
                    log?.Invoke($"❌ 重命名失败 {r.FullName}: {ex.Message}");
                }
            }

            if (sb.Length > 0)
            {
                sb.AppendLine($"\nOperation log: {logPath}");
            }

            return sb.ToString();
        }

        /// <summary>
        /// 去重预检：给一组重复文件打分，保留最优（-C 后缀 &gt; keep 目录 &gt; fin 目录 &gt; 体积），其余标记删除，
        /// 再对唯一保留项剥掉 "-&lt;整数&gt;" 后缀（及可选的 "&lt;code&gt;-&lt;code&gt;" 前缀重号）。
        /// WinForms Duplicate 页与 /api/duplicate 共用此逻辑（改一处两边生效）。
        /// </summary>
        public static void PreCheckDuplicateGroup(List<MyFileInfoWin> files, string groupCode = null)
        {
            if (files.Count < 2) return;

            var scored = files
                .Select(f =>
                {
                    int score = 0;
                    if (f.Name.Contains("-C.", StringComparison.OrdinalIgnoreCase))
                        score += 1000;

                    var folderName = Path.GetFileName(f.Folder);
                    if (folderName.Equals(FolderSetting.Keep, StringComparison.OrdinalIgnoreCase))
                        score += 100;
                    else if (folderName.Equals(FolderSetting.Fin, StringComparison.OrdinalIgnoreCase))
                        score += 50;

                    return new { File = f, Score = score };
                })
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.File.Length)
                .ToList();

            foreach (var item in scored.Skip(1))
            {
                item.File.IsDelete = true;
            }

            AutoRenameDashSuffix(files, groupCode);
        }

        /// <summary>
        /// 当一组里只剩一个未被删除的文件、且其名带 "-&lt;整数&gt;" 后缀时，剥掉该后缀并标记改名。
        /// 另支持剥掉 "&lt;code&gt;-&lt;code&gt;" 前缀重号（RenameAvs 拼名时引入）。WinForms / API 共用。
        /// </summary>
        public static void AutoRenameDashSuffix(List<MyFileInfoWin> files, string groupCode = null)
        {
            var uncheckedFiles = files.Where(f => !f.IsDelete).ToList();
            if (uncheckedFiles.Count != 1) return;

            var tag = uncheckedFiles[0];
            if (tag.ChangeName) return;

            var nameWithoutExt = Path.GetFileNameWithoutExtension(tag.Name);
            var ext = tag.Extension;

            var base_ = nameWithoutExt;

            // 1) 优先剥前缀重复的番号：<code>-<code>... → <code>...
            if (!string.IsNullOrEmpty(groupCode))
            {
                var dup = groupCode + "-" + groupCode;
                if (base_.StartsWith(dup, StringComparison.OrdinalIgnoreCase))
                {
                    base_ = groupCode + base_.Substring(dup.Length);
                }
            }

            // 2) 剥最后一个 -<整数>（remove-folder 撞名后缀）
            var lastDash = base_.LastIndexOf('-');
            if (lastDash > 0)
            {
                var suffix = base_.Substring(lastDash + 1);
                if (int.TryParse(suffix, out _))
                {
                    base_ = base_.Substring(0, lastDash);
                }
            }

            if (base_ == nameWithoutExt) return;

            tag.NewFullName = Path.Combine(tag.Folder, base_ + ext);
            tag.ChangeName = true;
        }

        /// <summary>根据 location 解析手动重命名的目标目录（盘符根 + 分类目录），不存在则创建。location 与 API 的字符串一致。</summary>
        public static string CreateRenameTargetFolder(string sourceFile, string location = null)
        {
            var root = GetDestRoot(sourceFile, true) ?? "";
            var folderName = location switch
            {
                "Notfound" => FolderSetting.NotFound,
                "US" => FolderSetting.US,
                "VR" => FolderSetting.VR,
                "Uncensor" => FolderSetting.Uncensored,
                _ => FolderSetting.RenamedFolder
            };

            var dir = Path.Combine(root, folderName) + Path.DirectorySeparatorChar;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            return dir;
        }

        /// <summary>执行手动重命名：移动到分类目录并改名（重名自动加序号）。返回 (成功, 结果消息/目标路径)。</summary>
        public static (bool ok, string message) ExecuteManualRename(string moveFile, string finalName, string location = null)
        {
            var targetFolder = CreateRenameTargetFolder(moveFile, location);
            var ext = Path.GetExtension(moveFile);
            var targetFile = targetFolder + finalName + ext;

            try
            {
                var result = Utility.MoveFileToFileIfExistsAddNumber(moveFile, targetFile);
                bool ok = !result.Contains("Exception", StringComparison.OrdinalIgnoreCase)
                          && !result.Contains("System.", StringComparison.OrdinalIgnoreCase);
                return (ok, result);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        /// <summary>把任意字符串清洗成可安全用作文件名的一部分：替换非法字符、去首尾空白、防空名。</summary>
        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "未命名";
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (var ch in name)
            {
                sb.Append(invalid.Contains(ch) ? '_' : ch);
            }
            var result = sb.ToString().Trim();
            return string.IsNullOrEmpty(result) ? "未命名" : result;
        }

        public static string RealGenerateAutoCombineFile(Dictionary<string, List<string>> files, string folder)
        {
            StringBuilder retSb = new();

            foreach (var list in files)
            {
                try
                {
                    // list.Key 来自用户输入/文件名，可能含非法字符（< > : " / \ | ? *），
                    // 直接 Path.Combine 会抛 ArgumentException → 先做非法字符清洗。
                    var sanitizedKey = SanitizeFileName(list.Key);
                    var file = Path.Combine(folder, $"{sanitizedKey}-{DateTime.Now:yyyyMMddHHmmss}.txt");

                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }

                    using (StreamWriter sw = new(file))
                    {
                        StringBuilder sb = new();

                        foreach (var f in list.Value)
                        {
                            sb.AppendLine(string.Format("file '{0}'", f));

                            var path = Path.Combine(GetDestRoot(f, true), FolderSetting.NeedToMerge);

                            if (!Directory.Exists(path))
                            {
                                Directory.CreateDirectory(path);
                            }
                        }

                        sw.WriteLine(sb.ToString());
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[FileManager.RealGenerateAutoCombineFile] {ex.Message}");
                    retSb.AppendLine($"生成文件 {list.Key} 失败");
                }
            }

            return retSb.ToString();
        }

        // 缓存存的是「本机绝对路径」：跨机器共用一个 Redis 会互相污染（Mac 的 /Volumes/... 会被 Windows 读到）。
        // Windows 按机器名分键；非 Windows（Mac/Linux headless）沿用原键名，避免 Mac 需要重新部署。
        public static readonly string PlayTabFilesRedisKey =
            OperatingSystem.IsWindows() ? $"playTabFiles:{Environment.MachineName}" : "playTabFiles";

        public static async Task<List<MyFileInfoWin>> GetPlayTabFiles(bool forceRefresh = false, IProgress<(int current, int total, string message)> progress = null)
        {
            var redis = new RedisClient();

            if (!forceRefresh)
            {
                var cached = await redis.GetASync<List<MyFileInfoWin>>(PlayTabFilesRedisKey);
                if (cached != null && cached.Count > 0)
                {
                    progress?.Report((1, 1, $"Loaded {cached.Count} files from cache"));
                    return cached.Where(f => File.Exists(f.FullName)).ToList();
                }
            }

            var allFiles = new List<MyFileInfoWin>();
            // 扫描目录统一来自 drives-config.json 的 drive × folder（不再硬编码 Fin/Keep × 盘根）。
            var folders = DriveConfigStore.GetScanFolders();
            int totalSteps = folders.Count;
            int currentStep = 0;

            foreach (var folder in folders)
            {
                currentStep++;
                if (Directory.Exists(folder))
                {
                    progress?.Report((currentStep, totalSteps, $"Scanning {folder}... ({allFiles.Count} files found)"));
                    try
                    {
                        var files = await Utility.GetFiles(folder: folder, sizeLimitGB: 0m, allDirectory: false, onlyVideo: true);
                        foreach (var file in files)
                        {
                            allFiles.Add(MyFileInfoWin.FromFileInfo(file));
                        }
                    }
                    catch (Exception ex) { Debug.WriteLine($"[FileManager.GetPlayTabFiles.ScanFolder] {ex.Message}"); }
                }
                else
                {
                    progress?.Report((currentStep, totalSteps, $"Skipping {folder} ({allFiles.Count} files found)"));
                }
            }

            if (allFiles.Count > 0)
            {
                await redis.SetASync(PlayTabFilesRedisKey, JsonConvert.SerializeObject(allFiles), 60 * 60);
            }

            progress?.Report((totalSteps, totalSteps, $"Scan complete: {allFiles.Count} files"));
            return allFiles;
        }

        public static readonly string PlayTabFileItemsRedisKey =
            OperatingSystem.IsWindows() ? $"playTabFileItems_v2:{Environment.MachineName}" : "playTabFileItems_v2";

        public static List<PlayTabFileItem> MatchPlayTabFileItems(List<MyFileInfoWin> allFiles, List<VideoResult> allVideos,
            Dictionary<string, List<string>> genresByCode = null)
        {
            var videoByCode = allVideos
                .Where(v => !string.IsNullOrEmpty(v.Code))
                .GroupBy(v => v.Code.ToUpperInvariant())
                .ToDictionary(g => g.Key, g => g.First());

            var items = new List<PlayTabFileItem>();
            foreach (var file in allFiles)
            {
                var item = new PlayTabFileItem
                {
                    FilePath = file.FullName,
                    Code = file.AvId,
                    Title = Path.GetFileNameWithoutExtension(file.Name)
                };

                if (!string.IsNullOrEmpty(file.AvId) && videoByCode.TryGetValue(file.AvId.ToUpperInvariant(), out var video))
                {
                    item.Title = video.Title ?? item.Title;
                    item.Actors = video.Actors;
                    item.Director = video.Director;
                    item.Publisher = video.Publisher;
                    item.CoverImage = video.PicUrl ?? video.CoverImage;
                }

                if (genresByCode != null && !string.IsNullOrEmpty(file.AvId)
                    && genresByCode.TryGetValue(file.AvId.ToUpperInvariant(), out var genres))
                {
                    item.Genres = genres;
                }

                items.Add(item);
            }

            return items;
        }

        public static async Task<List<PlayTabFileItem>> GetPlayTabFileItems(List<MyFileInfoWin> allFiles, bool forceRefresh = false, IProgress<(int current, int total, string message)> progress = null)
        {
            var redis = new RedisClient();

            // Delete old cache key if exists
            await redis.DelASync("playTabFileItems");

            if (!forceRefresh)
            {
                var cached = await redis.GetASync<List<PlayTabFileItem>>(PlayTabFileItemsRedisKey);
                if (cached != null && cached.Count > 0)
                {
                    progress?.Report((1, 1, $"Loaded {cached.Count} items from cache"));
                    return cached;
                }
            }

            // 1. Fetch all videos from API in one call
            progress?.Report((0, 2, "Fetching all video metadata from server..."));
            var allVideos = await GetAllDatabaseVideosAsync();
            progress?.Report((1, 2, $"Fetched {allVideos.Count} videos from server, matching with local files..."));

            // 2. 类型(genres)：只查文件中出现的番号（本地 DB 可用时）
            var genresByCode = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var db = JavLibraryServices.Database;
                if (db != null && allFiles != null && allFiles.Count > 0)
                {
                    var codes = allFiles.Select(f => f.AvId)
                        .Where(c => !string.IsNullOrWhiteSpace(c))
                        .Select(c => c.Trim().ToUpperInvariant())
                        .Distinct()
                        .ToList();
                    if (codes.Count > 0)
                    {
                        var genreVideos = await db.GetVideosByCodes(codes);
                        foreach (var g in genreVideos
                            .Where(v => v.Genres != null && v.Genres.Count > 0)
                            .GroupBy(v => (v.Code ?? "").ToUpperInvariant()))
                        {
                            genresByCode[g.Key] = g.First().Genres;
                        }
                    }
                }
            }
            catch { /* genres 失败不影响主流程 */ }

            // 3. Match local files with video metadata
            var items = MatchPlayTabFileItems(allFiles, allVideos, genresByCode);

            // 4. Cache result（24h）
            if (items.Count > 0)
            {
                await redis.SetASync(PlayTabFileItemsRedisKey, JsonConvert.SerializeObject(items), 60 * 60 * 24);
            }

            progress?.Report((2, 2, $"Done: {items.Count} items ({items.Count(i => !string.IsNullOrEmpty(i.CoverImage))} with covers)"));
            return items;
        }

        /// <summary>
        /// 读取卡片库缓存（§2.3-6）：UI 不再直接 new RedisClient。
        /// 返回 null 表示无缓存或缓存全部无封面——避免复用「全无封面」的历史缓存：
        /// 元数据接口瞬时失败时会把无封面结果固化 1 小时，导致重启后封面仍不显示。
        /// </summary>
        public static async Task<List<PlayTabFileItem>> GetPlayTabFileItemsFromCache()
        {
            var redis = new RedisClient();
            var cachedItems = await redis.GetASync<List<PlayTabFileItem>>(PlayTabFileItemsRedisKey);
            if (cachedItems != null && cachedItems.Count > 0 && cachedItems.Any(i => !string.IsNullOrEmpty(i.CoverImage)))
            {
                return cachedItems;
            }
            return null;
        }

        /// <summary>
        /// 保存卡片库缓存（§2.3-6）：TTL 由调用方决定（热路径 6h / 冷启动 1h）。
        /// </summary>
        public static async Task SavePlayTabFileItemsToCache(List<PlayTabFileItem> items, int ttlSeconds)
        {
            var redis = new RedisClient();
            await redis.SetASync(PlayTabFileItemsRedisKey, JsonConvert.SerializeObject(items), ttlSeconds);
        }

        /// <summary>
        /// 保存 ChooseKeep 待筛选文件缓存（§2.3-6）：先删旧键再写新值，与原 UI 逻辑一致。
        /// </summary>
        public static async Task SaveChooseKeepFilesCache(List<MyFileInfoWin> files)
        {
            var redis = new RedisClient();
            const string key = "chooseKeep";
            await redis.DelASync(key);
            await redis.SetASync(key, JsonConvert.SerializeObject(files), 60 * 60, null);
        }

        public static async Task<List<VideoResult>> GetAllDatabaseVideosAsync()
        {
            try
            {
                var db = JavLibraryServices.Database;
                if (db == null) return new List<VideoResult>();

                var summaries = await db.GetAllVideosSummary();
                return summaries.Select(ToVideoResult).ToList();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"GetAllDatabaseVideosAsync error: {ex.Message}");
            }

            return new List<VideoResult>();
        }

        public static async Task<DatabaseMetadata> GetDatabaseMetadata()
        {
            try
            {
                var redis = new RedisClient();
                var cached = await redis.GetASync<DatabaseMetadata>("databaseMetadata_v1");
                if (cached != null)
                {
                    return cached;
                }

                var db = JavLibraryServices.Database;
                if (db == null) return new DatabaseMetadata();

                // 单连接一次拿 3 张表，比串行 3 次 GetAllActors/Directors/Publishers 省 2× round-trip。
                var data = await db.GetAllReferenceData();
                var metadata = new DatabaseMetadata
                {
                    Directors = data.Directors,
                    Actors = data.Actors,
                    Publishers = data.Publishers,
                };

                // reference data 极少变，缓存 24h。
                await redis.SetASync("databaseMetadata_v1", JsonConvert.SerializeObject(metadata), 60 * 60 * 24);
                return metadata;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"GetDatabaseMetadata error: {ex.Message}");
            }

            return new DatabaseMetadata();
        }


        public static async Task<List<VideoResult>> SearchDatabaseVideosAsync(string code)
        {
            if (string.IsNullOrEmpty(code)) return new List<VideoResult>();

            try
            {
                var db = JavLibraryServices.Database;
                if (db == null) return new List<VideoResult>();

                var videos = await db.SearchByCode(code);
                return videos.Select(ToVideoResult).ToList();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"SearchDatabaseVideosAsync error: {ex.Message}");
            }

            return new List<VideoResult>();
        }

        public static async Task<List<VideoResult>> SearchCoverByCode(string code)
        {
            if (string.IsNullOrEmpty(code)) return new List<VideoResult>();

            try
            {
                var jav = JavLibraryServices.JavLibrary;
                if (jav == null) return new List<VideoResult>();

                var videos = await jav.SearchByCode(code);
                return videos.Select(ToVideoResult).ToList();
            }
            catch (Exception ex) { Debug.WriteLine($"[FileManager.SearchJavLibraryByCodeAsync] {ex.Message}"); }

            return new List<VideoResult>();
        }

        public static async Task<List<VideoResult>> QueryVideosAsync(string uuid = null, string avId = null, string url = null, string name = null)
        {
            try
            {
                var db = JavLibraryServices.Database;
                if (db == null) return new List<VideoResult>();

                var videos = await db.QueryVideos(uuid, avId, url, name);
                return videos.Select(ToVideoResult).ToList();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"QueryVideosAsync error: {ex.Message}");
            }

            return new List<VideoResult>();
        }

        public static async Task<List<VideoResult>> SearchJav(string content)
        {
            try
            {
                var jav = JavLibraryServices.JavLibrary;
                var javBus = JavLibraryServices.JavBus;
                if (jav == null || javBus == null) return new List<VideoResult>();

                var ret = (await jav.SearchByCode(content)).Select(ToVideoResult).ToList();

                if (ret.Count > 0)
                {
                    await SaveJavSearchResults(ret);
                    return ret;
                }

                // JavLibrary returned empty, try JavBus
                Console.WriteLine($"[SearchJav] JavLibrary无结果,尝试JavBus: {content}");
                var javBusRet = (await javBus.SearchByCode(content)).Select(ToVideoResult).ToList();

                if (javBusRet.Count > 0)
                {
                    await SaveJavSearchResults(javBusRet);
                }

                return javBusRet;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"SearchJav error: {ex.Message}");
            }

            return new List<VideoResult>();
        }

        /// <summary>
        /// 解析番号元数据：先查 DB，DB 无封面时回退 JavLibrary → JavBus 搜索（§2.2 抽取，
        /// 统一 AvPlayerApi / ManagementApi / GlobalDuplication 三处同模板实现）。
        /// 返回 (标题, 番号, 封面)。标题替换规则：DB 有标题则优先保留；搜索命中时仅当标题仍为
        /// 初始值（originalName 传 null 时）或与原始文件名相同（originalName 传文件名时）才覆盖。
        /// </summary>
        public static async Task<(string Title, string Code, string Cover)> ResolveVideoMetaAsync(string avId, string originalName = null)
        {
            var title = "";
            var code = "";
            var cover = "";

            if (string.IsNullOrWhiteSpace(avId)) return (title, code, cover);

            var videoList = await QueryVideosAsync(avId: avId);
            var video = videoList?.FirstOrDefault();
            if (video != null)
            {
                if (!string.IsNullOrEmpty(video.Title)) title = video.Title;
                if (!string.IsNullOrEmpty(video.Code)) code = video.Code;
                cover = video.PicUrl ?? video.CoverImage ?? "";
            }

            // DB 无封面时，回退 JavLibrary → JavBus 搜索
            if (string.IsNullOrEmpty(cover))
            {
                var searchResults = await SearchJav(avId);
                var result = searchResults?.FirstOrDefault();
                if (result != null)
                {
                    cover = result.PicUrl ?? result.CoverImage ?? "";
                    var canReplaceTitle = originalName == null ? string.IsNullOrEmpty(title) : title == originalName;
                    if (!string.IsNullOrEmpty(result.Title) && canReplaceTitle) title = result.Title;
                    if (!string.IsNullOrEmpty(result.Code)) code = result.Code;
                }
            }

            return (title, code, cover);
        }

        private static async Task SaveJavSearchResults(List<VideoResult> videos)
        {
            var db = JavLibraryServices.Database;
            if (db == null) return;

            foreach (var video in videos)
            {
                // Save CommonModels from Infos
                if (!string.IsNullOrEmpty(video.Infos))
                {
                    try
                    {
                        var commonModels = JsonConvert.DeserializeObject<List<JavCommonModelRequest>>(video.Infos);
                        if (commonModels != null && commonModels.Count > 0)
                        {
                            await db.SaveCommonModels(commonModels);
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[SaveJavSearchResults] SaveCommonModel error: {ex.Message}");
                    }
                }

                // Save video
                try
                {
                    var savedVideo = await db.SaveVideo(ToVideoSaveRequest(video));
                    if (savedVideo != null)
                    {
                        video.Id = savedVideo.Id;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[SaveJavSearchResults] SaveVideo error: {ex.Message}");
                }
            }
        }

        public static async Task<int> GetPlayHistory(string file)
        {
            try
            {
                var db = JavLibraryServices.Database;
                if (db == null) return 0;

                return await db.GetPlayCount(Path.GetFileName(file));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"GetPlayHistory error: {ex.Message}");
            }

            return 0;
        }

        public static async Task<int> SetPlayHistory(string file)
        {
            try
            {
                var db = JavLibraryServices.Database;
                if (db == null) return 0;

                return await db.IncrementPlayCount(Path.GetFileName(file));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"SetPlayHistory error: {ex.Message}");
            }

            return 0;
        }

        public static async Task<bool> ResetPlayHistory(string file)
        {
            try
            {
                var db = JavLibraryServices.Database;
                if (db == null) return false;

                return await db.ResetPlayCount(Path.GetFileName(file));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ResetPlayHistory error: {ex.Message}");
            }

            return false;
        }

        public static async Task<bool> ResetPlayHistory(List<string> files)
        {
            try
            {
                var db = JavLibraryServices.Database;
                if (db == null) return false;

                var fileNames = files
                    .Select(f => Path.GetFileName(f))
                    .Where(f => !string.IsNullOrWhiteSpace(f))
                    .ToList();
                if (fileNames.Count == 0) return true;

                return await db.ResetPlayCountBatch(fileNames);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ResetPlayHistory error: {ex.Message}");
            }

            return false;
        }

        public static async Task<Models.RenameSearchResult> SearchFileRenameAsync(string filePath)
        {
            try
            {
                var rename = JavLibraryServices.Rename;
                if (rename == null)
                {
                    return new Models.RenameSearchResult { IsSuccess = false, Error = "服务未初始化" };
                }

                return ToRenameSearchResult(await rename.GenerateNewFileName(filePath));
            }
            catch (Exception ex)
            {
                return new Models.RenameSearchResult
                {
                    IsSuccess = false,
                    Error = ex.Message
                };
            }
        }

        public static async Task<Models.RenameBatchResult> BatchSearchFileRenameAsync(List<string> filePaths)
        {
            try
            {
                var rename = JavLibraryServices.Rename;
                if (rename == null)
                {
                    return new Models.RenameBatchResult
                    {
                        Total = filePaths.Count,
                        Failed = filePaths.Count,
                        Results = new List<Models.RenameSearchResult>()
                    };
                }

                var results = await rename.BatchRename(filePaths);
                return new Models.RenameBatchResult
                {
                    Total = results.Count,
                    Success = results.Count(r => r.IsSuccess),
                    Failed = results.Count(r => !r.IsSuccess),
                    Results = results.Select(ToRenameSearchResult).ToList()
                };
            }
            catch (Exception)
            {
                return new Models.RenameBatchResult
                {
                    Total = filePaths.Count,
                    Failed = filePaths.Count,
                    Results = new List<Models.RenameSearchResult>()
                };
            }
        }

        public static async Task<List<VideoResult>> SearchJavLibraryByCodeAsync(string code, CancellationToken ct = default)
        {
            try
            {
                var jav = JavLibraryServices.JavLibrary;
                if (jav == null) return new List<VideoResult>();

                return (await jav.SearchByCode(code, ct)).Select(ToVideoResult).ToList();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"SearchJavLibraryByCodeAsync error: {ex.Message}");
            }

            return new List<VideoResult>();
        }

        public static async Task<List<VideoResult>> SearchJavBusByCodeAsync(string code, CancellationToken ct = default)
        {
            try
            {
                var javBus = JavLibraryServices.JavBus;
                if (javBus == null) return new List<VideoResult>();

                return (await javBus.SearchByCode(code, ct)).Select(ToVideoResult).ToList();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"SearchJavBusByCodeAsync error: {ex.Message}");
            }

            return new List<VideoResult>();
        }

        public static async Task<VideoResult> RefreshVideoAsync(VideoResult video)
        {
            if (string.IsNullOrEmpty(video.Code)) return null;

            try
            {
                var db = JavLibraryServices.Database;
                if (db == null) return null;

                // Try JavLibrary first
                var searchResults = await SearchJavLibraryByCodeAsync(video.Code);

                // Fallback to JavBus
                if (searchResults == null || searchResults.Count == 0)
                {
                    Console.WriteLine($"[RefreshVideo] JavLibrary无结果,尝试JavBus: {video.Code}");
                    searchResults = await SearchJavBusByCodeAsync(video.Code);
                }

                if (searchResults == null || searchResults.Count == 0) return null;

                var updated = searchResults.FirstOrDefault(v =>
                    v.Code.Equals(video.Code, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v.Title))
                    ?? searchResults.FirstOrDefault(v => !string.IsNullOrEmpty(v.Title));

                if (updated == null) return null;

                // Save CommonModels from Infos
                if (!string.IsNullOrEmpty(updated.Infos))
                {
                    try
                    {
                        var commonModels = JsonConvert.DeserializeObject<List<JavCommonModelRequest>>(updated.Infos);
                        if (commonModels != null && commonModels.Count > 0)
                        {
                            await db.SaveCommonModels(commonModels);
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[RefreshVideo] SaveCommonModel error: {ex.Message}");
                    }
                }

                // Save updated video
                var saveRequest = new JavVideoSaveRequest
                {
                    Code = updated.Code,
                    Title = updated.Title,
                    Url = updated.Url ?? video.Url,
                    CoverImage = updated.CoverImage ?? video.CoverImage,
                    Uuid = updated.Uuid ?? video.Uuid,
                    Infos = updated.Infos ?? video.Infos,
                    Site = updated.Site ?? video.Site ?? 0,
                    ReleaseDate = updated.ReleaseDate ?? video.ReleaseDate,
                    FileNameWithoutExtension = updated.FileNameWithoutExtension ?? video.FileNameWithoutExtension
                };

                var saved = await db.SaveVideo(saveRequest);
                if (saved != null)
                {
                    updated.Id = saved.Id;
                }

                return updated;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"RefreshVideoAsync error: {ex.Message}");
            }

            return null;
        }

        /// <summary>
        /// 从 JavBus 搜索封面图，只更新 coverImage 字段，其他字段保持不变。
        /// 返回新的 coverImage URL，未找到则返回 null。
        /// </summary>
        public static async Task<string> RefreshCoverFromJavBusAsync(VideoResult video)
        {
            if (string.IsNullOrEmpty(video.Code)) return null;

            try
            {
                var searchResults = await SearchJavBusByCodeAsync(video.Code);
                if (searchResults == null || searchResults.Count == 0) return null;

                var matched = searchResults.FirstOrDefault(v =>
                    v.Code.Equals(video.Code, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v.PicUrl ?? v.CoverImage))
                    ?? searchResults.FirstOrDefault(v => !string.IsNullOrEmpty(v.PicUrl ?? v.CoverImage));

                var newCover = matched?.PicUrl ?? matched?.CoverImage;
                if (matched == null || string.IsNullOrEmpty(newCover)) return null;

                // 只更新 coverImage，其他字段保持原值
                var db = JavLibraryServices.Database;
                if (db == null) return null;

                var saveRequest = new JavVideoSaveRequest
                {
                    Code = video.Code,
                    Title = video.Title,
                    Url = video.Url,
                    CoverImage = newCover,
                    Uuid = video.Uuid,
                    Infos = video.Infos,
                    Site = video.Site ?? 0,
                    ReleaseDate = video.ReleaseDate,
                    FileNameWithoutExtension = video.FileNameWithoutExtension
                };

                await db.SaveVideo(saveRequest);
                return newCover;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"RefreshCoverFromJavBusAsync error: {ex.Message}");
            }

            return null;
        }

        public static async Task StartCombineAuto(string combineFile, string fileName, string ffmpeg, CancellationToken token)
        {
            using var p = new Process();
            p.StartInfo.UseShellExecute = false;
            p.StartInfo.CreateNoWindow = true;
            p.StartInfo.FileName = ffmpeg;
            p.StartInfo.Arguments = string.Format("-f concat -safe 0 -i \"{0}\" -c:v {1} -preset:v {2} \"{3}\"", combineFile, FolderSetting.FfmpegVideoCodec, FolderSetting.FfmpegPreset, fileName);
            p.StartInfo.RedirectStandardError = true;
            p.ErrorDataReceived += Output;

            p.Start();
            p.BeginErrorReadLine();
            await p.WaitForExitAsyncExtension(token);
        }

        public static async Task AutoCombineVideosUsingFFMPEG(List<string> files, string combineFile, string ffmpeg, string saveLocation, IProgress<int> progress, CancellationToken token)
        {
            var current = CalculateTotalTimeForAuto(files, ffmpeg);
            progress.Report(current);

            // 空列表 / 空路径防御：files.FirstOrDefault() 为 null 时 new FileInfo(null) 会 NRE
            if (files == null || files.Count == 0 || string.IsNullOrWhiteSpace(files[0]))
            {
                Debug.WriteLine("[FileManager.AutoCombineVideosUsingFFMPEG] 无待合并文件，跳过");
                return;
            }

            // LastIndexOf("-") < 0 时 Substring(0, -1) 抛 ArgumentOutOfRangeException：
            // 找不到分隔符则退回用「不含扩展名的全名」当目标名，绝不炸。
            var name = new FileInfo(files[0]).Name;
            var dashIdx = name.LastIndexOf("-");
            var baseName = dashIdx > 0 ? name.Substring(0, dashIdx) : Path.GetFileNameWithoutExtension(name);
            var targetFile = baseName + ".mp4";

            var fileName = Path.Combine(saveLocation, targetFile);

            if (File.Exists(fileName))
            {
                File.Delete(fileName);
            }

            await StartCombineAuto(combineFile, fileName, ffmpeg, token);
        }

        public static int CalculateTotalTimeForAuto(List<string> files, string ffmpeg)
        {
            int ret = 0;

            foreach (var file in files)
            {
                var fi = new FileInfo(file);
                ret += GetVideoDurationSeconds(fi.FullName, ffmpeg);
            }

            return ret;
        }

        public static int GetVideoDurationSeconds(string fName, string ffmpegLocation)
        {
            try
            {
                string fullName = fName;
                string command_line = " -i \"" + fullName + "\"";
                string duration = "";

                Utility.ExcuteProcess(ffmpegLocation, command_line, (s, t) => duration += (t.Data));

                duration = duration.Substring(duration.IndexOf("Duration") + 10);
                duration = duration.Substring(0, duration.IndexOf(","));

                var hour = int.Parse(duration.Split(':')[0]);
                var min = int.Parse(duration.Split(':')[1]);
                var sec = int.Parse(duration.Split(':')[2].Substring(0, duration.Split(':')[2].IndexOf(".")));

                return hour * 3600 + min * 60 + sec;
            }
            catch (Exception ex)
            {
                Log.Error($"[FileManager.GetVideoDurationSeconds] {ex.Message}");
                return 0;
            }
        }

        public static async Task SaveCookie(string rq, string website)
        {
            try
            {
                var db = JavLibraryServices.Database;
                if (db == null) return;

                await db.SaveCookie(website, rq);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"SaveCookie error: {ex.Message}");
            }
        }

        private static VideoResult ToVideoResult(JavVideo v) => new VideoResult
        {
            Id = v.Id,
            Code = v.Code,
            Title = v.Title,
            Actors = v.Actors ?? new List<string>(),
            Director = v.Director,
            Publisher = v.Publisher,
            CoverImage = v.CoverImage,
            Url = v.Url,
            Uuid = v.Uuid,
            Infos = v.Infos,
            PicUrl = v.PicUrl,
            AvLength = v.AvLength,
            LocalPic = v.LocalPic,
            Site = v.Site,
            ReleaseDate = v.ReleaseDate?.ToDateTime(TimeOnly.MinValue),
            FileNameWithoutExtension = v.FileNameWithoutExtension
        };

        private static VideoResult ToVideoResult(JavVideoSummary s) => new VideoResult
        {
            Id = s.Id,
            Code = s.Code,
            Title = s.Title,
            Actors = s.Actors ?? new List<string>(),
            Director = s.Director,
            Publisher = s.Publisher,
            CoverImage = s.CoverImage
        };

        private static JavVideoSaveRequest ToVideoSaveRequest(VideoResult v) => new JavVideoSaveRequest
        {
            Code = v.Code,
            Title = v.Title,
            Url = v.Url,
            CoverImage = v.CoverImage,
            Uuid = v.Uuid,
            Infos = v.Infos,
            Site = v.Site ?? 0,
            ReleaseDate = v.ReleaseDate,
            FileNameWithoutExtension = v.FileNameWithoutExtension
        };

        private static RenameSearchResult ToRenameSearchResult(JavRenameResult r) => new RenameSearchResult
        {
            OriginalPath = r.OriginalPath,
            NewPath = r.NewPath,
            MatchedCode = r.MatchedCode,
            HasSubtitle = r.HasSubtitle,
            Error = r.Error,
            IsSuccess = r.IsSuccess
        };

        public static async Task<Dictionary<string, List<MyFileInfoWin>>> GetGlobalDuplicatedFilesForMerge(List<string> folders, IProgress<(int total, int current, string message)> progress = null)
        {
            Dictionary<string, List<MyFileInfoWin>> ret = new();

            // 扫描目录统一来自 drives-config.json 的 drive × folder（folders 形参已废弃，保留仅兼容调用点）。
            var scanFolders = DriveConfigStore.GetScanFolders();
            int total = scanFolders.Count;
            int processed = 0;

            // 进度按文件夹统计：total = 文件夹数，current = 已完成文件夹数
            progress?.Report((total, processed, $"准备扫描 {total} 个文件夹"));

            foreach (var folder in scanFolders)
            {
                if (Directory.Exists(folder))
                {
                    var files = await Utility.GetFiles(folder: folder, sizeLimitGB: 0m, onlyVideo: true, allDirectory: false);

                    foreach (var file in files)
                    {
                        var match = Utility.AvCodeRegex.Match(file.Name);
                        if (match.Success)
                        {
                            var key = match.Value.ToUpperInvariant();

                            if (ret.ContainsKey(key))
                            {
                                ret[key].Add(MyFileInfoWin.FromFileInfo(file));
                            }
                            else
                            {
                                ret.Add(key, new List<MyFileInfoWin> { MyFileInfoWin.FromFileInfo(file) });
                            }
                        }
                    }
                }

                processed++;
                progress?.Report((total, processed, $"已扫 {processed}/{total} 个文件夹（{folder}）"));
            }

            return ret;
        }
    }
}