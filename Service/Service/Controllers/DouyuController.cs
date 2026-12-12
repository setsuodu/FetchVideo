using FetchVideo.Models;
using FetchVideo.Services;
using FetchVideo.Utils;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FetchVideo.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DouyuController : ControllerBase
{
    private readonly ISharedService _sharedService;
    private readonly string _downloadPath;
    private readonly FFmpegManager ffManager;

    private const string Did = "10000000000000000000000000001501";
    private const string DouyuCookie = "";

    public DouyuController(ISharedService sharedService)
    {
        _sharedService = sharedService;
        _downloadPath = sharedService._downloadPath;
        ffManager = sharedService._ffManager;
    }

    [HttpGet("get_douyu_live")]
    public async Task<FFmpegTaskDto> LiveRecord(string url, int minute, bool subscribe = false)
    {
        // 1. 获取真实房间号、主播名、开播状态
        var (realRoomId, anchorName, isLive) = await GetRoomBaseInfoAsync(url);
        if (!isLive)
            throw new Exception($"斗鱼房间 {realRoomId} ({anchorName}) 当前未开播");

        // 2. 新版 getEncryption + getH5PlayV1 获取真实 FLV 流地址
        string flvUrl = await GetDouyuRealFlvUrlAsync(realRoomId);
        if (string.IsNullOrEmpty(flvUrl))
            throw new Exception("获取斗鱼真实直播流地址失败");

        // 3. 输出路径
        int second = minute * 60;
        string dateFolder = DateTime.Now.ToString("yyyy-MM-dd");
        string desktopPath = Path.Combine(_downloadPath, dateFolder);
        if (!Directory.Exists(desktopPath))
            Directory.CreateDirectory(desktopPath);

        string safeName = Shared.MakeFileNameSafe(anchorName);
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string outputFile = Path.Combine(desktopPath, $"【斗鱼】{safeName}_{timestamp}.mp4");

        // 4. 启动 FFmpeg
        string referer = new UriBuilder("https", "douyu.com") { Path = $"/{realRoomId}" }.Uri.ToString();
        string command = $"-headers \"Referer: {referer}\r\nUser-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36\" -i \"{flvUrl}\" -t {second} -c copy -movflags +faststart \"{outputFile}\" -y";
        Console.WriteLine($"[斗鱼] FFmpeg命令: {command}");

        var task = ffManager.StartFFmpeg(command, safeName, realRoomId, minute);

        // 5. 入库与订阅状态同步
        LinkItem link = new LinkItem
        {
            Name = $"【斗鱼】{safeName}",
            RoomId = realRoomId,
            Platform = LivePlatform.Douyu,
            IsSubscribed = false,
            UidStatus = "success",
            UidFetchedAt = DateTime.UtcNow
        };
        await _sharedService.AddNewLiveRoom(link);

        if (subscribe)
        {
            var dbItem = await _sharedService._context.LinkItems
                .FirstOrDefaultAsync(l => l.RoomId == realRoomId);
            if (dbItem != null)
            {
                dbItem.IsSubscribed = true;
                await _sharedService._context.SaveChangesAsync();
            }
        }

        await _sharedService._context.UpdateLastRecordedAsync(realRoomId);
        return FFmpegManager.ConvertDto(task);
    }

    /// <summary>
    /// 轻量检查是否开播（给 DailyTrigger 用，不启动录制）
    /// roomIdOrUrl: 纯房间号 或 完整 douyu.com URL 均可
    /// </summary>
    public async Task<(string realRoomId, string anchorName, bool isLive)> CheckIsLiveAsync(string roomIdOrUrl)
    {
        return await GetRoomBaseInfoAsync(roomIdOrUrl);
    }

    private async Task<(string realRoomId, string anchorName, bool isLive)> GetRoomBaseInfoAsync(string url)
    {
        Console.WriteLine($"[斗鱼] 1. 开始解析房间信息: {url}");
        var match = Regex.Match(url, @"douyu\.com/(?:topic/[^?]+\?rid=)?(\d+)");
        string rawId = match.Success ? match.Groups[1].Value : Shared.GetRoomId(url);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");

        var uri = new UriBuilder("http", "open.douyucdn.cn")
        {
            Path = $"/api/RoomApi/room/{rawId}"
        };
        string apiUrl = uri.Uri.ToString();
        Console.WriteLine($"[斗鱼] 2. 请求房间信息接口: {apiUrl}");
        string jsonStr = await http.GetStringAsync(apiUrl);

        var json = JsonNode.Parse(jsonStr)?.AsObject();
        int error = json?["error"]?.GetValue<int>() ?? -1;
        if (error != 0)
            throw new Exception($"斗鱼房间接口返回错误: {jsonStr}");

        var data = json?["data"];
        string realRid = data?["room_id"]?.ToString() ?? rawId;
        string nickname = data?["owner_name"]?.ToString() ?? realRid;
        bool isLive = data?["room_status"]?.ToString() == "1";

        Console.WriteLine($"[斗鱼] 3. 解析结果 -> rid={realRid}, 主播={nickname}, 是否开播={isLive}");
        return (realRid, nickname, isLive);
    }

    private async Task<string> GetDouyuRealFlvUrlAsync(string roomId)
    {
        string referer = new UriBuilder("https", "douyu.com") { Path = $"/{roomId}" }.Uri.ToString();

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.Add("Referer", referer);
        if (!string.IsNullOrEmpty(DouyuCookie))
            http.DefaultRequestHeaders.Add("Cookie", DouyuCookie);

        // 第一步：请求 getEncryption 获取动态密钥、随机串和迭代次数
        var encUri = new UriBuilder("https", "douyu.com")
        {
            Path = "/wgapi/livenc/liveweb/websec/getEncryption",
            Query = $"did={Did}"
        };
        string encUrl = encUri.Uri.ToString();
        Console.WriteLine($"[斗鱼] 4. 获取动态签名参数: {encUrl}");
        string encJsonStr = await http.GetStringAsync(encUrl);

        var encJson = JsonNode.Parse(encJsonStr)?.AsObject();
        int encErr = encJson?["error"]?.GetValue<int>() ?? -1;
        if (encErr != 0)
            throw new Exception($"getEncryption 返回错误: {encJsonStr}");

        var encData = encJson?["data"];
        string randStr = encData?["rand_str"]?.ToString() ?? "";
        string encKey = encData?["key"]?.ToString() ?? "";
        int encTime = encData?["enc_time"]?.GetValue<int>() ?? 0;
        int isSpecial = encData?["is_special"]?.GetValue<int>() ?? 0;

        // 第二步：纯 MD5 迭代计算 auth 签名
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string u = randStr;
        for (int i = 0; i < encTime; i++)
        {
            u = ComputeMd5(u + encKey);
        }
        string salt = isSpecial == 1 ? "" : $"{roomId}{ts}";
        string auth = ComputeMd5(u + encKey + salt);
        Console.WriteLine($"[斗鱼] 5. 算签完成 -> ts={ts}, auth={auth}");

        // 第三步：请求新版 getH5PlayV1 拿真实流地址
        var formParams = new Dictionary<string, string>
        {
            ["enc_data"] = encData?["enc_data"]?.ToString() ?? "",
            ["tt"] = ts.ToString(),
            ["did"] = Did,
            ["auth"] = auth,
            ["cdn"] = "",
            ["rate"] = "0",
            ["hevc"] = "0",
            ["fa"] = "0",
            ["ive"] = "0"
        };
        var content = new FormUrlEncodedContent(formParams);

        var playUri = new UriBuilder("https", "douyu.com")
        {
            Path = $"/lapi/live/getH5PlayV1/{roomId}"
        };
        string playUrl = playUri.Uri.ToString();
        Console.WriteLine($"[斗鱼] 6. 请求播放流接口: {playUrl}");

        var resp = await http.PostAsync(playUrl, content);
        string respJson = await resp.Content.ReadAsStringAsync();

        var json = JsonNode.Parse(respJson)?.AsObject();
        int error = json?["error"]?.GetValue<int>() ?? -1;
        if (error != 0)
            throw new Exception($"斗鱼 getH5PlayV1 返回错误: {respJson}");

        string rtmpUrl = json?["data"]?["rtmp_url"]?.ToString() ?? "";
        string rtmpLive = json?["data"]?["rtmp_live"]?.ToString() ?? "";
        string fullUrl = $"{rtmpUrl}/{rtmpLive}";

        Console.WriteLine($"[斗鱼] 7. 拿到真实流地址: {fullUrl}");
        return fullUrl;
    }

    private static string ComputeMd5(string input)
    {
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
