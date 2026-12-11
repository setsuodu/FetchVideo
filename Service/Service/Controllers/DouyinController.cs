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

        string safeName = Shared.MakeFileNameSafe(info.AnchorName);
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string qualityTag = string.IsNullOrEmpty(info.Quality) ? "" : $"_{info.Quality}";
        string outputFile = Path.Combine(desktopPath, $"【抖音】{safeName}{qualityTag}_{timestamp}.mp4");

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

    private async Task<DouyinLiveInfo> ResolveLiveAsync(string input)
    {
        string webRid = await NormalizeWebRidAsync(input);
        Console.WriteLine($"[抖音] web_rid = {webRid}");

        // 先拿 cookie（ttwid 等），提高成功率
        await EnsureCookiesAsync();

        // 策略 1: 直接拉直播页 HTML，从 RENDER_DATA / 脚本中挖流
        var fromPage = await TryExtractFromPageAsync(webRid);
        if (fromPage != null && !string.IsNullOrEmpty(fromPage.StreamUrl))
        {
            Console.WriteLine($"[抖音] 页面解析成功 → {fromPage.Quality} {fromPage.StreamUrl}");
            return fromPage;
        }

        // 策略 2: Webcast enter API
        var fromApi = await TryExtractFromWebcastApiAsync(webRid);
        if (fromApi != null && !string.IsNullOrEmpty(fromApi.StreamUrl))
        {
            Console.WriteLine($"[抖音] Webcast API 成功 → {fromApi.Quality} {fromApi.StreamUrl}");
            return fromApi;
        }

        // 兜底：至少返回房间号
        return new DouyinLiveInfo
        {
            WebRid = webRid,
            AnchorName = webRid,
            IsLive = false
        };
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
    /// 从 HTML / 已有 JSON 结果中尽量抠出主播昵称。
    /// 优先级：data-e2e 标签 → JSON nickname → title → web_rid
    /// </summary>
    private static string ExtractAnchorName(string html, string? already, string webRid)
    {
        // 已从 JSON 树拿到且不是纯数字，直接用
        if (!string.IsNullOrWhiteSpace(already) && already != webRid && !Regex.IsMatch(already, @"^\d+$"))
            return already.Trim();

        // ① 页面 DOM：data-e2e="live-room-nickname">玉米卷</a>
        var e2e = Regex.Match(html,
            @"data-e2e=[""']live-room-nickname[""'][^>]*>([^<]+)<",
            RegexOptions.IgnoreCase);
        if (e2e.Success)
        {
            string name = DecodeHtml(e2e.Groups[1].Value).Trim();
            if (!string.IsNullOrEmpty(name)) return name;
        }

        // ② 反转写法：>玉米卷</a> ... data-e2e="live-room-nickname"
        e2e = Regex.Match(html,
            @">([^<]{1,40})</a>[^<]*data-e2e=[""']live-room-nickname[""']",
            RegexOptions.IgnoreCase);
        if (e2e.Success)
        {
            string name = DecodeHtml(e2e.Groups[1].Value).Trim();
            if (!string.IsNullOrEmpty(name)) return name;
        }

        // ③ JSON 字段 nickname（转义与非转义）
        foreach (var pat in new[]
        {
            @"[""']nickname[""']\s*[:=]\s*[""']([^""']{1,40})[""']",
            @"\\""nickname\\""\s*:\s*\\""([^\\""]{1,40})\\""",
            @"[""']anchor_name[""']\s*[:=]\s*[""']([^""']{1,40})[""']",
            @"[""']user_name[""']\s*[:=]\s*[""']([^""']{1,40})[""']",
        })
        {
            var m = Regex.Match(html, pat);
            if (m.Success)
            {
                string name = DecodeHtml(m.Groups[1].Value).Trim();
                // 过滤掉明显不是昵称的值
                if (!string.IsNullOrEmpty(name) && !Regex.IsMatch(name, @"^\d+$") && name.Length < 40)
                    return name;
            }
        }

        // ④ <title>xxx的抖音直播间</title> / xxx - 抖音直播
        var titleMatch = Regex.Match(html, @"<title>([^<]+)</title>", RegexOptions.IgnoreCase);
        if (titleMatch.Success)
        {
            string t = DecodeHtml(titleMatch.Groups[1].Value).Trim();
            var m = Regex.Match(t, @"^(.+?)的抖音直播间");
            if (m.Success) return m.Groups[1].Value.Trim();
            m = Regex.Match(t, @"^(.+?)\s*[-|·]\s*抖音");
            if (m.Success) return m.Groups[1].Value.Trim();
            // 去掉常见后缀再试
            t = Regex.Replace(t, @"\s*[-|].*$", "").Trim();
            if (!string.IsNullOrEmpty(t) && t.Length < 40 && !Regex.IsMatch(t, @"^\d+$"))
                return t;
        }

        // ⑤ 兜底
        return string.IsNullOrWhiteSpace(already) ? webRid : already;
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
            if (root?["status_code"]?.GetValue<int>() == 0)
            {
                FillFromJsonTree(root["data"], info);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[抖音] Webcast JSON 解析失败: {ex.Message}");
        }

        if (info.AllHls.Count == 0 && info.AllFlv.Count == 0)
            ExtractBySuffix(body, info);

        if (string.IsNullOrEmpty(info.AnchorName))
            info.AnchorName = webRid;

        PickBestStream(info);
        return info;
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
            // 主播昵称（多种字段名）
            foreach (var key in new[] { "nickname", "anchor_name", "user_name", "nick_name", "name" })
            {
                if (obj.TryGetPropertyValue(key, out var nick) && nick != null)
                {
                    string n = nick.ToString()?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(n) && !Regex.IsMatch(n, @"^\d+$") && n.Length < 40)
                        info.AnchorName ??= n;
                }
            }
            if (obj.TryGetPropertyValue("owner", out var owner) && owner is JsonObject ownerObj)
            {
                foreach (var key in new[] { "nickname", "nick_name", "name" })
                {
                    if (ownerObj.TryGetPropertyValue(key, out var on) && on != null)
                    {
                        string n = on.ToString()?.Trim() ?? "";
                        if (!string.IsNullOrEmpty(n) && !Regex.IsMatch(n, @"^\d+$"))
                            info.AnchorName ??= n;
                    }
                }
            }
            // room 内嵌的 anchor
            if (obj.TryGetPropertyValue("anchor", out var anchor) && anchor is JsonObject anchorObj)
            {
                if (anchorObj.TryGetPropertyValue("nickname", out var an) && an != null)
                {
                    string n = an.ToString()?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(n) && !Regex.IsMatch(n, @"^\d+$"))
                        info.AnchorName ??= n;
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
        // 优先 HLS，其次 FLV；同协议按画质优先级
        string? best = null;
        string? bestQ = null;

        foreach (var q in QualityOrder)
        {
            foreach (var kv in info.AllHls)
            {
                if (kv.Key.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    q.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                {
                    best = kv.Value;
                    bestQ = kv.Key;
                    break;
                }
            }
            if (best != null) break;
        }
        if (best == null && info.AllHls.Count > 0)
        {
            var first = info.AllHls.First();
            best = first.Value;
            bestQ = first.Key;
        }

        if (best == null)
        {
            foreach (var q in QualityOrder)
            {
                foreach (var kv in info.AllFlv)
                {
                    if (kv.Key.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        q.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        best = kv.Value;
                        bestQ = kv.Key;
                        break;
                    }
                }
                if (best != null) break;
            }
            if (best == null && info.AllFlv.Count > 0)
            {
                var first = info.AllFlv.First();
                best = first.Value;
                bestQ = first.Key;
            }
        }

        info.StreamUrl = best ?? "";
        info.Quality = bestQ ?? "";
        if (!string.IsNullOrEmpty(best))
            info.IsLive = true;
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
