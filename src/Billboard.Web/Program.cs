using Billboard.Web.Components;
using Billboard.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;

var builder = WebApplication.CreateBuilder(args);

if (builder.Configuration["DataProtection:KeysPath"] is { Length: > 0 } keysPath)
    builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keysPath));

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddScoped<ApiSession>();
builder.Services.AddScoped<ProtectedSessionStorage>();
builder.Services.AddScoped<BrowserAuthStorage>();
var apiBaseUrl = builder.Configuration["BillboardApi:BaseUrl"] ?? "http://localhost:5002/";
if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var apiUri))
    throw new InvalidOperationException("BillboardApi:BaseUrl must be an absolute URL.");
builder.Services.AddHttpClient<BillboardApiClient>(client =>
{
    client.BaseAddress = apiUri;
    // Загрузка и сжатие видео на сервере (ffmpeg) может занимать несколько минут.
    client.Timeout = TimeSpan.FromMinutes(10);
});
builder.Services.AddHttpClient("BillboardMediaProxy", client =>
{
    client.BaseAddress = apiUri;
    client.Timeout = Timeout.InfiniteTimeSpan;
});
var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

// Прокси потоковой выдачи видео: браузер загружает ролики с того же origin, без CORS и проблем с внутренним хостом Docker (api:8080).
app.MapGet("/media/files/{token}", async (string token, HttpContext context, IHttpClientFactory clientFactory, CancellationToken ct) =>
{
    var client = clientFactory.CreateClient("BillboardMediaProxy");
    using var upstreamRequest = new HttpRequestMessage(HttpMethod.Get, $"api/v1/media/files/{Uri.EscapeDataString(token)}");
    if (context.Request.Headers.TryGetValue("Range", out var range))
        upstreamRequest.Headers.TryAddWithoutValidation("Range", range.ToArray());
    if (context.Request.Headers.TryGetValue("If-Range", out var ifRange))
        upstreamRequest.Headers.TryAddWithoutValidation("If-Range", ifRange.ToArray());

    using var upstreamResponse = await client.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, ct);
    context.Response.StatusCode = (int)upstreamResponse.StatusCode;

    if (upstreamResponse.Content.Headers.ContentType is { } contentType)
        context.Response.ContentType = contentType.ToString();
    if (upstreamResponse.Content.Headers.ContentLength is { } contentLength)
        context.Response.ContentLength = contentLength;
    if (upstreamResponse.Content.Headers.ContentRange is { } contentRange)
        context.Response.Headers["Content-Range"] = contentRange.ToString();
    if (upstreamResponse.Headers.TryGetValues("Accept-Ranges", out var acceptRanges))
        context.Response.Headers["Accept-Ranges"] = acceptRanges.ToArray();

    await using var upstreamStream = await upstreamResponse.Content.ReadAsStreamAsync(ct);
    await upstreamStream.CopyToAsync(context.Response.Body, ct);
});

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
