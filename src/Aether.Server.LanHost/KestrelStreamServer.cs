using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace Aether.Server.LanHost;

public sealed class KestrelStreamServer : IAsyncDisposable
{
    private const string DefaultCsp =
        "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    private const string FaviconCsp =
        "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    private const string WatchPageCsp =
        "default-src 'self'; media-src 'self'; img-src 'self' data:; style-src 'unsafe-inline'; script-src 'unsafe-inline'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    private static readonly byte[] FaviconBytes = LoadEmbeddedBytes("favicon.svg");

    private WebApplication? _app;
    private string? _currentlyHostedFilePath;
    private readonly IPAddress _bindAddress;
    private readonly WatcherTracker _watchers = new();
    public int ActivePort { get; private set; }

    public KestrelStreamServer(int port = 8443, IPAddress? bindAddress = null)
    {
        ActivePort = port;
        _bindAddress = bindAddress ?? IPAddress.Any;
    }

    public string SessionToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));

    public void SetActiveFile(string filePath)
    {
        if (File.Exists(filePath))
        {
            _currentlyHostedFilePath = filePath;
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(_bindAddress, ActivePort));
        _app = builder.Build();

        // Baseline security headers on every response (including 401/404); endpoints with richer content override CSP.
        _app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            IHeaderDictionary headers = context.Response.Headers;
            headers.CacheControl = "no-store";
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            headers.ContentSecurityPolicy = DefaultCsp;
            await next(context);
        });

        _app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            IPAddress? remote = context.Connection.RemoteIpAddress;
            if (remote is null || context.Request.Path != "/stream/video" || !IsValidToken(context.Request.Query["t"]))
            {
                await next(context);
                return;
            }
            _watchers.Begin(remote, Environment.TickCount64);
            try
            {
                await next(context);
            }
            finally
            {
                _watchers.End(remote, Environment.TickCount64);
            }
        });

        // HTTP 206 Partial Content Stream
        _app.MapGet("/stream/video", (string? t) =>
        {
            if (!IsValidToken(t)) return Results.Unauthorized();
            if (string.IsNullOrEmpty(_currentlyHostedFilePath) || !File.Exists(_currentlyHostedFilePath))
                return Results.NotFound();
            return Results.File(_currentlyHostedFilePath, ContentTypeFor(_currentlyHostedFilePath),
                                enableRangeProcessing: true);
        });

        // The browser tab icon; made by tools/make_app_icon.py, follows the phone's light or dark setting.
        _app.MapGet("/favicon.svg", (HttpContext context) =>
        {
            context.Response.Headers.ContentSecurityPolicy = FaviconCsp;
            return Results.Bytes(FaviconBytes, "image/svg+xml");
        });

        // Lightweight connectivity probe for the phone player's connection badge; excluded from watcher counting.
        _app.MapGet("/ping", (string? t) =>
        {
            if (!IsValidToken(t)) return Results.Unauthorized();
            return Results.NoContent();
        });

        // Mobile Video Viewer Shell
        _app.MapGet("/watch", (HttpContext context, string? t) =>
        {
            if (!IsValidToken(t)) return Results.Unauthorized();
            string? activePath = _currentlyHostedFilePath;
            string mime = activePath is null ? "video/mp4" : ContentTypeFor(activePath);
            string? fileTitle = activePath is null ? null : Path.GetFileNameWithoutExtension(activePath);
            string title = string.IsNullOrWhiteSpace(fileTitle) ? "Aether" : fileTitle;

            context.Response.Headers.ContentSecurityPolicy = WatchPageCsp;
            return Results.Content(WatchPage.Build(t!, mime, title), "text/html; charset=utf-8");
        });

        try
        {
            await _app.StartAsync(cancellationToken);
        }
        catch
        {
            await _app.DisposeAsync(); // let go of anything bound before the failure
            _app = null;
            throw;
        }
        if (ActivePort == 0 && _app.Urls.Any())
        {
            ActivePort = new Uri(_app.Urls.First()).Port;
        }
    }

    public string GetLocalIpAddress()
    {
        try
        {
            var preferred = LanAddressPicker.PickFromSystem();
            if (preferred is not null) return preferred.ToString();

            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("10.255.255.255", 1);
            var endPoint = socket.LocalEndPoint as IPEndPoint;
            return endPoint?.Address.ToString() ?? "127.0.0.1";
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    public string GetMobileWatchUrl() => GetMobileWatchUrl(GetLocalIpAddress());

    public string GetMobileWatchUrl(string host) => $"http://{host}:{ActivePort}/watch?t={SessionToken}";

    /// <summary>How many devices are watching now; cheap enough to ask every second or two.</summary>
    public int WatcherCount => _watchers.Count(Environment.TickCount64);

    /// <summary>
    /// True when starting failed because the port is taken, by another app or by a range Windows keeps for itself
    /// (Hyper-V and WSL reserve some, which reports as access denied).
    /// </summary>
    public static bool IsPortUnavailable(Exception error)
    {
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            if (e is AddressInUseException
                || e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied })
            {
                return true;
            }
        }
        return false;
    }

    private static readonly System.Text.Encoding Utf8 = System.Text.Encoding.UTF8;

    private bool IsValidToken(string? t) =>
        t is not null && CryptographicOperations.FixedTimeEquals(Utf8.GetBytes(t), Utf8.GetBytes(SessionToken));

    private static byte[] LoadEmbeddedBytes(string resourceName)
    {
        using Stream stream = typeof(KestrelStreamServer).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' was not found.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".mkv" => "video/x-matroska",
        _ => "application/octet-stream"
    };

    public async ValueTask DisposeAsync()
    {
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = null;
        }
    }
}
