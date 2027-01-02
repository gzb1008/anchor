using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Anchor.Core;

namespace Anchor;

/// <summary>
/// Minimal loopback-only HTTP API for the browser extension and the local unlock page.
/// Built on TcpListener so it never needs admin rights, URL ACL reservations or http.sys.
/// </summary>
public sealed class LocalApiServer : IDisposable
{
    public const int DefaultPort = 18731;
    private static readonly JsonSerializerOptions JsonOut = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly AnchorService _service;
    private readonly LocalApiAuth _auth;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private long _lastExtensionSeenTicksUtc;
    private readonly HashSet<Task> _clientTasks = new();
    private readonly object _clientTasksSync = new();

    public int Port { get; }
    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }
    public DateTime? LastExtensionSeenUtc
    {
        get
        {
            var ticks = Volatile.Read(ref _lastExtensionSeenTicksUtc);
            return ticks <= 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    public LocalApiServer(AnchorService service, int port = DefaultPort)
    {
        _service = service;
        Port = port;
        _auth = new LocalApiAuth(service.RootDir);
    }

    public PairingCodeInfo CreatePairingCode() => _auth.CreatePairingCode();
    public IReadOnlyList<PairingClientInfo> PairedClients => _auth.ListClients();
    public bool RevokePairingClient(string clientId) => _auth.RevokeClient(clientId);
    public DateTime? CurrentPairingCodeExpiresUtc => _auth.CurrentCodeExpiresUtc;
    public string? PairingWarning => _auth.LastWarning;

    public void Start()
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Start();
            _listener = listener;
            _cts = new CancellationTokenSource();
            IsRunning = true;
            var token = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(listener, token));
            AppLog.Write($"api listening on 127.0.0.1:{Port}");
        }
        catch (Exception ex)
        {
            LastError = ex is SocketException se && se.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? $"端口 {Port} 已被其他程序占用"
                : ex.Message;
            IsRunning = false;
            AppLog.Write("api start failed: " + ex);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(token);
                var task = Task.Run(() => HandleClientAsync(client, token));
                lock (_clientTasksSync) _clientTasks.Add(task);
                _ = task.ContinueWith(done =>
                {
                    lock (_clientTasksSync) _clientTasks.Remove(done);
                }, TaskScheduler.Default);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                if (token.IsCancellationRequested) break;
                AppLog.Write("api accept error: " + ex.Message);
                try { await Task.Delay(300, token); } catch (OperationCanceledException) { break; }
            }
            catch (Exception ex)
            {
                AppLog.Write("api accept failed: " + ex);
                break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverToken)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using var stream = client.GetStream();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                // Generous ceiling: /api/unlock may wait for the optional AI judge (up to 120 s by config).
                timeout.CancelAfter(TimeSpan.FromSeconds(150));
                var token = timeout.Token;

                var headerEnd = -1;
                var contentLength = 0;
                using var ms = new MemoryStream();
                var buffer = new byte[8192];
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, 0, buffer.Length, token);
                    if (read <= 0) break;
                    ms.Write(buffer, 0, read);
                    if (ms.Length > 131072)
                    {
                        await WriteJsonAsync(stream, 413, new { error = "request too large" }, null, token);
                        return;
                    }
                    if (headerEnd < 0)
                    {
                        var current = ms.GetBuffer();
                        headerEnd = FindHeaderEnd(current, (int)ms.Length);
                        if (headerEnd >= 0)
                        {
                            var headerText = Encoding.ASCII.GetString(current, 0, headerEnd);
                            contentLength = ParseContentLength(headerText);
                            if (contentLength < 0 || contentLength > 65536)
                            {
                                await WriteJsonAsync(stream, 413, new { error = "request body too large" }, null, token);
                                return;
                            }
                        }
                    }
                    if (headerEnd >= 0 && ms.Length >= headerEnd + 4 + contentLength) break;
                }
                if (headerEnd < 0) return;

                var bytes = ms.ToArray();
                var lines = Encoding.ASCII.GetString(bytes, 0, headerEnd).Split(new[] { "\r\n" }, StringSplitOptions.None);
                if (lines.Length == 0) return;
                var requestLine = lines[0].Split(' ');
                if (requestLine.Length < 2) return;
                var method = requestLine[0].ToUpperInvariant();
                var rawTarget = requestLine[1];
                var qIndex = rawTarget.IndexOf('?');
                var path = qIndex >= 0 ? rawTarget[..qIndex] : rawTarget;
                var queryRaw = qIndex >= 0 ? rawTarget[(qIndex + 1)..] : "";

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 1; i < lines.Length; i++)
                {
                    var colon = lines[i].IndexOf(':');
                    if (colon > 0) headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                }
                headers.TryGetValue("Origin", out var origin);
                var originAllowed = IsOriginAllowed(origin);
                if (!originAllowed)
                {
                    await WriteJsonAsync(stream, 403, new { error = "origin not allowed" }, null, token);
                    return;
                }

                if (method == "OPTIONS")
                {
                    var extra = new List<string>
                    {
                        "Access-Control-Allow-Methods: GET, POST, OPTIONS",
                        "Access-Control-Allow-Headers: Content-Type, X-Anchor-Client-Id, X-Anchor-Timestamp, X-Anchor-Nonce, X-Anchor-Signature",
                        "Access-Control-Max-Age: 600",
                    };
                    await WriteResponseAsync(stream, 204, "text/plain; charset=utf-8", "", origin, extra, token);
                    return;
                }

                if (bytes.Length < headerEnd + 4 + contentLength) return;
                var bodyBytes = contentLength > 0 ? bytes.AsSpan(headerEnd + 4, contentLength).ToArray() : Array.Empty<byte>();
                var body = contentLength > 0 ? Encoding.UTF8.GetString(bodyBytes) : "";
                var query = ParseQuery(queryRaw);

                if (method == "GET" && path == "/api/health")
                {
                    await WriteJsonAsync(stream, 200, new
                    {
                        ok = true, name = "anchor", version = "0.12.1",
                        ticketsRemaining = _service.TicketsRemaining, now = _service.Now,
                    }, origin, token);
                    return;
                }

                if (method == "POST" && path == "/api/pair")
                {
                    using var pairDoc = TryParseJson(body);
                    if (pairDoc is null || pairDoc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        await WriteJsonAsync(stream, 400, new { success = false, error = "invalid json" }, origin, token);
                        return;
                    }
                    string ReadText(string name) => pairDoc.RootElement.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                        ? el.GetString() ?? "" : "";
                    // The pairing code is the authorization factor for this one endpoint. The response
                    // is signed with the newly supplied secret so the extension can reject a fake success.
                    var pairCode = ReadText("code");
                    var pairClientId = ReadText("clientId");
                    var pairSecret = ReadText("secret");
                    var pairName = ReadText("name");
                    if (!_auth.TryPair(pairCode, pairClientId, pairSecret, pairName, out var paired, out var pairError))
                    {
                        await WriteJsonAsync(stream, 400, new { success = false, error = pairError }, origin, token);
                        return;
                    }
                    Volatile.Write(ref _lastExtensionSeenTicksUtc, DateTime.UtcNow.Ticks);
                    await WriteJsonAsync(stream, 200, new
                    {
                        success = true, clientId = paired!.Id, name = paired.Name, version = "0.12.1",
                    }, origin, token, pairingSecret: pairSecret);
                    return;
                }

                if (method == "GET" && path == "/api/rules")
                {
                    var auth = AuthenticateExtension(headers, method, rawTarget, bodyBytes);
                    if (auth is null) { await WriteUnauthorizedAsync(stream, origin, token); return; }
                    Volatile.Write(ref _lastExtensionSeenTicksUtc, DateTime.UtcNow.Ticks);
                    var cfg = _service.Config;
                    var categorySiteDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var rule in cfg.SiteRules)
                    {
                        var domain = RuleEvaluator.NormalizeDomain(rule.Domain);
                        if (domain.Length > 0) categorySiteDomains.Add(domain);
                    }
                    foreach (var pair in cfg.ServiceCategories ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))
                    {
                        if (!pair.Key.StartsWith("site:", StringComparison.OrdinalIgnoreCase)) continue;
                        var domain = RuleEvaluator.NormalizeDomain(pair.Key[5..]);
                        if (domain.Length > 0) categorySiteDomains.Add(domain);
                    }
                    foreach (var target in cfg.NightLock?.ScopeTargets ?? new List<string>())
                    {
                        if (!target.StartsWith("site:", StringComparison.OrdinalIgnoreCase)) continue;
                        var domain = RuleEvaluator.NormalizeDomain(target[5..]);
                        if (domain.Length > 0) categorySiteDomains.Add(domain);
                    }
                    var categorySites = categorySiteDomains
                        .Select(domain => new
                        {
                            domain,
                            categoryName = RuleEvaluator.GetCategoryForService(cfg, "site:" + domain),
                        })
                        .Where(p =>
                            (p.categoryName.Length > 0
                             && RuleEvaluator.GetCategoryLimitMinutes(cfg, p.categoryName) > 0)
                            || RuleEvaluator.IsNightLockRulelessInScope(cfg, "site:" + p.domain))
                        .OrderBy(p => p.domain, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    await WriteJsonAsync(stream, 200, new
                    {
                        name = "anchor", version = "0.12.1", now = _service.Now,
                        ticketsRemaining = _service.TicketsRemaining,
                        unlockWaitSeconds = cfg.UnlockWaitSeconds,
                        unlockDurationMinutes = cfg.UnlockDurationMinutes,
                        idleThresholdSeconds = Math.Clamp(cfg.IdleThresholdSeconds, 10, 3600),
                        aiEnabled = cfg.Ai is not null && cfg.Ai.Enabled,
                        aiModel = cfg.Ai?.Model ?? "",
                        aiMaxRounds = Math.Clamp(cfg.Ai?.MaxRounds ?? 5, 1, 10),
                        nightLock = new
                        {
                            enabled = cfg.NightLock?.Enabled ?? false,
                            start = cfg.NightLock?.Start ?? "00:00",
                            end = cfg.NightLock?.End ?? "07:00",
                        },
                        siteRules = cfg.SiteRules.Select(r => new
                        {
                            domain = RuleEvaluator.NormalizeDomain(r.Domain),
                            displayName = r.DisplayName ?? "",
                            enabled = r.Enabled,
                            dailyLimitMinutes = r.DailyLimitMinutes,
                            blockedWindows = (r.BlockedWindows ?? new List<TimeWindow>()).Select(w => new { start = w.Start, end = w.End }).ToList(),
                        }).ToList(),
                        // Unruled/disabled-rule sites (including grouped site rules) still need heartbeats
                        // when their effective category has a shared limit.
                        categorySites,
                    }, origin, token, auth);
                    return;
                }

                if (method == "POST" && path == "/api/site/heartbeat")
                {
                    var auth = AuthenticateExtension(headers, method, rawTarget, bodyBytes);
                    if (auth is null) { await WriteUnauthorizedAsync(stream, origin, token); return; }
                    Volatile.Write(ref _lastExtensionSeenTicksUtc, DateTime.UtcNow.Ticks);
                    using var doc = TryParseJson(body);
                    if (doc is null) { await WriteJsonAsync(stream, 400, new { error = "invalid json" }, origin, token, auth); return; }
                    if (!doc.RootElement.TryGetProperty("domain", out var dEl) || dEl.ValueKind != JsonValueKind.String)
                    {
                        await WriteJsonAsync(stream, 400, new { error = "domain is required" }, origin, token, auth);
                        return;
                    }
                    var seconds = doc.RootElement.TryGetProperty("seconds", out var sEl) && sEl.TryGetInt32(out var s) ? s : 0;
                    var d = _service.HeartbeatSite(dEl.GetString() ?? "", seconds);
                    await WriteJsonAsync(stream, 200, new
                    {
                        allowed = d.Allowed,
                        code = d.Code switch
                        {
                            DecisionCode.LimitReached => "limit",
                            DecisionCode.CategoryLimitReached => "category",
                            DecisionCode.ScheduleBlocked => "schedule",
                            DecisionCode.NightBlocked => "night",
                            _ => "allowed",
                        },
                        target = d.Target, ruleName = d.RuleName, message = d.Message,
                        usedSeconds = d.UsedSeconds, limitSeconds = d.LimitSeconds, remainingSeconds = d.RemainingSeconds,
                        activeUnlock = d.ActiveUnlock, unlockUntil = d.UnlockUntil,
                        ticketsRemaining = _service.TicketsRemaining,
                    }, origin, token, auth);
                    return;
                }

                if (method == "POST" && path == "/api/unlock/page")
                {
                    // Only a paired extension may mint a page token. The token is bound to one
                    // target and embedded in the unlock URL; /unlock itself never issues tokens.
                    var auth = AuthenticateExtension(headers, method, rawTarget, bodyBytes);
                    if (auth is null) { await WriteUnauthorizedAsync(stream, origin, token); return; }
                    using var pageDoc = TryParseJson(body);
                    if (pageDoc is null || pageDoc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        await WriteJsonAsync(stream, 400, new { success = false, error = "invalid json" }, origin, token, auth);
                        return;
                    }
                    var pageTarget = pageDoc.RootElement.TryGetProperty("target", out var pageTargetEl) && pageTargetEl.ValueKind == JsonValueKind.String
                        ? pageTargetEl.GetString() ?? "" : "";
                    Volatile.Write(ref _lastExtensionSeenTicksUtc, DateTime.UtcNow.Ticks);
                    var pageToken = _auth.CreatePageToken(NormalizePageTarget(pageTarget), auth.ClientId);
                    await WriteJsonAsync(stream, 200, new { success = true, token = pageToken }, origin, token, auth);
                    return;
                }

                if (method == "POST" && path == "/api/unlock/start")
                {
                    using var doc = TryParseJson(body);
                    var target = doc is not null && doc.RootElement.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
                    var (authorized, auth) = AuthorizeUnlock(headers, method, rawTarget, bodyBytes, target);
                    if (!authorized) { await WriteUnauthorizedAsync(stream, origin, token); return; }
                    if (doc is null) { await WriteJsonAsync(stream, 400, new { error = "invalid json" }, origin, token, auth); return; }
                    var r = _service.StartUnlock(target);
                    await WriteJsonAsync(stream, 200, new
                    {
                        success = r.Success, error = r.Error, target = r.Target, eligibleAt = r.EligibleAt,
                        waitSeconds = r.WaitSeconds, ticketsRemaining = r.TicketsRemaining, aiEnabled = r.AiEnabled,
                        maxGrantMinutes = r.MaxGrantMinutes, maxRounds = r.AiMaxRounds,
                        round = r.Round, hasOffer = r.HasOffer, offeredMinutes = r.OfferedMinutes,
                        aiComment = r.AiComment, aiChecked = r.AiChecked,
                    }, origin, token, auth);
                    return;
                }

                // Single endpoint for non-AI unlock. When AI is enabled it behaves as the first negotiation round
                // and never grants time directly; the caller must use /api/unlock/negotiate and /api/unlock/accept.
                if (method == "POST" && path == "/api/unlock")
                {
                    using var doc = TryParseJson(body);
                    var target = doc is not null && doc.RootElement.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
                    var (authorized, auth) = AuthorizeUnlock(headers, method, rawTarget, bodyBytes, target);
                    if (!authorized) { await WriteUnauthorizedAsync(stream, origin, token); return; }
                    if (doc is null) { await WriteJsonAsync(stream, 400, new { error = "invalid json" }, origin, token, auth); return; }
                    var reason = doc.RootElement.TryGetProperty("reason", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() ?? "" : "";
                    var cfg = _service.Config;
                    if (cfg.Ai is not null && cfg.Ai.Enabled)
                    {
                        var negotiated = await _service.NegotiateAsync(target, reason, token);
                        await WriteJsonAsync(stream, 200, NegotiationPayload(negotiated), origin, token, auth);
                    }
                    else
                    {
                        var r = _service.CompleteUnlockWithoutAi(target, reason);
                        await WriteJsonAsync(stream, 200, UnlockPayload(r), origin, token, auth);
                    }
                    return;
                }

                if (method == "POST" && path == "/api/unlock/negotiate")
                {
                    using var doc = TryParseJson(body);
                    var target = doc is not null && doc.RootElement.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
                    var (authorized, auth) = AuthorizeUnlock(headers, method, rawTarget, bodyBytes, target);
                    if (!authorized) { await WriteUnauthorizedAsync(stream, origin, token); return; }
                    if (doc is null) { await WriteJsonAsync(stream, 400, new { error = "invalid json" }, origin, token, auth); return; }
                    var message = doc.RootElement.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
                    var r = await _service.NegotiateAsync(target, message, token);
                    await WriteJsonAsync(stream, 200, NegotiationPayload(r), origin, token, auth);
                    return;
                }

                if (method == "POST" && path == "/api/unlock/accept")
                {
                    using var doc = TryParseJson(body);
                    var target = doc is not null && doc.RootElement.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
                    var (authorized, auth) = AuthorizeUnlock(headers, method, rawTarget, bodyBytes, target);
                    if (!authorized) { await WriteUnauthorizedAsync(stream, origin, token); return; }
                    if (doc is null) { await WriteJsonAsync(stream, 400, new { error = "invalid json" }, origin, token, auth); return; }
                    var r = _service.AcceptNegotiationOffer(target);
                    await WriteJsonAsync(stream, 200, UnlockPayload(r), origin, token, auth);
                    return;
                }

                if (method == "GET" && path == "/unlock")
                {
                    query.TryGetValue("target", out var target);
                    query.TryGetValue("name", out var name);
                    query.TryGetValue("return", out var returnUrl);
                    query.TryGetValue("pt", out var pageToken);
                    var pageHeaders = new List<string>
                    {
                        "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
                        "X-Frame-Options: DENY",
                    };
                    if (string.IsNullOrEmpty(pageToken) || !_auth.ValidatePageToken(pageToken, NormalizePageTarget(target)))
                    {
                        var denied = UnlockPage.RenderDenied("解锁页面只能从已配对的浏览器扩展进入。请重新加载扩展并完成配对，再从被拦截的网站进入；本页不会匿名发放解锁令牌。");
                        await WriteResponseAsync(stream, 403, "text/html; charset=utf-8", denied, null, pageHeaders, token);
                        return;
                    }
                    var html = UnlockPage.Render(target, name, returnUrl, pageToken);
                    await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", html, null, pageHeaders, token);
                    return;
                }

                await WriteJsonAsync(stream, 404, new { error = "not found" }, origin, token);
            }
            catch (OperationCanceledException) { /* client took too long */ }
            catch (IOException) { /* client went away */ }
            catch (Exception ex)
            {
                AppLog.Write("api request failed: " + ex);
            }
        }
    }

    private bool IsOriginAllowed(string? origin)
    {
        if (string.IsNullOrEmpty(origin)) return true; // curl, tests, navigation
        if (origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)) return true;
        return origin.Equals($"http://127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase)
            || origin.Equals($"http://localhost:{Port}", StringComparison.OrdinalIgnoreCase);
    }

    private LocalApiAuthContext? AuthenticateExtension(IReadOnlyDictionary<string, string> headers, string method,
        string pathAndQuery, byte[] bodyBytes)
    {
        return _auth.TryAuthenticate(headers, method, pathAndQuery, bodyBytes, out var context, out _) ? context : null;
    }

    private bool IsPageAuthorized(IReadOnlyDictionary<string, string> headers, string? target)
        => headers.TryGetValue("X-Anchor-Page-Token", out var pageToken) && _auth.ValidatePageToken(pageToken, target);

    public static string NormalizePageTarget(string? target)
    {
        var value = (target ?? "").Trim();
        return value.Length > 200 ? value[..200] : value;
    }

    private (bool Allowed, LocalApiAuthContext? Context) AuthorizeUnlock(IReadOnlyDictionary<string, string> headers,
        string method, string rawTarget, byte[] bodyBytes, string? target)
    {
        var context = AuthenticateExtension(headers, method, rawTarget, bodyBytes);
        if (context is not null) return (true, context);
        // The desktop-served unlock page has its own short-lived page token. It is scoped to the
        // target and never exposes the extension's HMAC secret in a URL.
        return (IsPageAuthorized(headers, target), null);
    }

    private static async Task WriteUnauthorizedAsync(Stream stream, string? origin, CancellationToken token)
    {
        await WriteJsonAsync(stream, 401, new
        {
            error = "本机接口需要浏览器扩展配对。请在锚点「设置 → 本机接口与浏览器配对」生成配对码，再到扩展弹窗输入。",
            code = "pairing_required",
        }, origin, token);
    }

    private static async Task WriteJsonAsync(Stream stream, int status, object payload, string? origin, CancellationToken token,
        LocalApiAuthContext? auth = null, string? pairingSecret = null)
    {
        var json = JsonSerializer.Serialize(payload, JsonOut);
        var bodyBytes = Encoding.UTF8.GetBytes(json);
        List<string>? extra = null;
        if (auth is not null)
        {
            var signature = LocalApiProtocol.SignResponse(auth.Secret, auth.Nonce, status, bodyBytes);
            extra = new List<string> { "X-Anchor-Response-Signature: " + signature };
        }
        else if (!string.IsNullOrEmpty(pairingSecret))
        {
            var signature = LocalApiProtocol.SignPairingResponse(pairingSecret!, status, bodyBytes);
            extra = new List<string> { "X-Anchor-Response-Signature: " + signature };
        }
        await WriteResponseAsync(stream, status, "application/json; charset=utf-8", json, origin, extra, token);
    }

    private static async Task WriteResponseAsync(Stream stream, int status, string contentType, string body, string? origin,
        List<string>? extraHeaders, CancellationToken token)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(ReasonPhrase(status)).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        sb.Append("Connection: close\r\n");
        if (!string.IsNullOrEmpty(origin))
        {
            sb.Append("Access-Control-Allow-Origin: ").Append(origin).Append("\r\n");
            sb.Append("Vary: Origin\r\n");
            // The extension must read the response MAC in its (cross-origin) loopback fetch.
            sb.Append("Access-Control-Expose-Headers: X-Anchor-Response-Signature\r\n");
        }
        if (extraHeaders is not null)
            foreach (var header in extraHeaders) sb.Append(header).Append("\r\n");
        sb.Append("\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, 0, headerBytes.Length, token);
        if (bodyBytes.Length > 0) await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length, token);
        await stream.FlushAsync(token);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden",
        404 => "Not Found", 413 => "Payload Too Large", 500 => "Internal Server Error", _ => "OK",
    };

    private static int FindHeaderEnd(byte[] data, int length)
    {
        for (var i = 0; i + 3 < length; i++)
        {
            if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10) return i;
        }
        return -1;
    }

    private static int ParseContentLength(string headerText)
    {
        foreach (var line in headerText.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            if (line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                return int.TryParse(line[(colon + 1)..].Trim(), out var length) ? length : -1;
            }
        }
        return 0;
    }

    private static JsonDocument? TryParseJson(string body)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> ParseQuery(string raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(raw)) return result;
        foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? pair[..eq] : pair;
            var value = eq >= 0 ? pair[(eq + 1)..] : "";
            try
            {
                key = Uri.UnescapeDataString(key.Replace('+', ' '));
                value = Uri.UnescapeDataString(value.Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                continue;
            }
            result[key] = value;
        }
        return result;
    }

    private static object NegotiationPayload(NegotiationReply r) => new
    {
        success = r.Success, error = r.Error, target = r.Target, aiEnabled = r.AiEnabled,
        round = r.Round, maxRounds = r.MaxRounds, roundLimitReached = r.RoundLimitReached,
        hasOffer = r.HasOffer, offeredMinutes = r.OfferedMinutes, aiComment = r.AiComment,
        aiChecked = r.AiChecked, ticketsRemaining = r.TicketsRemaining,
    };

    private static object UnlockPayload(UnlockCompleteResult r) => new
    {
        success = r.Success, error = r.Error, target = r.Target, unlockUntil = r.UnlockUntil,
        durationMinutes = r.DurationMinutes, ticketsRemaining = r.TicketsRemaining,
        aiChecked = r.AiChecked, aiRejected = r.AiRejected, aiComment = r.AiComment,
        record = r.Record is null ? null : new
        {
            at = r.Record.At, target = r.Record.Target, targetName = r.Record.TargetName,
            reason = r.Record.Reason, durationMinutes = r.Record.DurationMinutes,
            aiChecked = r.Record.AiChecked, aiApproved = r.Record.AiApproved,
            aiComment = r.Record.AiComment, aiModel = r.Record.AiModel,
        },
    };

    public void Dispose()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { /* ignore */ }
        try { _listener?.Stop(); } catch { /* ignore */ }
        Task[] pending;
        lock (_clientTasksSync) pending = _clientTasks.ToArray();
        // Give already-accepted heartbeats a short chance to finish recording before the final usage flush.
        try { Task.WaitAll(pending, 1000); } catch { /* the process is exiting anyway */ }
        _cts?.Dispose();
        _cts = null;
        _listener = null;
    }
}
