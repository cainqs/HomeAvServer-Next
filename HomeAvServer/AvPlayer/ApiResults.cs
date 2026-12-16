using Microsoft.AspNetCore.Http;

namespace HomeAvServer.AvPlayer;

/// <summary>
/// 统一错误响应 helper（§2.2）：JSON 形态与旧代码逐字节一致（{ error = "..." }），
/// 仅收敛 ManagementApi 中 20+ 处 500 / 28 处 400 的重复模板。
/// 本文件经 `HomeAvServer/AvPlayer/*.cs` 通配源链接进 WinForms 与 Headless 两个程序集。
/// </summary>
public static class ErrorResults
{
    public static IResult Internal(Exception ex) => Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);

    public static IResult BadRequest(string message) => Results.Json(new { error = message }, statusCode: StatusCodes.Status400BadRequest);

    public static IResult Unauthorized(string message) => Results.Json(new { error = message }, statusCode: StatusCodes.Status401Unauthorized);

    public static IResult Forbidden(string message) => Results.Json(new { error = message }, statusCode: StatusCodes.Status403Forbidden);
}
