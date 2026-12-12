// Data/AppDbContext.cs
using FetchVideo.Models;
using Microsoft.EntityFrameworkCore;

namespace FetchVideo.Data;

// 一个csproj →对应→ 一个数据库 →对应→ 一个 DbContext
public class AppDbContext : DbContext
{
    // ✅ 新增：无参构造函数（给 EF 工具用的）
    public AppDbContext() { }
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        // ✅ 新增：EF 工具运行时用这个连接字符串
        if (!optionsBuilder.IsConfigured)
        {
            optionsBuilder.UseSqlite("Data Source=data/app.db");
        }
    }

    // 全局唯一配置表（永远只有一条记录）
    public DbSet<ScheduleConfig> ScheduleConfigs => Set<ScheduleConfig>();
    public DbSet<LinkItem> LinkItems { get; set; }

    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // 保证 Key 唯一（其实我们永远只用 GlobalTriggerTimes 这一个 key）
        modelBuilder.Entity<ScheduleConfig>()
            .HasIndex(x => x.Key)
            .IsUnique();

        //modelBuilder.Entity<LinkItem>().ToTable("LinkItems");  // 表名
        modelBuilder.Entity<LinkItem>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.RoomId).IsRequired().HasMaxLength(500);
            entity.Property(e => e.Duration).HasDefaultValue(2);
            entity.Property(e => e.IsSubscribed).HasDefaultValue(false);
            // 新增
            entity.Property(e => e.LastRecordedAt)
                  .HasColumnType("DATETIME")   // SQLite 中 DATETIME 实际存 TEXT，但 EF 会处理
                  .IsRequired(false);          // 可空

            // 平台字段：用 int 存储，默认 Bilibili=0（兼容旧数据）
            entity.Property(e => e.Platform)
                  .HasConversion<int>()
                  .HasDefaultValue(LivePlatform.Bilibili);
        });

        base.OnModelCreating(modelBuilder);
    }
}
