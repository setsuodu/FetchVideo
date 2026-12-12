namespace FetchVideo.Models;

/// <summary>
/// 直播平台枚举（存进 SQLite 时用 int）
/// </summary>
public enum LivePlatform
{
    Bilibili = 0,   // 默认，兼容旧数据
    Douyu = 1,
    Douyin = 2
}
