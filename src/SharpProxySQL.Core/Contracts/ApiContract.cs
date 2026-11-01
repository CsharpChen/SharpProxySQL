namespace SharpProxySQL.Core.Contracts;

/// <summary>统一响应包装：Code=0 表示成功，其余见 <see cref="ErrorCodes"/>（设计 6.1）。</summary>
public sealed record ApiResponse<T>(int Code, string Message, T? Data)
{
    /// <summary>成功响应，Code 固定为 0。</summary>
    public static ApiResponse<T> Ok(T? data, string message = "ok") => new(0, message, data);
    /// <summary>失败响应，Data 恒为 default。</summary>
    public static ApiResponse<T> Fail(int code, string message) => new(code, message, default);
}

/// <summary>业务错误码：前三位沿用 HTTP 语义，后两位区分同状态下的细分原因（设计 6.2）。</summary>
public static class ErrorCodes
{
    public const int Ok = 0;
    public const int Validation = 40001;
    public const int Unauthorized = 401;
    public const int NotFound = 40400;
    public const int Conflict = 40900;
    public const int HasDependents = 40901;
    public const int Concurrent = 40902;
    public const int RuleViolation = 42200;
    public const int TooManyRequests = 42900;
    public const int Internal = 50000;
}

/// <summary>可预期的业务异常；由 API 中间件映射为对应响应码（设计 6.5），不记录为 500。</summary>
public sealed class BusinessException : Exception
{
    public int Code { get; }

    public BusinessException(int code, string message) : base(message) => Code = code;
    /// <summary>未指定错误码时按规则校验失败（42200）处理。</summary>
    public BusinessException(string message) : this(ErrorCodes.RuleViolation, message) { }
}

/// <summary>面向前端的中文提示文案，集中维护以便前后端措辞一致。</summary>
public static class Messages
{
    public const string ProjectNotFound = "项目不存在或已删除";
    public const string ProjectNameExists = "项目名已存在（大小写不敏感）";
    public const string ProjectDeleteBlocked =
        "项目下存在连接、复制关系或代理账号，无法删除。请先清理该项目的数据库连接、复制关系与代理连接账号；代理账号可前往『用户管理』页面删除后重试";
    public const string ConnectionNotFound = "连接不存在";
    public const string UserNotFound = "用户不存在";
    public const string AdminNotFound = "管理员账号不存在";
    public const string MustTestBeforeSave = "请先测试连接，测试成功后才能保存";
    public const string OnlyOneMaster = "每个项目只允许一个主库";
    public const string RoleImmutable = "角色不可修改，请删除后重建";
    public const string LastAdmin = "不能停用或删除最后一个启用的管理员账号";
    public const string LastAdminDelete = "不能删除最后一个启用的管理员账号";
    public const string NoReplicationRelation = "该项目尚未建立复制关系";
    public const string InternalError = "服务器内部错误";
}
