using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SharpProxySQL.Core.Entities;

namespace SharpProxySQL.Data;

/// <summary>把 DateTimeOffset 统一存为 UTC ISO 字符串，保证 SQLite 中可比较、可排序（设计 5.2 / 6.4）。</summary>
public sealed class UtcDateTimeOffsetConverter : ValueConverter<DateTimeOffset, string>
{
    public UtcDateTimeOffsetConverter() : base(
        value => value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
        value => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal))
    {
    }
}

/// <summary>可空时间列使用同一转换，null 原样落库。</summary>
public sealed class UtcNullableDateTimeOffsetConverter : ValueConverter<DateTimeOffset?, string?>
{
    private static readonly UtcDateTimeOffsetConverter Inner = new();

    public UtcNullableDateTimeOffsetConverter() : base(
        value => value == null ? null : (string)Inner.ConvertToProvider(value.Value)!,
        value => value == null ? null : (DateTimeOffset?)Inner.ConvertFromProvider(value)!)
    {
    }
}

/// <summary>字符串集合以 JSON 数组存储（如 ProxyUser.AllowedIps），空值回退为空集合。</summary>
public sealed class StringListConverter : ValueConverter<List<string>, string>
{
    public StringListConverter() : base(
        value => JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
        value => string.IsNullOrWhiteSpace(value)
            ? new List<string>()
            : JsonSerializer.Deserialize<List<string>>(value, (JsonSerializerOptions?)null) ?? new List<string>())
    {
    }
}

/// <summary>
/// 集合列必须显式提供比较器，否则 EF 只按引用判断变更：对 AllowedIps 原地增删会被漏检，
/// 且模型校验会在启动期输出“no value comparer”警告；这里按元素顺序比较并返回副本快照（设计 5.2）。
/// </summary>
public sealed class StringListComparer : ValueComparer<List<string>>
{
    public static readonly StringListComparer Instance = new();

    public StringListComparer() : base(
        (left, right) => left == null ? right == null : right != null && left.SequenceEqual(right),
        value => value == null ? 0 : value.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
        value => value == null ? new List<string>() : value.ToList())
    {
    }
}

/// <summary>EF Core 上下文：SQLite 存储控制面全部配置与审计数据。</summary>
public sealed class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Connection> Connections => Set<Connection>();
    public DbSet<ProxyUser> Users => Set<ProxyUser>();
    public DbSet<AdminUser> AdminUsers => Set<AdminUser>();
    public DbSet<ReplicationRelation> ReplicationRelations => Set<ReplicationRelation>();
    public DbSet<ReplicationLink> ReplicationLinks => Set<ReplicationLink>();
    public DbSet<RoutingConfig> RoutingConfigs => Set<RoutingConfig>();
    public DbSet<RoutingWeight> RoutingWeights => Set<RoutingWeight>();
    public DbSet<RoutingRule> RoutingRules => Set<RoutingRule>();
    public DbSet<FailoverConfig> FailoverConfigs => Set<FailoverConfig>();
    public DbSet<FailoverCandidate> FailoverCandidates => Set<FailoverCandidate>();
    public DbSet<SqlLog> SqlLogs => Set<SqlLog>();
    public DbSet<GlobalSetting> GlobalSettings => Set<GlobalSetting>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // 全局约定，避免每个实体属性重复声明时间转换。
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcDateTimeOffsetConverter>();
        configurationBuilder.Properties<DateTimeOffset?>().HaveConversion<UtcNullableDateTimeOffsetConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // 所有外键统一 Restrict：禁止静默级联，删除顺序由业务层显式控制（设计 5.4）。
        modelBuilder.Entity<Project>(entity =>
        {
            entity.ToTable("Projects");
            // NOCASE 保证“项目名唯一”按大小写不敏感判定（设计 9.3）。
            entity.Property(e => e.Name).IsRequired().UseCollation("NOCASE");
            entity.HasIndex(e => e.Name).IsUnique().HasDatabaseName("ux_projects_name");
            entity.Property(e => e.DisplayName).IsRequired();
            entity.Property(e => e.Note).IsRequired();
        });

        modelBuilder.Entity<Connection>(entity =>
        {
            entity.ToTable("Connections");
            entity.Property(e => e.Name).IsRequired();
            entity.Property(e => e.Role).IsRequired();
            entity.Property(e => e.Server).IsRequired();
            entity.Property(e => e.Database).IsRequired();
            entity.Property(e => e.Uid).IsRequired();
            entity.Property(e => e.ConnectionStringCipher).IsRequired();
            entity.Property(e => e.Charset).IsRequired();
            entity.HasIndex(e => new { e.ProjectId, e.Name }).IsUnique().HasDatabaseName("ux_conn_name");
            // 过滤唯一索引：仅对 Role='master' 生效，从库数量不受限。
            entity.HasIndex(e => e.ProjectId).IsUnique()
                .HasDatabaseName("ux_conn_master")
                .HasFilter("\"Role\" = 'master'");
            entity.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ProxyUser>(entity =>
        {
            entity.ToTable("Users");
            entity.Property(e => e.Username).IsRequired();
            entity.Property(e => e.MysqlAuthString).IsRequired();
            entity.Property(e => e.AllowedIps)
                .HasConversion(new StringListConverter())
                .Metadata.SetValueComparer(StringListComparer.Instance);
            entity.HasIndex(e => new { e.ProjectId, e.Username }).IsUnique().HasDatabaseName("ux_users_project_username");
            entity.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AdminUser>(entity =>
        {
            entity.ToTable("AdminUsers");
            entity.Property(e => e.Username).IsRequired();
            entity.Property(e => e.PasswordHash).IsRequired();
            entity.HasIndex(e => e.Username).IsUnique().HasDatabaseName("ux_admin_username");
        });

        modelBuilder.Entity<ReplicationRelation>(entity =>
        {
            entity.ToTable("ReplicationRelations");
            // 每个项目只维护一条复制关系，主从拓扑通过 ReplicationLinks 展开。
            entity.HasIndex(e => e.ProjectId).IsUnique().HasDatabaseName("ux_repl_project");
            entity.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Connection>().WithMany().HasForeignKey(e => e.MasterConnId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ReplicationLink>(entity =>
        {
            entity.ToTable("ReplicationLinks");
            entity.HasIndex(e => new { e.RelationId, e.SlaveConnId }).IsUnique().HasDatabaseName("ux_repl_link");
            entity.HasOne<ReplicationRelation>().WithMany().HasForeignKey(e => e.RelationId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Connection>().WithMany().HasForeignKey(e => e.SlaveConnId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RoutingConfig>(entity =>
        {
            entity.ToTable("RoutingConfigs");
            entity.Property(e => e.Strategy).IsRequired();
            entity.HasIndex(e => e.ProjectId).IsUnique().HasDatabaseName("ux_routing_project");
            entity.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RoutingWeight>(entity =>
        {
            entity.ToTable("RoutingWeights");
            entity.HasIndex(e => new { e.ProjectId, e.ConnectionId }).IsUnique().HasDatabaseName("ux_weight_project_conn");
            entity.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Connection>().WithMany().HasForeignKey(e => e.ConnectionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RoutingRule>(entity =>
        {
            entity.ToTable("RoutingRules");
            entity.Property(e => e.Name).IsRequired();
            entity.Property(e => e.MatchType).IsRequired();
            entity.Property(e => e.Pattern).IsRequired();
            entity.Property(e => e.Target).IsRequired();
            entity.Property(e => e.SqlMode).IsRequired();
            entity.HasIndex(e => new { e.ProjectId, e.Id }).HasDatabaseName("ix_routing_rules_project");
            // 每项目每个内置 Key 至多一条覆盖行（BuiltinKey 为 null 的自定义规则不受约束）。
            entity.HasIndex(e => new { e.ProjectId, e.BuiltinKey }).IsUnique()
                .HasDatabaseName("ux_routing_rules_project_builtin");
            entity.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FailoverConfig>(entity =>
        {
            entity.ToTable("FailoverConfigs");
            entity.Property(e => e.Mode).IsRequired();
            entity.HasIndex(e => e.ProjectId).IsUnique().HasDatabaseName("ux_failover_project");
            entity.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FailoverCandidate>(entity =>
        {
            entity.ToTable("FailoverCandidates");
            entity.HasIndex(e => new { e.ProjectId, e.ConnectionId }).IsUnique().HasDatabaseName("ux_candidate_project_conn");
            entity.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Connection>().WithMany().HasForeignKey(e => e.ConnectionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SqlLog>(entity =>
        {
            entity.ToTable("SqlLogs");
            entity.Property(e => e.Username).IsRequired();
            entity.Property(e => e.SqlText).IsRequired();
            entity.Property(e => e.SqlType).IsRequired();
            // 索引对应审计页的时间、用户、目标筛选条件（设计 15.6）。
            entity.HasIndex(e => new { e.ProjectId, e.CreatedAt }).HasDatabaseName("ix_sql_logs_project_time");
            entity.HasIndex(e => new { e.ProjectId, e.Username }).HasDatabaseName("ix_sql_logs_project_user");
            entity.HasIndex(e => new { e.ProjectId, e.TargetName }).HasDatabaseName("ix_sql_logs_project_target");
        });

        modelBuilder.Entity<GlobalSetting>(entity =>
        {
            entity.ToTable("GlobalSettings");
            // 以 Key 作主键，初始化与更新天然幂等。
            entity.HasKey(e => e.Key);
            entity.Property(e => e.Key).IsRequired();
            entity.Property(e => e.Value).IsRequired();
        });
    }
}
