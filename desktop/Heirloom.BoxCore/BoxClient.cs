using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Heirloom.BoxCore;

public sealed record HealthProbe(bool Reachable, int? LatencyMs, string? Body, string? Failure = null);

public sealed record TrustOffer(string Host, string LeafSha256, string PinSha256, string? CaPem);

public static class BoxClient
{
    private static readonly SemaphoreSlim RecoverGate = new(1, 1);

    public static event Action? Unauthorized;

    /// <summary>
    /// One quiet refresh before the tray treats 401 as signed-out.
    /// Return true when a new owner session was stored.
    /// </summary>
    public static Func<CancellationToken, Task<bool>>? Recover { get; set; }

    private static async Task<HttpResponseMessage> SendObservedAsync(
        HttpClient http,
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        bool reportUnauthorized = true)
    {
        using var deadline = RequestDeadline.Link(cancellationToken, http.Timeout);
        var response = await http.SendAsync(request, deadline.Token).ConfigureAwait(false);
        if (reportUnauthorized && response.StatusCode == HttpStatusCode.Unauthorized)
        {
            var recovered = false;
            if (Recover is not null)
            {
                await RecoverGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    recovered = await Recover(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    RecoverGate.Release();
                }
            }

            if (!recovered)
            {
                Unauthorized?.Invoke();
            }
        }

        return response;
    }

    public static async Task<string> ProbeLeafAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        var uri = new Uri(BoxLink.Normalize(baseUrl));
        var port = uri.Port > 0 ? uri.Port : 443;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(uri.Host, port, cancellationToken).ConfigureAwait(false);
        X509Certificate2? captured = null;
        using var ssl = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) =>
        {
            // This callback returns true only so the probe can read the certificate.
            // App traffic uses CertificatePin.Validate and never accepts an unpinned error.
            if (certificate is not null)
            {
                captured = new X509Certificate2(certificate);
            }

            return true;
        });
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = uri.Host,
        }, cancellationToken).ConfigureAwait(false);
        if (captured is null)
        {
            throw new InvalidOperationException("The box did not present a certificate.");
        }

        using (captured)
        {
            return CertificatePin.Sha256Hex(captured.RawData);
        }
    }

    public static async Task<TrustOffer> OfferTrustAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        var uri = new Uri(BoxLink.Normalize(baseUrl));
        var leaf = await ProbeLeafAsync(baseUrl, cancellationToken).ConfigureAwait(false);
        string? pem = null;
        try
        {
            using var http = Create(baseUrl, leaf, null, TimeSpan.FromSeconds(15));
            using var response = await http.GetAsync(new Uri(uri, "/api/box/ca"), cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (text.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal))
                {
                    pem = text;
                }
            }
        }
        catch (HttpRequestException)
        {
            pem = null;
        }

        var pin = leaf;
        if (!string.IsNullOrWhiteSpace(pem))
        {
            try
            {
                using var root = X509Certificate2.CreateFromPem(pem);
                pin = CertificatePin.Sha256Hex(root.RawData);
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
            {
                pem = null;
                pin = leaf;
            }
        }

        return new TrustOffer(uri.Host, leaf, pin, pem);
    }

    public static async Task<BoxSessionBundle?> LoginAsync(
        string baseUrl,
        string email,
        string password,
        string pin,
        string? caPem,
        CancellationToken cancellationToken = default)
    {
        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(20));
        var payload = JsonSerializer.Serialize(new { email, password });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(Api(baseUrl, "/api/auth/box-login"), content, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(text);
        return BoxSessionBundle.FromApi(doc.RootElement);
    }

    public static async Task<BoxSessionBundle?> RefreshAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string? sessionToken,
        string? refreshToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken) && string.IsNullOrWhiteSpace(refreshToken))
        {
            return null;
        }

        try
        {
            using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(20));
            using var request = new HttpRequestMessage(HttpMethod.Post, Api(baseUrl, "/api/auth/refresh"));
            if (!string.IsNullOrWhiteSpace(sessionToken))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
            }

            request.Content = new StringContent(
                JsonSerializer.Serialize(new { refresh_token = refreshToken ?? "" }),
                Encoding.UTF8,
                "application/json");
            using var response = await SendObservedAsync(http, request, cancellationToken, reportUnauthorized: false).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(text);
            return BoxSessionBundle.FromApi(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            return null;
        }
    }

    public static async Task<HealthProbe> HealthAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using var http = Create(baseUrl, pin, caPem, RequestDeadline.Health);
            using var deadline = RequestDeadline.Link(cancellationToken, http.Timeout);
            using var response = await http.GetAsync(Api(baseUrl, "/api/health"), deadline.Token).ConfigureAwait(false);
            clock.Stop();
            var text = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(text))
            {
                return new HealthProbe(false, (int)clock.ElapsedMilliseconds, null);
            }

            return new HealthProbe(true, (int)clock.ElapsedMilliseconds, text);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or UriFormatException or TimeoutException)
        {
            clock.Stop();
            var failure = CertificatePin.IsValidationFailure(ex) ? CertificatePin.CheckFailed : null;
            return new HealthProbe(false, null, null, failure);
        }
    }

    public static async Task<bool> SetObserverPausedAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        bool paused,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            return false;
        }

        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Post, Api(baseUrl, paused ? "/api/observer/pause" : "/api/observer/resume"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    public static async Task<bool> SetAudioStreamAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        string source,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            return false;
        }

        var payload = source == "mic"
            ? JsonSerializer.Serialize(new { mic = enabled })
            : JsonSerializer.Serialize(new { system = enabled });
        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Put, Api(baseUrl, "/api/observer/audio"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    public static async Task<string?> GetAssistLiveAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            return null;
        }

        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, Api(baseUrl, "/api/assist/live"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string?> GetAssistMicAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            return null;
        }

        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, Api(baseUrl, "/api/assist/live/mic"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string?> GetCaretakerCompanionAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            return null;
        }

        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, Api(baseUrl, "/api/caretaker/companion"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    public static Task<bool> AckCaretakerCompanionAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        CancellationToken cancellationToken = default) =>
        PostAssistAsync(baseUrl, pin, caPem, sessionToken, "/api/caretaker/companion/ack", "{}", cancellationToken: cancellationToken);

    public static Task<bool> PutAssistSettingsAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        string json,
        CancellationToken cancellationToken = default) =>
        PostAssistAsync(baseUrl, pin, caPem, sessionToken, "/api/assist/live/settings", json, HttpMethod.Put, cancellationToken);

    public static async Task<bool> PostAssistAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        string path,
        string json,
        HttpMethod? method = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            return false;
        }

        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, Api(baseUrl, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    public static async Task<byte[]?> GetAssistAudioAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        string audioId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken) || string.IsNullOrWhiteSpace(audioId))
        {
            return null;
        }

        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, Api(baseUrl, "/api/assist/live/audio/" + Uri.EscapeDataString(audioId)));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<bool> PostAudioAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        string source,
        byte[] pcm,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken) || pcm.Length == 0)
        {
            return false;
        }

        if (source is not ("system" or "mic"))
        {
            return false;
        }

        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Post, Api(baseUrl, "/api/observer/audio/" + source));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        request.Headers.TryAddWithoutValidation("X-Heirloom-Sample-Rate", PcmConvert.TargetRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Content = new ByteArrayContent(pcm);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    public static async Task<bool> PostScreenAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        byte[] jpeg,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken) || jpeg.Length == 0)
        {
            return false;
        }

        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Post, Api(baseUrl, "/api/observer/screen"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        request.Content = new ByteArrayContent(jpeg);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    public static async Task<int> SessionStatusAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            return 0;
        }

        try
        {
            using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(8));
            using var request = new HttpRequestMessage(HttpMethod.Get, Api(baseUrl, "/api/auth/me"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
            using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
            return (int)response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return 0;
        }
    }

    public static async Task LogoutAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            return;
        }

        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(8));
        using var request = new HttpRequestMessage(HttpMethod.Post, Api(baseUrl, "/api/auth/logout"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await SendObservedAsync(http, request, cancellationToken, reportUnauthorized: false).ConfigureAwait(false);
    }

    public static HttpClient Create(string baseUrl, string? pin, string? caPem, TimeSpan timeout)
    {
        var host = new Uri(BoxLink.Normalize(baseUrl)).Host;
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = RequestDeadline.Connect,
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
                {
                    X509Certificate2? leaf = cert is null ? null : new X509Certificate2(cert);
                    try
                    {
                        return CertificatePin.Validate(
                            boxMode: true,
                            boxHost: host,
                            pinnedFingerprint: pin,
                            caPem: caPem,
                            requestHost: host,
                            cert: leaf,
                            chain: chain,
                            errors: errors);
                    }
                    finally
                    {
                        leaf?.Dispose();
                    }
                },
            },
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = timeout };
    }

    public static async Task<BoxExchange> ExchangeAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        string path,
        string? json,
        HttpMethod? method = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            return new BoxExchange(0, null, null);
        }

        using var http = Create(baseUrl, pin, caPem, timeout ?? TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, Api(baseUrl, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var media = response.Content.Headers.ContentType?.MediaType ?? "";
        if (media.StartsWith("audio", StringComparison.OrdinalIgnoreCase) ||
            media.StartsWith("image", StringComparison.OrdinalIgnoreCase))
        {
            return new BoxExchange((int)response.StatusCode, null, bytes);
        }

        return new BoxExchange((int)response.StatusCode, Encoding.UTF8.GetString(bytes), bytes);
    }

    public static async Task<BoxExchange> ExchangeBytesAsync(
        string baseUrl,
        string? pin,
        string? caPem,
        string sessionToken,
        string path,
        byte[] body,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken) || body.Length == 0)
        {
            return new BoxExchange(0, null, null);
        }

        using var http = Create(baseUrl, pin, caPem, TimeSpan.FromSeconds(60));
        using var request = new HttpRequestMessage(HttpMethod.Post, Api(baseUrl, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken.Trim());
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var response = await SendObservedAsync(http, request, cancellationToken).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return new BoxExchange((int)response.StatusCode, Encoding.UTF8.GetString(bytes), bytes);
    }

    private static Uri Api(string baseUrl, string path) => new(new Uri(BoxLink.Normalize(baseUrl) + "/"), path.TrimStart('/'));
}

public readonly record struct BoxExchange(int Status, string? Text, byte[]? Bytes);
