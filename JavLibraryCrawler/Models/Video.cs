namespace JavLibraryCrawler.Models;

public class Video
{
    /// <summary>
    /// 数据库主键ID
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// 番号
    /// </summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// 名称
    /// </summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// 演员列表
    /// </summary>
    public List<string> Actors { get; set; } = new();

    /// <summary>
    /// 导演
    /// </summary>
    public string? Director { get; set; }

    /// <summary>
    /// 出版商
    /// </summary>
    public string? Publisher { get; set; }

    /// <summary>
    /// 制作商
    /// </summary>
    public string? Studio { get; set; }

    /// <summary>
    /// 系列
    /// </summary>
    public string? Series { get; set; }

    /// <summary>
    /// 发布日期
    /// </summary>
    public DateOnly? ReleaseDate { get; set; }

    /// <summary>
    /// 网址
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// 分类列表
    /// </summary>
    public List<string> Genres { get; set; } = new();

    /// <summary>
    /// 封面图片URL
    /// </summary>
    public string? CoverImage { get; set; }

    /// <summary>
    /// 缩略图URL列表
    /// </summary>
    public List<string> SampleImages { get; set; } = new();

    /// <summary>
    /// UUID，来自 JavLibrary 的唯一标识
    /// </summary>
    public string? Uuid { get; set; }

    /// <summary>
    /// Infos 原始 JSON 字符串，包含演员/分类等结构化信息
    /// </summary>
    public string? Infos { get; set; }

    /// <summary>
    /// 封面图 URL（与 CoverImage 可能不同源）
    /// </summary>
    public string? PicUrl { get; set; }

    /// <summary>
    /// 视频时长（秒）
    /// </summary>
    public int? AvLength { get; set; }

    /// <summary>
    /// 本地封面图路径
    /// </summary>
    public string? LocalPic { get; set; }

    /// <summary>
    /// 数据来源站点枚举 (0=JavLibrary, 1=JavBus)
    /// </summary>
    public int? Site { get; set; }

    /// <summary>
    /// 不含扩展名的文件名
    /// </summary>
    public string? FileNameWithoutExtension { get; set; }
}

public class VideoPageResult
{
    public List<Video> Videos { get; set; } = new();
    public int CurrentPage { get; set; }
    public int TotalPages { get; set; }
    public int TotalCount { get; set; }
}

/// <summary>
/// 保存视频请求
/// </summary>
public class VideoSaveRequest
{
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string? CoverImage { get; set; }
    public string? Uuid { get; set; }
    public string? Infos { get; set; }
    public int Site { get; set; }
    public DateTime? ReleaseDate { get; set; }
    public string? FileNameWithoutExtension { get; set; }
}

/// <summary>
/// 保存 CommonModel 请求
/// </summary>
public class CommonModelRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Url { get; set; }
    /// <summary>
    /// 0=None, 1=Category, 2=Actress, 3=Director, 4=Publisher, 5=Company, 6=Series, 7=Prefix
    /// </summary>
    public int Type { get; set; }
    /// <summary>
    /// 0=JavLibrary, 1=JavBus
    /// </summary>
    public int Site { get; set; }
}

/// <summary>
/// 保存 Cookie 请求
/// </summary>
public class CookieSaveRequest
{
    /// <summary>
    /// "JavLibrary" 或 "JavBus"
    /// </summary>
    public string Website { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
}