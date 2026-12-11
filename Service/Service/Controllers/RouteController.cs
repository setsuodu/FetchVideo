using FetchVideo.Models;
using FetchVideo.Services;
using FetchVideo.Utils;
using Microsoft.AspNetCore.Mvc;

namespace FetchVideo.Controllers;

[ApiController]
[Route("api/[controller]")]
public class RouteController : ControllerBase //路由器
{
    private readonly BilibiliController bili;
    private readonly DouyuController douyu;
    private readonly DouyinController douyin;   // 新增：抖音
    private readonly YoutubeController tube;
    private readonly FFmpegManager _manager;

    public RouteController(ISharedService service)
    {
        bili = new BilibiliController(service);
        douyu = new DouyuController(service);
        douyin = new DouyinController(service);  // 新增
        tube = new YoutubeController(service);
        _manager = service._ffManager;
    }

    [HttpGet("check")]
    public async Task<IActionResult> Check([FromQuery] string url, [FromQuery] int? length, bool subscribe = false)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return BadRequest(new
            {
                error = "URL 参数不能为空",
                message = "请提供有效的视频 URL"
            });
        }
        FFmpegTaskDto dto = null;
        Console.WriteLine($"检查是什么平台的视频: {url}");

        // 短链👉长链 (B站)
        if (url.Contains("b23.tv"))
        {
            url = await Shared.Curl_I(url);
            Console.WriteLine($"转长链👉{url}");
        }

        // ①B站视频
        // ②B站直播
        // ③斗鱼直播
        // ④抖音直播  ← 新增
        // ⑤YouTube视频
        // ⑥裸 m3u8
        if (url.Contains("bilibili.com/video/BV"))
        {
            string bvId = Shared.GetBvId(url);
            Console.WriteLine($"是 Bilibili视频: bvId={bvId}");
            dto = await bili.GetBVAsync(bvId);
        }
        else if (url.Contains("live.bilibili"))
        {
            int minute = length ?? 10; //默认十分钟
            dto = await bili.LiveRecord(url, minute, subscribe);
        }
        else if (url.Contains("douyu.com"))
        {
            // https://www.douyu.com/12750450
            int minute = length ?? 10;
            dto = await douyu.LiveRecord(url, minute, subscribe);
        }
        else if (url.Contains("douyin.com", StringComparison.OrdinalIgnoreCase) ||
                 url.Contains("iesdouyin.com", StringComparison.OrdinalIgnoreCase))
        {
            // 支持:
            //   https://live.douyin.com/123456789
            //   https://v.douyin.com/xxxx/
            //   https://www.douyin.com/...
            int minute = length ?? 10;
            Console.WriteLine($"是 抖音直播: {url}");
            dto = await douyin.LiveRecord(url, minute, subscribe);
        }
        else if (url.Contains("youtu"))
        {
            Console.WriteLine($"是 Youtube视频: ");
            dto = await tube.GetYoutubeVideoAsync(url);
        }
        else if (url.Contains(".m3u8"))
        {
            Console.WriteLine($"是 m3u8视频: ");
            dto = await tube.TestM3U8(url);
        }
        else
        {
            return StatusCode(500, new
            {
                error = "不支持的网站",
                message = "ex.Message",
                details = "ex.InnerException?.Message"
            });
        }

        return Ok(new
        {
            output = FFmpegManager.ExtractOutput(dto.Command),
            duration = dto.Duration,
        });
    }

    // 停止 API：接收任务 ID
    [HttpGet("stop")]
    public async Task<IActionResult> Stop(string taskId)
    {
        var success = await _manager.StopFFmpeg(taskId);
        if (success)
        {
            return Ok(new { message = "FFmpeg 已停止", taskId });
        }
        return NotFound(new { message = "任务不存在或已结束", taskId });
    }

    // 可选：获取运行中的任务
    [HttpGet("running")]
    public IActionResult GetRunning()
    {
        var tasks = _manager.GetRunningTasks();
        return Ok(tasks);
    }
}
