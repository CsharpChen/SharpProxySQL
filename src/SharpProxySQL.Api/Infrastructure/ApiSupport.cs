using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using SharpProxySQL.Core.Contracts;

namespace SharpProxySQL.Api.Infrastructure;

/// <summary>统一响应包装 {code,message,data}，业务失败默认仍用 HTTP 200（设计 6.1 / 6.5）。</summary>
public static class ApiResults
{
    /// <summary>成功响应，code=0；HTTP 状态固定 200。</summary>
    public static IResult Ok(object? data = null, string message = "ok") =>
        Results.Json(new ApiResponse<object?>(ErrorCodes.Ok, message, data));

    /// <summary>业务失败响应，HTTP 仍为 200，由前端按 code 提示。</summary>
    public static IResult Fail(int code, string message) =>
        Results.Json(new ApiResponse<object?>(code, message, null));

    /// <summary>鉴权失败是唯一使用 HTTP 401 的场景，前端据此清 token 并跳登录（设计 6.1）。</summary>
    public static IResult Unauthorized(string message = "登录已过期，请重新登录") =>
        Results.Json(new ApiResponse<object?>(ErrorCodes.Unauthorized, message, null), statusCode: 401);
}

/// <summary>Outputs UTC ISO 8601 with a trailing Z (design 6.4).</summary>
public sealed class UtcDateTimeOffsetJsonConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        DateTimeOffset.Parse(reader.GetString() ?? "", System.Globalization.CultureInfo.InvariantCulture);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
}

/// <summary>可空时间输出同一 UTC 格式，null 原样写 null（设计 6.4）。</summary>
public sealed class UtcNullableDateTimeOffsetJsonConverter : JsonConverter<DateTimeOffset?>
{
    public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null
            ? null
            : DateTimeOffset.Parse(reader.GetString() ?? "", System.Globalization.CultureInfo.InvariantCulture);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
    }
}

/// <summary>Wraps every unhandled exception into the documented envelope (design 6.5).</summary>
public sealed class ApiExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ApiExceptionMiddleware> _logger;

    public ApiExceptionMiddleware(RequestDelegate next, ILogger<ApiExceptionMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    /// <summary>异常统一转成 {code,message,data}；未知异常记日志后返回通用 500 文案，不泄露堆栈。</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (BusinessException ex)
        {
            // 业务错误沿用 HTTP 200，由前端按 code 分支处理（设计 6.5）。
            await WriteAsync(context, new ApiResponse<object?>(ex.Code, ex.Message, null), 200);
        }
        catch (DbUpdateException ex) when (TryMapConstraint(ex, out var message))
        {
            // 唯一索引冲突转成可读中文，避免把 SQLite 原始错误暴露给前端。
            await WriteAsync(context, new ApiResponse<object?>(ErrorCodes.Conflict, message, null), 200);
        }
        catch (BadHttpRequestException ex)
        {
            await WriteAsync(context,
                new ApiResponse<object?>(ErrorCodes.Validation, ex.Message, null), 200);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Client went away.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "未处理异常 TraceId={TraceId} {Method} {Path}",
                context.TraceIdentifier, context.Request.Method, context.Request.Path);
            await WriteAsync(context,
                new ApiResponse<object?>(ErrorCodes.Internal, Messages.InternalError, null), 500);
        }
    }

    private static async Task WriteAsync(HttpContext context, object body, int statusCode)
    {
        // 响应已开始（如流式写）时无法再改状态码与内容，直接放弃包装。
        if (context.Response.HasStarted) return;
        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsJsonAsync(body);
    }

    /// <summary>把唯一索引名映射为可读冲突提示；未命中返回 false，交给通用 500 分支（设计 6.5）。</summary>
    private static bool TryMapConstraint(DbUpdateException ex, out string message)
    {
        var text = (ex.InnerException?.Message ?? "") + " " + ex.Message;
        if (text.Contains("ux_projects_name", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Projects.Name", StringComparison.OrdinalIgnoreCase))
        {
            message = Messages.ProjectNameExists;
            return true;
        }
        if (text.Contains("ux_users_project_username", StringComparison.OrdinalIgnoreCase))
        {
            message = "用户名已存在";
            return true;
        }
        if (text.Contains("ux_conn_name", StringComparison.OrdinalIgnoreCase))
        {
            message = "连接名称在该项目内已存在";
            return true;
        }
        if (text.Contains("ux_conn_master", StringComparison.OrdinalIgnoreCase))
        {
            message = Messages.OnlyOneMaster;
            return true;
        }
        if (text.Contains("ux_admin_username", StringComparison.OrdinalIgnoreCase))
        {
            message = "用户名已存在";
            return true;
        }
        message = "";
        return false;
    }
}
