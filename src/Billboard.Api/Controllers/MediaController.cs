using Billboard.Api.Infrastructure;
using Billboard.Application.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Billboard.Api.Controllers;

/// <summary>
/// Потоковая выдача видеофайлов по временным подписанным ссылкам (с поддержкой Range для плеера и симуляторов).
/// </summary>
[ApiController]
[Route("api/v1/media")]
public class MediaController(IVideoService videos, MediaTokenService mediaTokens) : ControllerBase
{
    [HttpGet("files/{token}")]
    [AllowAnonymous]
    public async Task<IActionResult> StreamByToken(string token, CancellationToken ct)
    {
        if (!mediaTokens.TryParseToken(token, out var videoId, out var preferVariant))
            return Unauthorized(new { code = "INVALID_MEDIA_TOKEN", message = "Ссылка на видео недействительна или истекла." });

        var media = await videos.OpenPlaybackStreamAsync(videoId, preferVariant, ct);
        return File(media.Content, media.ContentType, enableRangeProcessing: true);
    }
}
