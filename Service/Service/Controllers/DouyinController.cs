using FetchVideo.Models;
using FetchVideo.Services;
using FetchVideo.Utils;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;

namespace FetchVideo.Controllers;

/// <summary>
/// 抖音直播流提取与录制
/// 支持:
///   https://live.douyin.com/{web_rid}
///   https://v.douyin.com/xxxx/ (分享短链)
///   纯数字 web_rid
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class DouyinController : ControllerBase
{
    private readonly ISharedService _sharedService;
    private readonly string _downloadPath;
    private readonly FFmpegManager ffManager;

    private static readonly string[] QualityOrder =
    {
        "原画", "ORIGIN", "OR4", "FULL_HD1", "UHD", "超清",
        "HD1", "HD", "高清", "SD1", "SD2", "SD", "标清",
        "LD", "MD", "流畅", "低清"
    };

    private static readonly HttpClientHandler SharedHandler = new()
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 8,
        UseCookies = true,
        CookieContainer = new CookieContainer()
    };

    private static readonly HttpClient Http = CreateHttpClient();

    public DouyinController(ISharedService sharedService)
    {
        _sharedService = sharedService;
        _downloadPath = sharedService._downloadPath;
        ffManager = sharedService._ffManager;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(SharedHandler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept",
            "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
        return client;
    }

    /// <summary>
    /// 录制抖音直播
    /// </summary>
    /// <param name="url">直播间 URL 或 web_rid</param>
    /// <param name="minute">录制时长（分钟），默认 10</param>
    /// <param name="subscribe">是否标记为已订阅</param>
    [HttpGet("get_douyin_live")]
    public async Task<FFmpegTaskDto> LiveRecord(string url, int minute = 10, bool subscribe = false)
    {
        // 1. 解析 web_rid + 主播信息 + 流地址
        var info = await ResolveLiveAsync(url);
        if (!info.IsLive)
            throw new Exception($"抖音房间 {info.WebRid} ({info.AnchorName}) 当前未开播");

        if (string.IsNullOrWhiteSpace(info.StreamUrl))
            throw new Exception($"无法获取抖音直播流地址 (web_rid={info.WebRid})");

        // 2. 输出路径
        int second = Math.Max(1, minute) * 60;
        string dateFolder = DateTime.Now.ToString("yyyy-MM-dd");
        string desktopPath = Path.Combine(_downloadPath, dateFolder);
        if (!Directory.Exists(desktopPath))
            Directory.CreateDirectory(desktopPath);

        // 昵称解析失败时用 web_rid，绝不写入 undefined 之类垃圾
        string displayName = IsValidNick(info.AnchorName, info.WebRid) ? info.AnchorName : info.WebRid;
        string safeName = Shared.MakeFileNameSafe(displayName);
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        // 固定最高画质，文件名不带清晰度后缀
        string outputFile = Path.Combine(desktopPath, $"【抖音】{safeName}_{timestamp}.mp4");
        Console.WriteLine($"[抖音] 输出文件: {outputFile}");

        // 3. FFmpeg 录制（优先 HLS m3u8，其次 FLV）
        string referer = $"https://live.douyin.com/{info.WebRid}";
        string headers =
            $"Referer: {referer}\r\n" +
            "User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36\r\n" +
            "Origin: https://live.douyin.com";

        string command =
            $"-headers \"{headers}\" -i \"{info.StreamUrl}\" -t {second} -c copy -movflags +faststart \"{outputFile}\" -y";

        Console.WriteLine($"[抖音] FFmpeg命令: {command}");
        var task = ffManager.StartFFmpeg(command, safeName, info.WebRid, minute);

        // 4. 入库 + 订阅
        LinkItem link = new LinkItem
        {
            Name = $"【抖音】{safeName}",
            RoomId = info.WebRid,
            Platform = LivePlatform.Douyin,
            IsSubscribed = false,
            UidStatus = "success",
            UidFetchedAt = DateTime.UtcNow
        };
        await _sharedService.AddNewLiveRoom(link);

        if (subscribe)
        {
            var dbItem = await _sharedService._context.LinkItems
                .FirstOrDefaultAsync(l => l.RoomId == info.WebRid);
            if (dbItem != null)
            {
                dbItem.IsSubscribed = true;
                await _sharedService._context.SaveChangesAsync();
            }
        }

        await _sharedService._context.UpdateLastRecordedAsync(info.WebRid);
        return FFmpegManager.ConvertDto(task);
    }

    /// <summary>
    /// 仅提取流地址（不录制），方便调试 / 前端展示
    /// </summary>
    [HttpGet("extract")]
    public async Task<IActionResult> Extract(string url)
    {
        var info = await ResolveLiveAsync(url);
        return Ok(new
        {
            web_rid = info.WebRid,
            room_id = info.RoomId,
            anchor = info.AnchorName,
            title = info.Title,
            is_live = info.IsLive,
            quality = info.Quality,
            stream_url = info.StreamUrl,
            all_hls = info.AllHls,
            all_flv = info.AllFlv
        });
    }

    // ======================== 核心解析 ========================

    /// <summary>
    /// 轻量检查是否开播（给 DailyTrigger 用，不启动录制）
    /// </summary>
    public async Task<(bool isLive, string anchorName)> CheckIsLiveAsync(string webRidOrUrl)
    {
        var info = await ResolveLiveAsync(webRidOrUrl);
        string name = string.IsNullOrWhiteSpace(info.AnchorName) ? info.WebRid : info.AnchorName;
        return (info.IsLive, name);
    }

    private async Task<DouyinLiveInfo> ResolveLiveAsync(string input)
    {
        string webRid = await NormalizeWebRidAsync(input);
        Console.WriteLine($"[抖音] web_rid = {webRid}");

        await EnsureCookiesAsync();

        // 页面 + API 都拉，互相补全（流地址、昵称可能分别在两边）
        var fromPage = await TryExtractFromPageAsync(webRid);
        var fromApi = await TryExtractFromWebcastApiAsync(webRid);

        var merged = new DouyinLiveInfo { WebRid = webRid };

        // 合并流
        if (fromPage != null)
        {
            foreach (var kv in fromPage.AllHls) merged.AllHls.TryAdd(kv.Key, kv.Value);
            foreach (var kv in fromPage.AllFlv) merged.AllFlv.TryAdd(kv.Key, kv.Value);
            if (!string.IsNullOrEmpty(fromPage.Title)) merged.Title = fromPage.Title;
            if (!string.IsNullOrEmpty(fromPage.RoomId)) merged.RoomId = fromPage.RoomId;
            if (fromPage.IsLive) merged.IsLive = true;
        }
        if (fromApi != null)
        {
            foreach (var kv in fromApi.AllHls) merged.AllHls.TryAdd(kv.Key, kv.Value);
            foreach (var kv in fromApi.AllFlv) merged.AllFlv.TryAdd(kv.Key, kv.Value);
            if (!string.IsNullOrEmpty(fromApi.Title)) merged.Title ??= fromApi.Title;
            if (!string.IsNullOrEmpty(fromApi.RoomId)) merged.RoomId ??= fromApi.RoomId;
            if (fromApi.IsLive) merged.IsLive = true;
        }

        // 昵称：谁有效用谁（页面 DOM 通常更准，API 的 owner.nickname 次之）
        string? pageName = IsValidNick(fromPage?.AnchorName, webRid) ? fromPage!.AnchorName : null;
        string? apiName = IsValidNick(fromApi?.AnchorName, webRid) ? fromApi!.AnchorName : null;
        merged.AnchorName = pageName ?? apiName ?? webRid;

        PickBestStream(merged);

        Console.WriteLine($"[抖音] 合并结果: 昵称={merged.AnchorName}, 直播={merged.IsLive}, " +
                          $"HLS={merged.AllHls.Count}, FLV={merged.AllFlv.Count}, 选用={merged.Quality}");

        if (string.IsNullOrEmpty(merged.StreamUrl))
        {
            Console.WriteLine("[抖音] 页面和 API 都没拿到流地址");
        }
        if (!IsValidNick(merged.AnchorName, webRid))
        {
            Console.WriteLine("[抖音] 警告: 未能解析到主播昵称，文件名将使用 web_rid");
        }

        return merged;
    }

    private static bool IsValidNick(string? name, string webRid)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        name = name.Trim();
        if (name == webRid) return false;
        if (name is "undefined" or "null" or "None") return false; // 解析失败残留，不是真昵称
        if (Regex.IsMatch(name, @"^\d+$")) return false;
        return name.Length is >= 1 and <= 40;
    }

    private async Task EnsureCookiesAsync()
    {
        try
        {
            // 访问首页拿 ttwid
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://live.douyin.com/");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.douyin.com/");
            using var resp = await Http.SendAsync(req);
            _ = await resp.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[抖音] cookie 初始化警告: {ex.Message}");
        }
    }

    private async Task<string> NormalizeWebRidAsync(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("url 不能为空");

        input = input.Trim();

        // 纯数字直接当 web_rid
        if (Regex.IsMatch(input, @"^\d+$"))
            return input;

        // 短链 v.douyin.com
        if (input.Contains("v.douyin.com", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, input);
                using var resp = await Http.SendAsync(req);
                string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? input;
                string body = await resp.Content.ReadAsStringAsync();

                var m = Regex.Match(finalUrl, @"live\.douyin\.com/(\d+)");
                if (m.Success) return m.Groups[1].Value;

                m = Regex.Match(body, @"[""']web_rid[""']\s*[:=]\s*[""']?(\d+)");
                if (m.Success) return m.Groups[1].Value;

                m = Regex.Match(body, @"[""']roomId[""']\s*[:=]\s*[""']?(\d+)");
                if (m.Success) return m.Groups[1].Value;

                input = finalUrl;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[抖音] 短链解析失败: {ex.Message}");
            }
        }

        // live.douyin.com/xxxx
        var liveMatch = Regex.Match(input, @"live\.douyin\.com/([^/?#]+)");
        if (liveMatch.Success)
            return liveMatch.Groups[1].Value;

        // 兜底取最后一段 path
        try
        {
            var uri = new Uri(input.Contains("://") ? input : "https://" + input);
            var parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
                return parts[^1];
        }
        catch { /* ignore */ }

        return input;
    }

    private async Task<DouyinLiveInfo?> TryExtractFromPageAsync(string webRid)
    {
        string pageUrl = $"https://live.douyin.com/{webRid}";
        Console.WriteLine($"[抖音] 请求直播页: {pageUrl}");

        string html;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, pageUrl);
            req.Headers.TryAddWithoutValidation("Referer", "https://live.douyin.com/");
            using var resp = await Http.SendAsync(req);
            html = await resp.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[抖音] 页面请求失败: {ex.Message}");
            return null;
        }

        var info = new DouyinLiveInfo { WebRid = webRid };

        // 1) RENDER_DATA (URL-encoded JSON)
        var renderMatch = Regex.Match(html,
            @"<script\s+id=[""']RENDER_DATA[""']\s+type=[""']application/json[""']>(.*?)</script>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (renderMatch.Success)
        {
            try
            {
                string decoded = HttpUtility.UrlDecode(renderMatch.Groups[1].Value);
                FillFromJsonTree(JsonNode.Parse(decoded), info);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[抖音] RENDER_DATA 解析失败: {ex.Message}");
            }
        }

        // 2) 全页正则扫 m3u8 / flv（兼容 __pace_f.push 等内嵌脚本）
        if (info.AllHls.Count == 0 && info.AllFlv.Count == 0)
        {
            ExtractBySuffix(html, info);
        }

        // 3) 主播名 / 标题 —— 多策略，优先 DOM 上的 data-e2e
        info.AnchorName = ExtractAnchorName(html, info.AnchorName, webRid);

        PickBestStream(info);
        return info;
    }

    /// <summary>
    /// 从 HTML 抠主播昵称。
    /// 禁止对整页 HTML 调用 Regex.Unescape —— 页面脚本里有 \d 等转义会直接抛 RegexParseException。
    /// </summary>
    private static string ExtractAnchorName(string html, string? already, string webRid)
    {
        if (IsValidNick(already, webRid))
            return already!.Trim();

        // ① SSR 属性 data-anchor-info="{&quot;nickname&quot;:&quot;福气阮&quot;,...}"
        var anchorInfo = Regex.Match(html,
            @"data-anchor-info=(['""])(.*?)\1",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (anchorInfo.Success)
        {
            string raw = DecodeHtml(anchorInfo.Groups[2].Value);
            try
            {
                var node = JsonNode.Parse(raw);
                string? nick = node?["nickname"]?.ToString();
                if (IsValidNick(nick, webRid))
                    return nick!.Trim();
            }
            catch
            {
                var m = Regex.Match(raw, @"""nickname""\s*:\s*""([^""]{1,40})""");
                if (m.Success && IsValidNick(m.Groups[1].Value, webRid))
                    return m.Groups[1].Value.Trim();
            }
        }

        // ② data-e2e="live-room-nickname">xxx</
        var e2e = Regex.Match(html,
            @"data-e2e=[""']live-room-nickname[""'][^>]*>([^<]{1,40})<",
            RegexOptions.IgnoreCase);
        if (e2e.Success)
        {
            string name = DecodeHtml(e2e.Groups[1].Value).Trim();
            if (IsValidNick(name, webRid)) return name;
        }

        // ③ 普通 JSON / HTML 实体（不要 Unescape 整页）
        foreach (var pat in new[]
        {
            @"""nickname""\s*:\s*""([^""]{1,40})""",
            @"&quot;nickname&quot;\s*:\s*&quot;([^&]{1,40})&quot;",
        })
        {
            var m = Regex.Match(html, pat);
            if (m.Success)
            {
                string name = DecodeHtml(m.Groups[1].Value).Trim();
                if (IsValidNick(name, webRid)) return name;
            }
        }

        // ④ title
        var titleMatch = Regex.Match(html, @"<title>([^<]+)</title>", RegexOptions.IgnoreCase);
        if (titleMatch.Success)
        {
            string t = DecodeHtml(titleMatch.Groups[1].Value).Trim();
            var m = Regex.Match(t, @"^(.+?)的抖音直播间");
            if (m.Success && IsValidNick(m.Groups[1].Value, webRid))
                return m.Groups[1].Value.Trim();
            m = Regex.Match(t, @"^(.+?)\s*[-|·]\s*抖音");
            if (m.Success && IsValidNick(m.Groups[1].Value, webRid))
                return m.Groups[1].Value.Trim();
        }

        return webRid;
    }

    /// <summary>
    /// 过滤 null / undefined / 纯数字 / 过长等无效昵称。
    /// fallback 为 null 时表示「无效就返回 null」，否则返回 fallback。
    /// </summary>
    private static string? SanitizeName(string? name, string? fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
            return fallback;

        name = name.Trim();

        // JS 漏网的字面量
        if (name is "undefined" or "null" or "None" or "nil" or "[object Object]")
            return fallback;

        // 纯数字（多半是 room_id / web_rid，不当昵称）
        if (Regex.IsMatch(name, @"^\d+$"))
            return fallback;

        if (name.Length > 40 || name.Length < 1)
            return fallback;

        return name;
    }

    private static string DecodeHtml(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        return System.Net.WebUtility.HtmlDecode(s)
            .Replace("\\u0026", "&")
            .Replace("\\/", "/");
    }

    private async Task<DouyinLiveInfo?> TryExtractFromWebcastApiAsync(string webRid)
    {
        var qs = new Dictionary<string, string>
        {
            ["aid"] = "6383",
            ["app_name"] = "douyin_web",
            ["live_id"] = "1",
            ["device_platform"] = "web",
            ["language"] = "zh-CN",
            ["browser_language"] = "zh-CN",
            ["browser_platform"] = "Win32",
            ["browser_name"] = "Chrome",
            ["browser_version"] = "131.0.0.0",
            ["web_rid"] = webRid
        };
        string query = string.Join("&", qs.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        string apiUrl = $"https://live.douyin.com/webcast/room/web/enter/?{query}";

        Console.WriteLine($"[抖音] Webcast API: {apiUrl}");

        string body;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.TryAddWithoutValidation("Referer", "https://live.douyin.com/");
            using var resp = await Http.SendAsync(req);
            body = await resp.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[抖音] Webcast API 失败: {ex.Message}");
            return null;
        }

        var info = new DouyinLiveInfo { WebRid = webRid };
        try
        {
            var root = JsonNode.Parse(body)?.AsObject();
            int status = root?["status_code"]?.GetValue<int>() ?? -1;
            Console.WriteLine($"[抖音] Webcast status_code={status}");

            if (status == 0 && root?["data"] != null)
            {
                FillFromJsonTree(root["data"], info);

                // 显式路径再挖一遍昵称（结构常变，递归可能漏）
                TryPickNickFromWebcast(root["data"], info, webRid);
            }
            else
            {
                // 即使 status 非 0 也尝试从 body 正则抠流
                Console.WriteLine($"[抖音] Webcast 业务失败, body前200字: {(body.Length > 200 ? body[..200] : body)}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[抖音] Webcast JSON 解析失败: {ex.Message}");
        }

        if (info.AllHls.Count == 0 && info.AllFlv.Count == 0)
            ExtractBySuffix(body, info);

        if (!IsValidNick(info.AnchorName, webRid))
            info.AnchorName = webRid;

        PickBestStream(info);
        return info;
    }

    /// <summary>
    /// Webcast enter 常见结构:
    /// data.data[0].room.owner.nickname / data.room.owner.nickname / data.user.nickname
    /// </summary>
    private static void TryPickNickFromWebcast(JsonNode? data, DouyinLiveInfo info, string webRid)
    {
        if (data == null || IsValidNick(info.AnchorName, webRid)) return;

        try
        {
            // data.data 可能是数组
            if (data["data"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    var room = item?["room"] ?? item;
                    string? nick =
                        room?["owner"]?["nickname"]?.ToString()
                        ?? room?["anchor"]?["nickname"]?.ToString()
                        ?? room?["nickname"]?.ToString()
                        ?? item?["user"]?["nickname"]?.ToString();
                    if (IsValidNick(nick, webRid))
                    {
                        info.AnchorName = nick!.Trim();
                        return;
                    }
                    if (room?["title"] != null && string.IsNullOrEmpty(info.Title))
                        info.Title = room["title"]!.ToString();
                }
            }

            // data.room
            var room2 = data["room"];
            if (room2 != null)
            {
                string? nick =
                    room2["owner"]?["nickname"]?.ToString()
                    ?? room2["anchor"]?["nickname"]?.ToString();
                if (IsValidNick(nick, webRid))
                {
                    info.AnchorName = nick!.Trim();
                    return;
                }
            }

            // data.user
            string? userNick = data["user"]?["nickname"]?.ToString();
            if (IsValidNick(userNick, webRid))
                info.AnchorName = userNick!.Trim();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[抖音] TryPickNickFromWebcast: {ex.Message}");
        }
    }

    /// <summary>
    /// 递归遍历 JSON，收集 flv_pull_url / hls_pull_url_map / stream_url 等字段
    /// </summary>
    private static void FillFromJsonTree(JsonNode? node, DouyinLiveInfo info)
    {
        if (node == null) return;

        if (node is JsonObject obj)
        {
            // 房间基础信息
            if (obj.TryGetPropertyValue("id_str", out var idStr) && idStr != null)
                info.RoomId ??= idStr.ToString();
            if (obj.TryGetPropertyValue("status", out var statusNode) && statusNode != null)
            {
                if (int.TryParse(statusNode.ToString(), out int st))
                    info.IsLive = st == 2; // 抖音直播状态 2 = 直播中
            }
            if (obj.TryGetPropertyValue("title", out var titleNode) && titleNode != null)
                info.Title ??= titleNode.ToString();
            // 主播昵称（多种字段名），统一走 SanitizeName 过滤 undefined/null/纯数字
            foreach (var key in new[] { "nickname", "anchor_name", "user_name", "nick_name" })
            {
                if (obj.TryGetPropertyValue(key, out var nick) && nick != null && nick is not JsonArray)
                {
                    string? n = SanitizeName(nick.ToString(), null);
                    if (n != null)
                        info.AnchorName = string.IsNullOrEmpty(info.AnchorName) || info.AnchorName == info.WebRid ? n : info.AnchorName;
                }
            }
            if (obj.TryGetPropertyValue("owner", out var owner) && owner is JsonObject ownerObj)
            {
                foreach (var key in new[] { "nickname", "nick_name" })
                {
                    if (ownerObj.TryGetPropertyValue(key, out var on) && on != null)
                    {
                        string? n = SanitizeName(on.ToString(), null);
                        if (n != null)
                            info.AnchorName = string.IsNullOrEmpty(info.AnchorName) || Regex.IsMatch(info.AnchorName, @"^\d+$") ? n : info.AnchorName;
                    }
                }
            }
            if (obj.TryGetPropertyValue("anchor", out var anchor) && anchor is JsonObject anchorObj)
            {
                if (anchorObj.TryGetPropertyValue("nickname", out var an) && an != null)
                {
                    string? n = SanitizeName(an.ToString(), null);
                    if (n != null)
                        info.AnchorName = string.IsNullOrEmpty(info.AnchorName) || Regex.IsMatch(info.AnchorName, @"^\d+$") ? n : info.AnchorName;
                }
            }

            // 流地址字典
            CollectUrlMap(obj, "flv_pull_url", info.AllFlv);
            CollectUrlMap(obj, "hls_pull_url_map", info.AllHls);
            CollectUrlMap(obj, "hls_pull_url", info.AllHls); // 有时是单字符串

            // stream_url 对象
            if (obj.TryGetPropertyValue("stream_url", out var streamUrl) && streamUrl is JsonObject su)
            {
                CollectUrlMap(su, "flv_pull_url", info.AllFlv);
                CollectUrlMap(su, "hls_pull_url_map", info.AllHls);
                if (su.TryGetPropertyValue("hls_pull_url", out var hlsOne) && hlsOne != null)
                {
                    string u = hlsOne.ToString();
                    if (u.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        info.AllHls.TryAdd(ClassifyQuality(u), u);
                }
                if (su.TryGetPropertyValue("flv_pull_url", out var flvOne) && flvOne is JsonValue)
                {
                    string u = flvOne.ToString();
                    if (u.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        info.AllFlv.TryAdd(ClassifyQuality(u), u);
                }
            }

            // 用户脚本里的结构: data.xxx.main.hls
            if (obj.TryGetPropertyValue("main", out var mainNode) && mainNode is JsonObject mainObj)
            {
                if (mainObj.TryGetPropertyValue("hls", out var hls) && hls != null)
                {
                    string u = hls.ToString();
                    if (u.StartsWith("http"))
                        info.AllHls.TryAdd(ClassifyQuality(u), u);
                }
                if (mainObj.TryGetPropertyValue("flv", out var flv) && flv != null)
                {
                    string u = flv.ToString();
                    if (u.StartsWith("http"))
                        info.AllFlv.TryAdd(ClassifyQuality(u), u);
                }
            }

            foreach (var kv in obj)
                FillFromJsonTree(kv.Value, info);
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
                FillFromJsonTree(item, info);
        }
    }

    private static void CollectUrlMap(JsonObject obj, string key, Dictionary<string, string> target)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return;

        if (node is JsonObject map)
        {
            foreach (var kv in map)
            {
                string url = kv.Value?.ToString() ?? "";
                if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    target.TryAdd(ClassifyQuality(kv.Key + " " + url), url);
            }
        }
        else if (node is JsonValue)
        {
            string url = node.ToString();
            if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                target.TryAdd(ClassifyQuality(url), url);
        }
    }

    private static void ExtractBySuffix(string text, DouyinLiveInfo info)
    {
        // 还原常见转义
        text = text
            .Replace("\\u002F", "/")
            .Replace("\\u0026", "&")
            .Replace("\\/", "/")
            .Replace("\\\"", "\"")
            .Replace("&amp;", "&");

        // HLS
        var hlsPatterns = new (string pattern, string label)[]
        {
            (@"(https?://[^\s""'<>\\]+?_or4(?:/index)?\.m3u8\?[^\s""'<>\\]*)", "原画"),
            (@"(https?://[^\s""'<>\\]+?_uhd(?:/index)?\.m3u8\?[^\s""'<>\\]*)", "超清"),
            (@"(https?://[^\s""'<>\\]+?_hd(?:/index)?\.m3u8\?[^\s""'<>\\]*)", "高清"),
            (@"(https?://[^\s""'<>\\]+?_sd(?:/index)?\.m3u8\?[^\s""'<>\\]*)", "标清"),
            (@"(https?://[^\s""'<>\\]+?_ld(?:/index)?\.m3u8\?[^\s""'<>\\]*)", "流畅"),
            (@"(https?://[^\s""'<>\\]+?or4\.m3u8\?[^\s""'<>\\]*)", "原画"),
            (@"(https?://[^\s""'<>\\]+?hd\.m3u8\?[^\s""'<>\\]*)", "高清"),
            (@"(https?://[^\s""'<>\\]+?sd\.m3u8\?[^\s""'<>\\]*)", "标清"),
            (@"(https?://[^\s""'<>\\]+?ld\.m3u8\?[^\s""'<>\\]*)", "流畅"),
        };
        foreach (var (pat, label) in hlsPatterns)
        {
            foreach (Match m in Regex.Matches(text, pat, RegexOptions.IgnoreCase))
            {
                string u = m.Groups[1].Value.TrimEnd('"', '\'', ')', '}', ']');
                info.AllHls.TryAdd(label, u);
            }
        }

        // FLV
        var flvPatterns = new (string pattern, string label)[]
        {
            (@"(https?://[^\s""'<>\\]+?or4\.flv\?[^\s""'<>\\]*)", "原画"),
            (@"(https?://[^\s""'<>\\]+?_or4\.flv\?[^\s""'<>\\]*)", "原画"),
            (@"(https?://[^\s""'<>\\]+?hd\.flv\?[^\s""'<>\\]*)", "高清"),
            (@"(https?://[^\s""'<>\\]+?sd\.flv\?[^\s""'<>\\]*)", "标清"),
            (@"(https?://[^\s""'<>\\]+?ld\.flv\?[^\s""'<>\\]*)", "流畅"),
        };
        foreach (var (pat, label) in flvPatterns)
        {
            foreach (Match m in Regex.Matches(text, pat, RegexOptions.IgnoreCase))
            {
                string u = m.Groups[1].Value.TrimEnd('"', '\'', ')', '}', ']');
                info.AllFlv.TryAdd(label, u);
            }
        }
    }

    private static string ClassifyQuality(string keyOrUrl)
    {
        string s = keyOrUrl.ToLowerInvariant();
        if (s.Contains("or4") || s.Contains("origin") || s.Contains("full_hd1") || s.Contains("fullhd"))
            return "原画";
        if (s.Contains("uhd") || s.Contains("超清"))
            return "超清";
        if (s.Contains("hd1") || s.Contains("_hd") || s.Contains("高清") || Regex.IsMatch(s, @"\bhd\b"))
            return "高清";
        if (s.Contains("sd2") || s.Contains("_sd") || s.Contains("标清") || Regex.IsMatch(s, @"\bsd\b"))
            return "标清";
        if (s.Contains("ld") || s.Contains("md") || s.Contains("流畅") || s.Contains("低清"))
            return "流畅";
        return keyOrUrl.Length > 20 ? "默认" : keyOrUrl;
    }

    private static void PickBestStream(DouyinLiveInfo info)
    {
        // 始终选最高画质：HLS 优先于 FLV，画质按分数排序
        var candidate = info.AllHls
            .Select(kv => (url: kv.Value, q: kv.Key, score: QualityScore(kv.Key, kv.Value) + 1000)) // HLS +1000 优先
            .Concat(info.AllFlv.Select(kv => (url: kv.Value, q: kv.Key, score: QualityScore(kv.Key, kv.Value))))
            .Where(x => !string.IsNullOrWhiteSpace(x.url) && x.url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.score)
            .FirstOrDefault();

        if (candidate.url != null)
        {
            info.StreamUrl = candidate.url;
            info.Quality = candidate.q;
            info.IsLive = true;
            Console.WriteLine($"[抖音] 选用最高画质: {candidate.q} (score={candidate.score})");
        }
        else
        {
            info.StreamUrl = "";
            info.Quality = "";
        }
    }

    /// <summary>画质打分，分数越高越好。原画/or4/FULL_HD1 最高。</summary>
    private static int QualityScore(string key, string url)
    {
        string s = (key + " " + url).ToLowerInvariant();
        if (s.Contains("or4") || s.Contains("origin") || s.Contains("full_hd1") || s.Contains("fullhd1") || s.Contains("原画"))
            return 500;
        if (s.Contains("uhd") || s.Contains("超清") || s.Contains("blu"))
            return 400;
        if (s.Contains("hd1") || s.Contains("_hd") || s.Contains("高清") || Regex.IsMatch(s, @"\bhd\b"))
            return 300;
        if (s.Contains("sd2") || s.Contains("标清"))
            return 200;
        if (s.Contains("sd1") || s.Contains("_sd") || Regex.IsMatch(s, @"\bsd\b"))
            return 150;
        if (s.Contains("ld") || s.Contains("md") || s.Contains("流畅") || s.Contains("低清"))
            return 50;
        return 100; // 未知画质给中等分，避免落到最差
    }

    private sealed class DouyinLiveInfo
    {
        public string WebRid { get; set; } = "";
        public string? RoomId { get; set; }
        public string AnchorName { get; set; } = "";
        public string? Title { get; set; }
        public bool IsLive { get; set; }
        public string StreamUrl { get; set; } = "";
        public string Quality { get; set; } = "";
        public Dictionary<string, string> AllHls { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> AllFlv { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
