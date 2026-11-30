using Billboard.Api.Infrastructure;
using Billboard.Application.Contracts;
using Billboard.Infrastructure.Media;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Billboard.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/videos")]
public class VideosController(
    IVideoService videos,
    MediaTokenService mediaTokens,
    IOptions<MediaOptions> mediaOptions) : ApiControllerBase
{
    /// <summary>Медиатека текущего клиента (администратор может запросить все: ?all=true).</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<VideoDto>>> List([FromQuery] bool all, CancellationToken ct) =>
        Ok(await videos.ListAsync(UserId, all && IsAdmin, ct));

    /// <summary>Шаг 1. Создать задачу загрузки; сервер проверяет формат, лимиты тарифа и размер.</summary>
    [HttpPost("uploads")]
    public async Task<ActionResult<UploadInitDto>> CreateUpload([FromBody] CreateUploadRequest request, CancellationToken ct)
    {
        var result = await videos.CreateUploadAsync(UserId, request, ct);
        return Created($"/api/v1/videos/{result.VideoId}", result);
    }

    /// <summary>
    /// Шаг 2. Передать файл «как есть» телом запроса (Content-Type: application/octet-stream).
    /// Файл не проходит через JSON; лимит размера контролируется по тарифу на лету.
    /// </summary>
    [HttpPut("{id:guid}/content")]
    [DisableRequestSizeLimit]
    public async Task<ActionResult<VideoDto>> UploadContent(Guid id, CancellationToken ct) =>
        Ok(await videos.UploadContentAsync(UserId, IsAdmin, id, Request.Body, ct));

    /// <summary>Импорт видео по ссылке (с защитой от обращений во внутренние сети).</summary>
    [HttpPost("import-url")]
    public async Task<ActionResult<VideoDto>> ImportUrl([FromBody] ImportUrlRequest request, CancellationToken ct)
    {
        var result = await videos.ImportFromUrlAsync(UserId, request.Url, ct);
        return Created($"/api/v1/videos/{result.Id}", result);
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<VideoDto>> Get(Guid id, CancellationToken ct) =>
        Ok(await videos.GetAsync(UserId, IsAdmin, id, ct));

    /// <summary>Удаление запрещено (409 VIDEO_IN_USE), пока видео используется активными размещениями.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await videos.DeleteAsync(UserId, IsAdmin, id, ct);
        return NoContent();
    }

    /// <summary>Временная HTTP-ссылка на скачивание оригинала.</summary>
    [HttpGet("{id:guid}/download")]
    public async Task<IActionResult> Download(Guid id, CancellationToken ct)
    {
        var url = await videos.GetDownloadUrlAsync(UserId, IsAdmin, id, ct);
        if (url.IsFile)
        {
            var ttl = TimeSpan.FromMinutes(Math.Max(1, mediaOptions.Value.DownloadUrlTtlMinutes));
            url = mediaTokens.BuildAbsoluteUrl(Request, id, preferVariant: false, ttl);
        }
        return Ok(new { url = url.ToString() });
    }

    /// <summary>Временная подписанная ссылка для предпросмотра видео в веб-интерфейсе.</summary>
    [HttpGet("{id:guid}/playback-link")]
    public async Task<ActionResult<VideoPlaybackLinkDto>> PlaybackLink(Guid id, CancellationToken ct)
    {
        var video = await videos.GetAsync(UserId, IsAdmin, id, ct);
        if (!video.Status.Equals("Ready", StringComparison.OrdinalIgnoreCase))
            return Conflict(new { code = "VIDEO_NOT_READY", message = "Видео ещё не готово к воспроизведению." });

        var ttl = TimeSpan.FromMinutes(Math.Max(15, mediaOptions.Value.DownloadUrlTtlMinutes));
        var token = mediaTokens.CreateToken(id, preferVariant: true, ttl);
        var absoluteUrl = mediaTokens.BuildAbsoluteUrl(Request, id, preferVariant: true, ttl).ToString();
        return Ok(new VideoPlaybackLinkDto(id, token, absoluteUrl, DateTimeOffset.UtcNow.Add(ttl)));
    }

    /// <summary>Потоковое воспроизведение видео с проверкой прав доступа (Bearer).</summary>
    [HttpGet("{id:guid}/stream")]
    public async Task<IActionResult> Stream(Guid id, CancellationToken ct)
    {
        await videos.GetAsync(UserId, IsAdmin, id, ct);
        var media = await videos.OpenPlaybackStreamAsync(id, preferVariant: true, ct);
        return File(media.Content, media.ContentType, enableRangeProcessing: true);
    }
}
