using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace SharpProxySQL.Data;

/// <summary>仅供 dotnet-ef 设计时使用，不读取应用配置，避免迁移时触碰生产库。</summary>
public sealed class AppDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        // 可用环境变量指定设计时库路径；未指定时落在临时目录，避免误写真实数据文件。
        var path = Environment.GetEnvironmentVariable("SPS_Database__Path");
        if (string.IsNullOrWhiteSpace(path))
            path = Path.Combine(Path.GetTempPath(), "sharpproxysql-design.db");
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={path}")
            .AddInterceptors(new AuditingInterceptor())
            .Options;
        return new AppDbContext(options);
    }
}
