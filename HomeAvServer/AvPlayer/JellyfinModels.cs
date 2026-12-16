using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace HomeAvServer.AvPlayer;

// Jellyfin/Emby 兼容 DTO。序列化统一 camelCase（jellyfin 默认），敏感字段不落日志。

public static class JellyfinJson
{
    // Jellyfin/Emby 的 API 响应字段是 PascalCase，且不输出 null 字段（WhenWritingNull）。
    public static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(object o) => JsonSerializer.Serialize(o, Options);
    public static void Write(HttpContext ctx, object o) => ctx.Response.WriteAsJsonAsync(o, Options, ctx.RequestAborted);
}

public sealed class SystemInfoDto
{
    public string ServerName { get; set; } = "";
    public string Version { get; set; } = "10.0.0.0";
    public string Id { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string OperatingSystem { get; set; } = "";
    public string? LocalAddress { get; set; }
    public string? WanAddress { get; set; }
    public bool HasUpdateAvailable { get; set; }
    public bool SupportsRemoteAccess { get; set; }
}

public sealed class UserPolicyDto
{
    public bool IsAdministrator { get; set; } = true;
    public bool EnableContentDeletion { get; set; }
}

public sealed class UserDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ServerId { get; set; } = "";
    public string ServerName { get; set; } = "";
    public bool HasPassword { get; set; } = true;
    public UserPolicyDto Policy { get; set; } = new();
}

public sealed class AuthResultDto
{
    public UserDto User { get; set; } = new();
    public string AccessToken { get; set; } = "";
    public string ServerId { get; set; } = "";
}

public sealed class PersonDto
{
    public string Name { get; set; } = "";
    public string? Id { get; set; }
    public string Type { get; set; } = "Actor";
    public string Role { get; set; } = "";
}

public sealed class StudioDto
{
    public string Name { get; set; } = "";
    public string? Id { get; set; }
}

public sealed class MediaStreamDto
{
    public string Type { get; set; } = "Video";
    public int Index { get; set; }
    public bool IsDefault { get; set; } = true;
    public string? Codec { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
}

public sealed class BaseItemDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? OriginalTitle { get; set; }
    public string? SortName { get; set; }
    public string? ServerId { get; set; }
    public string? Etag { get; set; }
    public DateTime? DateCreated { get; set; }
    public string Type { get; set; } = "Movie";
    public string MediaType { get; set; } = "Video";
    public string? Path { get; set; }
    public string? ParentId { get; set; }
    public string? LocationType { get; set; }
    public int? IndexNumber { get; set; }
    public int? ProductionYear { get; set; }
    public string? CollectionType { get; set; }
    public List<string>? Genres { get; set; }
    public List<StudioDto>? Studios { get; set; }
    public List<PersonDto>? People { get; set; }
    public Dictionary<string, string>? ImageTags { get; set; }
    public long? RunTimeTicks { get; set; }
    public string? Overview { get; set; }
    public bool IsFolder { get; set; }
    public string? Container { get; set; }
    public long? Size { get; set; }
    public int? ChildCount { get; set; }
    public int? RecursiveItemCount { get; set; }
    public List<MediaSourceDto>? MediaSources { get; set; }
    public UserDataDto? UserData { get; set; }
}

/// <summary>用户观看状态（Infuse 索引会读取；缺失时部分版本会报索引失败）。</summary>
public sealed class UserDataDto
{
    public bool Played { get; set; }
    public int PlayCount { get; set; }
    public long PlaybackPositionTicks { get; set; }
    public bool IsFavorite { get; set; }
    public string? Key { get; set; }
    public DateTime? LastPlayedDate { get; set; }
}

public sealed class MediaSourceDto
{
    public string Id { get; set; } = "";
    public string? Path { get; set; }
    public string? Container { get; set; }
    public long? Size { get; set; }
    public string? Name { get; set; }
    public long? RunTimeTicks { get; set; }
    public bool SupportsDirectPlay { get; set; } = true;
    public bool SupportsDirectStream { get; set; } = true;
    public bool SupportsTranscoding { get; set; }
    public bool IsRemote { get; set; }
    public string? DirectStreamUrl { get; set; }
    public string? DefaultMediaSourceId { get; set; }
    public List<MediaStreamDto>? MediaStreams { get; set; }
}

public sealed class PlaybackInfoDto
{
    public List<MediaSourceDto> MediaSources { get; set; } = new();
    public string PlaySessionId { get; set; } = "";
}

public sealed class QueryResultDto
{
    public List<BaseItemDto> Items { get; set; } = new();
    public int TotalRecordCount { get; set; }
}