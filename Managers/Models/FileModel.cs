using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Managers.Helper;
using Newtonsoft.Json;

namespace Managers.Models
{
    public class FileModel
    {
    }

    public class RenameSearchResult
    {
        [JsonProperty("originalPath")]
        public string OriginalPath { get; set; }

        [JsonProperty("newPath")]
        public string NewPath { get; set; }

        [JsonProperty("matchedCode")]
        public string MatchedCode { get; set; }

        [JsonProperty("hasSubtitle")]
        public bool HasSubtitle { get; set; }

        [JsonProperty("error")]
        public string Error { get; set; }

        [JsonProperty("isSuccess")]
        public bool IsSuccess { get; set; }
    }

    public class RenameBatchResult
    {
        [JsonProperty("total")]
        public int Total { get; set; }

        [JsonProperty("success")]
        public int Success { get; set; }

        [JsonProperty("failed")]
        public int Failed { get; set; }

        [JsonProperty("results")]
        public List<RenameSearchResult> Results { get; set; }
    }

    /// <summary>
    /// 单个文件的批量重命名决策。由 <c>FileManager.ResolveRenameTargetAsync</c> 生成，
    /// 供本地解析或经 <c>/api/rename/resolve</c> 远端解析后，交由 <c>BatchRenameCoreAsync</c>
    /// 做本地移动。解析只依据文件名里的番号 + DB/搜索，不访问文件本体。
    /// </summary>
    public class RenameTarget
    {
        [JsonProperty("shouldRename")]
        public bool ShouldRename { get; set; }

        [JsonProperty("newNameWithoutExt")]
        public string NewNameWithoutExt { get; set; }

        [JsonProperty("matchedCode")]
        public string MatchedCode { get; set; }

        [JsonProperty("hasSubtitle")]
        public bool HasSubtitle { get; set; }

        // 重命名要用到的扩展名：DB 命中时用解析结果里的（已小写），回退路径保持原文件扩展名。
        [JsonProperty("extension")]
        public string Extension { get; set; }

        // 供调用方打印进度的日志行（"匹配成功 / JavBus搜索成功 / 跳过" 之类）。
        [JsonProperty("message")]
        public string Message { get; set; }
    }

    public class VideoResult
    {
        [JsonProperty("id")]
        public int Id { get; set; }

        [JsonProperty("code")]
        public string Code { get; set; }

        [JsonProperty("title")]
        public string Title { get; set; }

        [JsonProperty("actors")]
        public List<string> Actors { get; set; }

        [JsonProperty("director")]
        public string Director { get; set; }

        [JsonProperty("publisher")]
        public string Publisher { get; set; }

        [JsonProperty("coverImage")]
        public string CoverImage { get; set; }

        [JsonProperty("url")]
        public string Url { get; set; }

        [JsonProperty("uuid")]
        public string Uuid { get; set; }

        [JsonProperty("infos")]
        public string Infos { get; set; }

        [JsonProperty("picUrl")]
        public string PicUrl { get; set; }

        [JsonProperty("avLength")]
        public int? AvLength { get; set; }

        [JsonProperty("localPic")]
        public string LocalPic { get; set; }

        [JsonProperty("site")]
        public int? Site { get; set; }

        [JsonProperty("releaseDate")]
        public DateTime? ReleaseDate { get; set; }

        [JsonProperty("fileNameWithoutExtension")]
        public string FileNameWithoutExtension { get; set; }
    }

    public class VideoSaveRequest
    {
        [JsonProperty("code")]
        public string Code { get; set; }

        [JsonProperty("title")]
        public string Title { get; set; }

        [JsonProperty("url")]
        public string Url { get; set; }

        [JsonProperty("coverImage")]
        public string CoverImage { get; set; }

        [JsonProperty("uuid")]
        public string Uuid { get; set; }

        [JsonProperty("infos")]
        public string Infos { get; set; }

        [JsonProperty("site")]
        public int Site { get; set; }

        [JsonProperty("releaseDate")]
        public DateTime? ReleaseDate { get; set; }

        [JsonProperty("fileNameWithoutExtension")]
        public string FileNameWithoutExtension { get; set; }
    }

    public class CommonModelRequest
    {
        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("url")]
        public string Url { get; set; }

        [JsonProperty("type")]
        public int Type { get; set; }

        [JsonProperty("site")]
        public int Site { get; set; }
    }

    public class CookieSaveRequest
    {
        [JsonProperty("website")]
        public string Website { get; set; }

        [JsonProperty("content")]
        public string Content { get; set; }
    }
    public class PlayTabFileItem
    {
        public string FilePath { get; set; }
        public string Code { get; set; }
        public string Title { get; set; }
        public List<string> Actors { get; set; }
        public string Director { get; set; }
        public string Publisher { get; set; }
        public string CoverImage { get; set; }
        /// <summary>类型（DB genres），供客户端按类型筛选。</summary>
        public List<string> Genres { get; set; }
    }

    public class DatabaseMetadata
    {
        [JsonProperty("directors")]
        public List<string> Directors { get; set; }

        [JsonProperty("actors")]
        public List<string> Actors { get; set; }

        [JsonProperty("publishers")]
        public List<string> Publishers { get; set; }
    }
    public class MyFileInfoWin
    {
        public string FullName { get; set; }
        public string Extension { get; set; }
        public long Length { get; set; }
        public string Name { get; set; }
        public string LengthStr { get; set; }
        public bool IsChinese { get; set; }
        public DateTime CreateDate { get; set; }
        public string Folder { get; set; }
        public int PlayTimes { get; set; }
        public bool SetNotPlayed { get; set; }
        public List<string> Thumnails { get; set; }
        public string NewFullName { get; set; }
        public bool ChangeName { get; set; }
        public bool IsDelete { get; set; }
        public bool IsRemote { get; set; }
        public bool IsAv => Utility.AvCodeRegex.IsMatch(Name);
        public string AvId => Utility.AvCodeRegex.Match(Name).Value.ToUpperInvariant();

        public static MyFileInfoWin FromFileInfo(FileInfo file)
        {
            return new MyFileInfoWin()
            {
                CreateDate = file.CreationTime,
                Extension = file.Extension,
                Folder = file.DirectoryName,
                FullName = file.FullName,
                IsChinese = file.Name.Contains("-C.", StringComparison.OrdinalIgnoreCase),
                Length = file.Length,
                LengthStr = Utility.GetAutoSizeString(file.Length, 1),
                Name = file.Name,
                Thumnails = new List<string>()
            };
        }
    }

    public class MyDirectoryInfo
    {
        public string FullName { get; set; }
        public string Name { get; set; }
        public MyDirectoryInfo Parent { get; set; }
    }
}
