using System.Security.Cryptography;
using Billboard.Application.Contracts;
using Microsoft.AspNetCore.DataProtection;

namespace Billboard.Api.Infrastructure;

/// <summary>Шифрует и расшифровывает токены устройств через ASP.NET Core DataProtection.</summary>
public sealed class DataProtectionDeviceTokenProtector(IDataProtectionProvider dataProtectionProvider) : IDeviceTokenProtector
{
    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector("Billboard.DeviceToken.v1");

    public string Protect(string plainToken) => _protector.Protect(plainToken);

    public string? TryUnprotect(string? protectedToken)
    {
        if (string.IsNullOrWhiteSpace(protectedToken)) return null;
        try
        {
            return _protector.Unprotect(protectedToken);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>
/// Формирует и проверяет временные подписанные токены для HTTP-доступа к медиафайлам.
/// Позволяет симуляторам и браузерам скачивать/смотреть видео по HTTP даже при использовании LocalVideoStorage.
/// </summary>
public sealed class MediaTokenService(IDataProtectionProvider dataProtectionProvider)
{
    private readonly ITimeLimitedDataProtector _protector =
        dataProtectionProvider.CreateProtector("Billboard.MediaDownload.v1").ToTimeLimitedDataProtector();

    public string CreateToken(Guid videoId, bool preferVariant, TimeSpan ttl)
    {
        var effectiveTtl = ttl < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : ttl;
        var payload = $"{videoId:N}:{(preferVariant ? "v" : "o")}";
        return _protector.Protect(payload, effectiveTtl);
    }

    public bool TryParseToken(string token, out Guid videoId, out bool preferVariant)
    {
        videoId = Guid.Empty;
        preferVariant = true;
        if (string.IsNullOrWhiteSpace(token)) return false;

        try
        {
            var payload = _protector.Unprotect(token);
            var parts = payload.Split(':');
            if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out videoId))
                return false;

            preferVariant = parts[1] == "v";
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public Uri BuildAbsoluteUrl(HttpRequest request, Guid videoId, bool preferVariant, TimeSpan ttl)
    {
        var token = CreateToken(videoId, preferVariant, ttl);
        var host = request.Host.HasValue ? request.Host.Value : "localhost:8080";
        var scheme = string.IsNullOrWhiteSpace(request.Scheme) ? "http" : request.Scheme;
        var pathBase = request.PathBase.HasValue ? request.PathBase.Value.TrimEnd('/') : string.Empty;
        return new Uri($"{scheme}://{host}{pathBase}/api/v1/media/files/{token}", UriKind.Absolute);
    }
}
