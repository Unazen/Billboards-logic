using System.Security.Cryptography;
using System.Text;
using Billboard.Application.Common;
using Billboard.Application.Contracts;
using Billboard.Domain.Entities;
using Billboard.Domain.Enums;
using Billboard.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Billboard.Infrastructure.Services;

public sealed class BillboardService(AppDbContext db, IDeviceTokenProtector? tokenProtector = null) : IBillboardService
{
    public async Task<IReadOnlyList<BillboardDto>> ListAsync(
        bool includeDisabled, Guid? ownerUserId = null, CancellationToken ct = default)
    {
        var query = db.Billboards.AsNoTracking().AsQueryable();
        if (!includeDisabled) query = query.Where(b => b.Status != BillboardStatus.Disabled);

        // «Мои» устройства: владение или действующее/прошлое размещение пользователя.
        if (ownerUserId is { } userId)
            query = query.Where(b => b.OwnerId == userId
                                     || db.AdPlacements.Any(p => p.BillboardId == b.Id && p.OwnerId == userId));

        var items = await query.OrderBy(b => b.Name).ToListAsync(ct);
        return items.Select(Map).ToList();
    }

    public async Task<BillboardDto> GetAsync(Guid id, CancellationToken ct = default) =>
        Map(await db.Billboards.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct)
            ?? throw AppException.NotFound("Билборд"));

    public async Task<BillboardCreatedDto> CreateAsync(BillboardUpsertRequest r, CancellationToken ct = default)
    {
        await EnsureOwnerExistsAsync(r.OwnerId, ct);
        var billboard = new BillboardDevice { Id = Guid.NewGuid() };
        Apply(billboard, r);

        var token = GenerateToken(billboard.Id);
        billboard.DeviceTokenHash = HashToken(token);
        billboard.DeviceTokenProtected = tokenProtector is not null ? tokenProtector.Protect(token) : token;

        db.Billboards.Add(billboard);
        SystemLogWriter.Add(db, null, "BillboardCreated", nameof(BillboardDevice), billboard.Id);
        await db.SaveChangesAsync(ct);
        return new BillboardCreatedDto(Map(billboard), token);
    }

    public async Task<BillboardDto> UpdateAsync(Guid id, BillboardUpsertRequest r, CancellationToken ct = default)
    {
        await EnsureOwnerExistsAsync(r.OwnerId, ct);
        var billboard = await db.Billboards.FirstOrDefaultAsync(b => b.Id == id, ct)
                        ?? throw AppException.NotFound("Билборд");
        Apply(billboard, r);
        SystemLogWriter.Add(db, null, "BillboardUpdated", nameof(BillboardDevice), id);
        await db.SaveChangesAsync(ct);
        return Map(billboard);
    }

    public async Task<BillboardDto> DisableAsync(Guid id, CancellationToken ct = default)
    {
        var billboard = await db.Billboards.FirstOrDefaultAsync(b => b.Id == id, ct)
                        ?? throw AppException.NotFound("Билборд");
        billboard.Status = BillboardStatus.Disabled;
        SystemLogWriter.Add(db, null, "BillboardDisabled", nameof(BillboardDevice), id);
        await db.SaveChangesAsync(ct);
        return Map(billboard);
    }

    public async Task<BillboardDto> EnableAsync(Guid id, CancellationToken ct = default)
    {
        var billboard = await db.Billboards.FirstOrDefaultAsync(b => b.Id == id, ct)
                        ?? throw AppException.NotFound("Билборд");
        if (billboard.Status == BillboardStatus.Disabled)
            billboard.Status = BillboardStatus.Offline;
        SystemLogWriter.Add(db, null, "BillboardEnabled", nameof(BillboardDevice), id);
        await db.SaveChangesAsync(ct);
        return Map(billboard);
    }

    private static readonly PlacementStatus[] BlockingPlacementStatuses =
    [
        PlacementStatus.PendingPayment,
        PlacementStatus.Scheduled,
        PlacementStatus.Downloading,
        PlacementStatus.Ready,
        PlacementStatus.Active,
        PlacementStatus.Paused
    ];

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var billboard = await db.Billboards.FirstOrDefaultAsync(b => b.Id == id, ct)
                        ?? throw AppException.NotFound("Билборд");

        var activePlacements = await db.AdPlacements
            .Where(p => p.BillboardId == id && BlockingPlacementStatuses.Contains(p.Status))
            .Select(p => p.Id)
            .ToListAsync(ct);

        if (activePlacements.Count > 0)
            throw AppException.Conflict("BILLBOARD_IN_USE",
                $"Нельзя удалить билборд: на нём есть активные или ожидающие оплаты размещения ({activePlacements.Count}). Сначала отмените их.",
                new { placementIds = activePlacements });

        // Освобождаем остатки резервов у неактивных размещений (например, групповых черновиков) перед удалением.
        var inactivePlacements = await db.AdPlacements
            .Where(p => p.BillboardId == id)
            .ToListAsync(ct);

        if (inactivePlacements.Count > 0)
        {
            var placementIds = inactivePlacements.Select(p => p.Id).ToList();
            var reservations = await db.BudgetReservations
                .Where(r => placementIds.Contains(r.PlacementId))
                .ToListAsync(ct);

            var ledger = new WalletLedger(db);
            foreach (var reservation in reservations)
            {
                var remaining = reservation.Remaining;
                if (remaining > 0)
                {
                    var wallet = await db.Wallets.FirstOrDefaultAsync(w => w.Id == reservation.WalletId, ct);
                    if (wallet is not null)
                    {
                        var newReleased = reservation.ReleasedAmount + remaining;
                        ledger.Release(wallet, remaining, $"release:{reservation.Id:N}:{newReleased:0.####}",
                            reservation.PlacementId, "Возврат резерва при удалении билборда");
                        reservation.ReleasedAmount = newReleased;
                    }
                }
            }

            if (reservations.Count > 0)
                db.BudgetReservations.RemoveRange(reservations);

            db.AdPlacements.RemoveRange(inactivePlacements);
        }

        var memberships = await db.BillboardGroupMembers.Where(m => m.BillboardId == id).ToListAsync(ct);
        if (memberships.Count > 0) db.BillboardGroupMembers.RemoveRange(memberships);

        var heartbeats = await db.DeviceHeartbeats.Where(h => h.BillboardId == id).ToListAsync(ct);
        if (heartbeats.Count > 0) db.DeviceHeartbeats.RemoveRange(heartbeats);

        var cached = await db.DeviceCachedVideos.Where(c => c.BillboardId == id).ToListAsync(ct);
        if (cached.Count > 0) db.DeviceCachedVideos.RemoveRange(cached);

        db.Billboards.Remove(billboard);
        SystemLogWriter.Add(db, null, "BillboardDeleted", nameof(BillboardDevice), id, "OK", billboard.Name);
        await db.SaveChangesAsync(ct);
    }

    public async Task<BillboardCreatedDto> RotateDeviceTokenAsync(Guid id, CancellationToken ct = default)
    {
        var billboard = await db.Billboards.FirstOrDefaultAsync(b => b.Id == id, ct)
                        ?? throw AppException.NotFound("Билборд");
        var token = GenerateToken(id);
        billboard.DeviceTokenHash = HashToken(token);
        billboard.DeviceTokenProtected = tokenProtector is not null ? tokenProtector.Protect(token) : token;
        SystemLogWriter.Add(db, null, "DeviceTokenRotated", nameof(BillboardDevice), id);
        await db.SaveChangesAsync(ct);
        return new BillboardCreatedDto(Map(billboard), token);
    }

    public async Task<BillboardConnectionDto> GetConnectionInfoAsync(Guid id, string apiBaseUrl, CancellationToken ct = default)
    {
        var billboard = await db.Billboards.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct)
                        ?? throw AppException.NotFound("Билборд");

        var normalizedApi = string.IsNullOrWhiteSpace(apiBaseUrl)
            ? "http://localhost:8080"
            : apiBaseUrl.Trim().TrimEnd('/');

        var plainToken = tokenProtector is not null
            ? tokenProtector.TryUnprotect(billboard.DeviceTokenProtected)
            : billboard.DeviceTokenProtected;

        // Проверяем, что расшифрованный токен совпадает с актуальным SHA-256 хэшем.
        if (!string.IsNullOrEmpty(plainToken)
            && !string.Equals(HashToken(plainToken), billboard.DeviceTokenHash, StringComparison.Ordinal))
        {
            plainToken = null;
        }

        var tokenPlaceholder = plainToken ?? "<ПЕРЕВЫПУСТИТЕ_ТОКЕН>";
        var bashCmd = $"dotnet run --project src/Billboard.Simulator -- --billboard-id {billboard.Id} --device-token \"{tokenPlaceholder}\" --api {normalizedApi}";
        var psCmd = $"dotnet run --project src/Billboard.Simulator -- --billboard-id {billboard.Id} --device-token \"{tokenPlaceholder}\" --api {normalizedApi}";
        var envSnippet = $"BILLBOARD_ID={billboard.Id}\nBILLBOARD_DEVICE_TOKEN={tokenPlaceholder}\nBILLBOARD_API_URL={normalizedApi}";

        return new BillboardConnectionDto(
            billboard.Id,
            billboard.Name,
            billboard.Address,
            billboard.Status.ToString(),
            plainToken,
            plainToken is not null,
            normalizedApi,
            bashCmd,
            psCmd,
            envSnippet);
    }

    public async Task HeartbeatAsync(Guid billboardId, HeartbeatRequest request, CancellationToken ct = default)
    {
        var billboard = await db.Billboards.FirstOrDefaultAsync(b => b.Id == billboardId, ct)
                        ?? throw AppException.NotFound("Билборд");

        var now = DateTimeOffset.UtcNow;
        var status = Enum.TryParse<BillboardStatus>(request.Status, true, out var parsed) ? parsed : BillboardStatus.Online;

        billboard.LastSeenAt = now;
        // Отключённый администратором билборд сам себя «включить» не может.
        if (billboard.Status != BillboardStatus.Disabled)
            billboard.Status = status == BillboardStatus.Disabled ? BillboardStatus.Online : status;

        db.DeviceHeartbeats.Add(new DeviceHeartbeat
        {
            Id = Guid.NewGuid(),
            BillboardId = billboardId,
            ReceivedAt = now,
            SimulatorVersion = request.SimulatorVersion,
            Status = billboard.Status
        });
        await db.SaveChangesAsync(ct);
    }

    // ---------- токены устройств ----------

    /// <summary>Формат токена: "{billboardId:N}.{случайные 32 байта в base64url}".</summary>
    public static string GenerateToken(Guid billboardId) =>
        $"{billboardId:N}.{Base64Url(RandomNumberGenerator.GetBytes(32))}";

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public static bool TryParseBillboardId(string token, out Guid billboardId)
    {
        billboardId = Guid.Empty;
        var dot = token.IndexOf('.');
        return dot > 0 && Guid.TryParseExact(token[..dot], "N", out billboardId);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void Apply(BillboardDevice b, BillboardUpsertRequest r)
    {
        b.OwnerId = r.OwnerId;
        b.Name = r.Name.Trim();
        b.Address = r.Address.Trim();
        b.Latitude = r.Latitude;
        b.Longitude = r.Longitude;
        if (r.CapacityBytes is > 0) b.CapacityBytes = r.CapacityBytes.Value;
        if (r.AdvertCapacitySecondsPerHour is > 0 and <= 3600) b.AdvertCapacitySecondsPerHour = r.AdvertCapacitySecondsPerHour.Value;
        b.PricePerPlay = r.PricePerPlay;
        if (!string.IsNullOrWhiteSpace(r.TimeZoneId)) b.TimeZoneId = r.TimeZoneId.Trim();
    }

    private async Task EnsureOwnerExistsAsync(Guid? ownerId, CancellationToken ct)
    {
        if (ownerId is { } id && !await db.Users.AnyAsync(u => u.Id == id, ct))
            throw AppException.NotFound("Владелец билборда");
    }

    public static BillboardDto Map(BillboardDevice b) => new(
        b.Id, b.Name, b.Address, b.Latitude, b.Longitude, b.CapacityBytes,
        b.AdvertCapacitySecondsPerHour, b.Status.ToString(), b.LastSeenAt, b.PricePerPlay, b.TimeZoneId,
        b.OwnerId);
}
