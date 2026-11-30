using Billboard.Api.Infrastructure;
using Billboard.Application.Contracts;
using Billboard.Application.Scheduling;
using Billboard.Domain.Enums;
using Billboard.Infrastructure.Media;
using Billboard.Infrastructure.Persistence;
using Billboard.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Billboard.Api.Controllers;

/// <summary>
/// Просмотр трансляций билбордов: возвращает текущий плейлист активных размещений,
/// состояние устройства и подписанные ссылки на видеопоток для клиента и администратора.
/// </summary>
[ApiController]
[Authorize]
[Route("api/v1/streams")]
public class StreamsController(
    AppDbContext db,
    MediaTokenService mediaTokens,
    IOptions<MediaOptions> mediaOptions) : ApiControllerBase
{
    private static readonly PlacementStatus[] BroadcastingStatuses =
    [
        PlacementStatus.Scheduled,
        PlacementStatus.Downloading,
        PlacementStatus.Ready,
        PlacementStatus.Active
    ];

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<BillboardStreamDto>>> List(
        [FromQuery] bool all = false,
        [FromQuery] Guid? billboardId = null,
        CancellationToken ct = default)
    {
        var query = db.Billboards.AsNoTracking().AsQueryable();

        if (billboardId is { } targetId)
        {
            query = query.Where(b => b.Id == targetId);
            if (!IsAdmin)
                query = query.Where(b => b.Status != BillboardStatus.Disabled);
        }
        else if (IsAdmin && all)
        {
            // Администратор видит все устройства системы.
        }
        else if (!all)
        {
            var userId = UserId;
            query = query.Where(b => b.Status != BillboardStatus.Disabled
                                     && (b.OwnerId == userId
                                         || db.AdPlacements.Any(p => p.BillboardId == b.Id && p.OwnerId == userId)));
        }
        else
        {
            query = query.Where(b => b.Status != BillboardStatus.Disabled);
        }

        var billboards = await query.OrderBy(b => b.Name).ToListAsync(ct);
        if (billboards.Count == 0)
            return Ok(Array.Empty<BillboardStreamDto>());

        var ids = billboards.Select(b => b.Id).ToList();
        var now = DateTimeOffset.UtcNow;
        var ttl = TimeSpan.FromMinutes(Math.Max(60, mediaOptions.Value.DownloadUrlTtlMinutes));

        var placements = await db.AdPlacements.AsNoTracking()
            .Include(p => p.VideoAsset)
            .Where(p => ids.Contains(p.BillboardId) && BroadcastingStatuses.Contains(p.Status))
            .ToListAsync(ct);

        var cacheMap = await db.DeviceCachedVideos.AsNoTracking()
            .Where(c => ids.Contains(c.BillboardId))
            .GroupBy(c => c.BillboardId)
            .Select(g => new { BillboardId = g.Key, Bytes = g.Sum(x => x.SizeBytes) })
            .ToDictionaryAsync(x => x.BillboardId, x => x.Bytes, ct);

        var recentEvents = await db.PlaybackEvents.AsNoTracking()
            .Where(e => ids.Contains(e.BillboardId) && e.Result == PlaybackResult.Completed)
            .ToListAsync(ct);

        var latestByBillboard = recentEvents
            .GroupBy(e => e.BillboardId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(e => e.StartedAt).First());

        var result = new List<BillboardStreamDto>(billboards.Count);
        var tokenCache = new Dictionary<Guid, (string Token, string Url)>();

        foreach (var billboard in billboards)
        {
            var localNow = TimeZoneInfo.ConvertTime(now, TimeZones.Resolve(billboard.TimeZoneId));
            var activePlacements = placements
                .Where(p => p.BillboardId == billboard.Id
                            && p.VideoAsset is { Status: VideoStatus.Ready }
                            && p.StartAt <= now && now < p.EndAt
                            && DeviceService.IsWithinSchedule(p, localNow))
                .OrderByDescending(p => p.MinimumPlaysPerHour)
                .ThenBy(p => p.CreatedAt)
                .ToList();

            var playlist = new List<StreamPlaylistItemDto>(activePlacements.Count);
            foreach (var placement in activePlacements)
            {
                var video = placement.VideoAsset!;
                if (!tokenCache.TryGetValue(video.Id, out var mediaLink))
                {
                    var token = mediaTokens.CreateToken(video.Id, preferVariant: true, ttl);
                    var url = mediaTokens.BuildAbsoluteUrl(Request, video.Id, preferVariant: true, ttl).ToString();
                    mediaLink = (token, url);
                    tokenCache[video.Id] = mediaLink;
                }

                playlist.Add(new StreamPlaylistItemDto(
                    placement.Id,
                    video.Id,
                    video.OriginalFileName,
                    string.IsNullOrWhiteSpace(video.ContentType) ? "video/mp4" : video.ContentType,
                    video.DurationSeconds ?? 15m,
                    placement.MinimumPlaysPerHour,
                    mediaLink.Token,
                    mediaLink.Url));
            }

            latestByBillboard.TryGetValue(billboard.Id, out var lastEvent);
            var currentItem = lastEvent is not null
                ? playlist.FirstOrDefault(item => item.VideoAssetId == lastEvent.VideoAssetId) ?? playlist.FirstOrDefault()
                : playlist.FirstOrDefault();

            var isOnline = billboard.Status == BillboardStatus.Online;
            var isBroadcasting = billboard.Status != BillboardStatus.Disabled && playlist.Count > 0;

            result.Add(new BillboardStreamDto(
                billboard.Id,
                billboard.Name,
                billboard.Address,
                billboard.Status.ToString(),
                billboard.LastSeenAt,
                billboard.TimeZoneId,
                cacheMap.GetValueOrDefault(billboard.Id),
                billboard.CapacityBytes,
                isOnline,
                isBroadcasting,
                currentItem?.VideoAssetId,
                currentItem?.FileName,
                lastEvent?.StartedAt,
                playlist));
        }

        return Ok(result);
    }
}
