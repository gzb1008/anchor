using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anchor;
using Anchor.Core;

var tests = new List<(string Name, Func<Task> Run)>();
void Test(string name, Func<Task> run) => tests.Add((name, run));

const string ExtensionOrigin = "chrome-extension://abcdefghijklmnopabcdefghijklmnop";

static void EnableSite(AnchorService svc, string domain, int limitMinutes)
{
    var d = RuleEvaluator.NormalizeDomain(domain);
    svc.UpdateConfig(c =>
    {
        c.SiteRules.RemoveAll(r => RuleEvaluator.NormalizeDomain(r.Domain) == d);
        c.SiteRules.Add(new SiteRule { Domain = d, DisplayName = "测试站点", Enabled = true, DailyLimitMinutes = limitMinutes });
    });
}

static HttpContent Json(object payload) => new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

static async Task<JsonElement> ReadJson(HttpResponseMessage response)
{
    var text = await response.Content.ReadAsStringAsync();
    using var doc = JsonDocument.Parse(text);
    return doc.RootElement.Clone();
}

static async Task<string> MintPageTokenAsync(ApiFixture fixture, string target, string name = "")
{
    var response = await fixture.Client.PostAsync("/api/unlock/page", Json(new { target, name }));
    Eq(HttpStatusCode.OK, response.StatusCode);
    return (await ReadJson(response)).GetProperty("token").GetString()!;
}

Test("health, rules and CORS preflight", async () =>
{
    using var f = new ApiFixture("cors");
    EnableSite(f.Service, "youtube.com", 1);
    f.Service.UpdateConfig(c => c.IdleThresholdSeconds = 45);

    var health = await f.Client.GetAsync("/api/health");
    Eq(HttpStatusCode.OK, health.StatusCode);
    var h = await ReadJson(health);
    True(h.GetProperty("ok").GetBoolean());
    Eq("anchor", h.GetProperty("name").GetString());
    Eq("0.14.1", h.GetProperty("version").GetString());
    Eq(2, h.GetProperty("ticketsRemaining").GetInt32());

    using var rulesReq = new HttpRequestMessage(HttpMethod.Get, "/api/rules");
    rulesReq.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);
    var rulesRes = await f.Client.SendAsync(rulesReq);
    Eq(HttpStatusCode.OK, rulesRes.StatusCode);
    True(rulesRes.Headers.TryGetValues("Access-Control-Allow-Origin", out var acao));
    Eq(ExtensionOrigin, acao!.Single());
    True(rulesRes.Headers.TryGetValues("Vary", out var vary) && vary!.Single().Contains("Origin"));
    True(rulesRes.Headers.TryGetValues("Access-Control-Expose-Headers", out var expose)
         && expose!.Single().Contains("X-Anchor-Response-Signature"));
    var rules = await ReadJson(rulesRes);
    var enabled = rules.GetProperty("siteRules").EnumerateArray().Where(r => r.GetProperty("enabled").GetBoolean()).ToList();
    Eq(1, enabled.Count);
    Eq("youtube.com", enabled[0].GetProperty("domain").GetString());
    Eq(1, enabled[0].GetProperty("dailyLimitMinutes").GetInt32());
    Eq(0, rules.GetProperty("unlockWaitSeconds").GetInt32());
    Eq(1, rules.GetProperty("unlockDurationMinutes").GetInt32());
    Eq(45, rules.GetProperty("idleThresholdSeconds").GetInt32());
    True(rules.TryGetProperty("categorySites", out _));
    True(f.Server.LastExtensionSeenUtc is not null); // the rules request marks the extension as recently seen

    using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/site/heartbeat");
    preflight.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);
    preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
    preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "content-type");
    var pre = await f.Client.SendAsync(preflight);
    Eq(HttpStatusCode.NoContent, pre.StatusCode);
    Eq(ExtensionOrigin, pre.Headers.GetValues("Access-Control-Allow-Origin").Single());
    True(pre.Headers.GetValues("Access-Control-Allow-Methods").Single().Contains("POST"));
    True(pre.Headers.GetValues("Access-Control-Allow-Headers").Single().ToLowerInvariant().Contains("content-type"));

    using var evilPre = new HttpRequestMessage(HttpMethod.Options, "/api/site/heartbeat");
    evilPre.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
    var evilRes = await f.Client.SendAsync(evilPre);
    Eq(HttpStatusCode.Forbidden, evilRes.StatusCode);
});

Test("local API requires signed pairing requests, rejects replays and signs responses", async () =>
{
    using var f = new ApiFixture("auth-hmac");
    EnableSite(f.Service, "youtube.com", 1);

    // Unsigned callers (a random local script, curl or a web page that somehow passed CORS) are rejected.
    Eq(HttpStatusCode.Unauthorized, (await f.RawClient.GetAsync("/api/rules")).StatusCode);
    Eq(HttpStatusCode.Unauthorized, (await f.RawClient.PostAsync("/api/unlock/start", Json(new { target = "site:youtube.com" }))).StatusCode);
    Eq(HttpStatusCode.Unauthorized, (await f.RawClient.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 5 }))).StatusCode);
    Eq(0, f.Service.Usage.SiteSeconds.TryGetValue("youtube.com", out var beforeSeconds) ? beforeSeconds : 0);

    var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
    var nonce = LocalApiProtocol.RandomToken(16);
    var bodyText = "{\"domain\":\"www.youtube.com\",\"seconds\":5}";
    var bodyBytes = Encoding.UTF8.GetBytes(bodyText);
    var signature = LocalApiProtocol.SignRequest(f.Secret, "POST", "/api/site/heartbeat", timestamp, nonce, bodyBytes);
    HttpRequestMessage Build(string payload, string nonceValue, string timestampValue, string signatureValue)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/site/heartbeat")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload)),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);
        request.Headers.TryAddWithoutValidation("X-Anchor-Client-Id", f.ClientId);
        request.Headers.TryAddWithoutValidation("X-Anchor-Timestamp", timestampValue);
        request.Headers.TryAddWithoutValidation("X-Anchor-Nonce", nonceValue);
        request.Headers.TryAddWithoutValidation("X-Anchor-Signature", signatureValue);
        return request;
    }

    using (var first = Build(bodyText, nonce, timestamp, signature))
    {
        var res = await f.RawClient.SendAsync(first);
        Eq(HttpStatusCode.OK, res.StatusCode);
        var responseBytes = await res.Content.ReadAsByteArrayAsync();
        True(res.Headers.TryGetValues("X-Anchor-Response-Signature", out var responseSignatures));
        Eq(LocalApiProtocol.SignResponse(f.Secret, nonce, 200, responseBytes), responseSignatures!.Single());
    }
    Eq(5, f.Service.Usage.SiteSeconds["youtube.com"]);

    // The same signed request cannot be replayed.
    using (var replay = Build(bodyText, nonce, timestamp, signature))
        Eq(HttpStatusCode.Unauthorized, (await f.RawClient.SendAsync(replay)).StatusCode);
    Eq(5, f.Service.Usage.SiteSeconds["youtube.com"]);

    // Changing the body invalidates the signature even with a fresh nonce/timestamp.
    var nonce2 = LocalApiProtocol.RandomToken(16);
    var timestamp2 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
    var tamperedBody = "{\"domain\":\"www.youtube.com\",\"seconds\":30}";
    var signatureForOriginal = LocalApiProtocol.SignRequest(f.Secret, "POST", "/api/site/heartbeat", timestamp2, nonce2, bodyBytes);
    using (var tampered = Build(tamperedBody, nonce2, timestamp2, signatureForOriginal))
        Eq(HttpStatusCode.Unauthorized, (await f.RawClient.SendAsync(tampered)).StatusCode);
    Eq(5, f.Service.Usage.SiteSeconds["youtube.com"]);

    // A stale timestamp is rejected; a fresh correctly signed GET succeeds and its response verifies.
    var oldTimestamp = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds().ToString();
    var oldNonce = LocalApiProtocol.RandomToken(16);
    using (var oldReq = new HttpRequestMessage(HttpMethod.Get, "/api/rules"))
    {
        oldReq.Headers.TryAddWithoutValidation("X-Anchor-Client-Id", f.ClientId);
        oldReq.Headers.TryAddWithoutValidation("X-Anchor-Timestamp", oldTimestamp);
        oldReq.Headers.TryAddWithoutValidation("X-Anchor-Nonce", oldNonce);
        oldReq.Headers.TryAddWithoutValidation("X-Anchor-Signature",
            LocalApiProtocol.SignRequest(f.Secret, "GET", "/api/rules", oldTimestamp, oldNonce, Array.Empty<byte>()));
        Eq(HttpStatusCode.Unauthorized, (await f.RawClient.SendAsync(oldReq)).StatusCode);
    }
    using (var rulesReq = new HttpRequestMessage(HttpMethod.Get, "/api/rules"))
    {
        var rulesTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var rulesNonce = LocalApiProtocol.RandomToken(16);
        rulesReq.Headers.TryAddWithoutValidation("X-Anchor-Client-Id", f.ClientId);
        rulesReq.Headers.TryAddWithoutValidation("X-Anchor-Timestamp", rulesTimestamp);
        rulesReq.Headers.TryAddWithoutValidation("X-Anchor-Nonce", rulesNonce);
        rulesReq.Headers.TryAddWithoutValidation("X-Anchor-Signature",
            LocalApiProtocol.SignRequest(f.Secret, "GET", "/api/rules", rulesTimestamp, rulesNonce, Array.Empty<byte>()));
        var rulesResponse = await f.RawClient.SendAsync(rulesReq);
        Eq(HttpStatusCode.OK, rulesResponse.StatusCode);
        var bytes = await rulesResponse.Content.ReadAsByteArrayAsync();
        True(rulesResponse.Headers.TryGetValues("X-Anchor-Response-Signature", out var sigs));
        Eq(LocalApiProtocol.SignResponse(f.Secret, rulesNonce, 200, bytes), sigs!.Single());
    }
});

Test("pairing invites are desktop-generated, expire, authenticate once and can be revoked", () =>
{
    var root = Path.Combine(AppContext.BaseDirectory, "pairing-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(root);
    try
    {
        var now = new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
        var auth = new LocalApiAuth(root, () => now);
        True(auth.TryCreatePairingInvite(out var invite, out var inviteError));
        True(invite is not null);
        Eq("", inviteError);
        True(invite!.Invite.StartsWith(LocalApiAuth.PairingInvitePrefix));
        var id = invite.ClientId;
        var secret = invite.Secret;
        Eq(1, auth.ListClients().Count(c => c.Pending));

        Dictionary<string, string> Headers(string nonce, string timestamp, string signature) => new(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Anchor-Client-Id"] = id,
            ["X-Anchor-Timestamp"] = timestamp,
            ["X-Anchor-Nonce"] = nonce,
            ["X-Anchor-Signature"] = signature,
        };
        var timestamp = new DateTimeOffset(now).ToUnixTimeMilliseconds().ToString();
        var nonce = LocalApiProtocol.RandomToken(16);
        var empty = Array.Empty<byte>();
        var signature = LocalApiProtocol.SignRequest(secret, "GET", "/api/rules", timestamp, nonce, empty);
        True(auth.TryAuthenticate(Headers(nonce, timestamp, signature), "GET", "/api/rules", empty, out var context, out _));
        Eq(id, context!.ClientId);
        False(auth.TryAuthenticate(Headers(nonce, timestamp, signature), "GET", "/api/rules", empty, out _, out _));

        // A pairing string that is never imported expires and cannot authenticate afterwards.
        var expiringNow = now;
        var expiring = new LocalApiAuth(root + "-expired", () => expiringNow);
        True(expiring.TryCreatePairingInvite(out var expiredInvite, out _));
        expiringNow = expiringNow.AddSeconds(LocalApiAuth.PairingInviteLifetimeSeconds + 1);
        var expiredTimestamp = new DateTimeOffset(expiringNow).ToUnixTimeMilliseconds().ToString();
        var expiredNonce = LocalApiProtocol.RandomToken(16);
        var expiredSignature = LocalApiProtocol.SignRequest(expiredInvite!.Secret, "GET", "/api/rules",
            expiredTimestamp, expiredNonce, empty);
        False(expiring.TryAuthenticate(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Anchor-Client-Id"] = expiredInvite.ClientId,
            ["X-Anchor-Timestamp"] = expiredTimestamp,
            ["X-Anchor-Nonce"] = expiredNonce,
            ["X-Anchor-Signature"] = expiredSignature,
        }, "GET", "/api/rules", empty, out _, out _));

        var expiringPageToken = auth.CreatePageToken("site:youtube.com", id);
        True(auth.ValidatePageToken(expiringPageToken, "site:youtube.com"));
        now = now.AddSeconds(LocalApiAuth.PageTokenLifetimeSeconds + 1);
        False(auth.ValidatePageToken(expiringPageToken, "site:youtube.com"));

        True(auth.RevokeClient(id));
        var afterRevokeTimestamp = new DateTimeOffset(now).ToUnixTimeMilliseconds().ToString();
        var afterRevokeNonce = LocalApiProtocol.RandomToken(16);
        var afterRevokeSignature = LocalApiProtocol.SignRequest(secret, "GET", "/api/rules",
            afterRevokeTimestamp, afterRevokeNonce, empty);
        False(auth.TryAuthenticate(Headers(afterRevokeNonce, afterRevokeTimestamp, afterRevokeSignature),
            "GET", "/api/rules", empty, out _, out _));
    }
    finally
    {
        try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        try { Directory.Delete(root + "-expired", recursive: true); } catch { /* best effort */ }
    }
    return Task.CompletedTask;
});

Test("HMAC protocol matches the fixed cross-language test vector", () =>
{
    var body = Encoding.UTF8.GetBytes("{\"domain\":\"youtube.com\",\"seconds\":5}");
    var signature = LocalApiProtocol.SignRequest("test-secret", "POST", "/api/site/heartbeat",
        "1700000000000", "nonce-123", body);
    Eq("OgXwjd4yPlz628cUXoiFoCqXXPIZS5fufR1PUhTBBvQ", signature);
    return Task.CompletedTask;
});

Test("pairing database recovers from last-good and never overwrites unreadable files", async () =>
{
    var root = Path.Combine(AppContext.BaseDirectory, "pairing-file-" + Guid.NewGuid().ToString("N")[..8]);
    var brokenRoot = root + "-broken";
    Directory.CreateDirectory(root);
    Directory.CreateDirectory(brokenRoot);
    try
    {
        var now = new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
        var auth = new LocalApiAuth(root, () => now);
        True(auth.TryCreatePairingInvite(out var invite, out _));
        var id = invite!.ClientId;
        var secret = invite.Secret;
        var pairingFile = Path.Combine(root, "pairing.json");
        var backupFile = Path.Combine(root, "pairing.last-good.json");
        True(File.Exists(pairingFile));
        True(File.Exists(backupFile));
        File.WriteAllText(pairingFile, "{ broken");
        var recovered = new LocalApiAuth(root, () => now);
        Eq(1, recovered.ListClients().Count);
        True(recovered.LastWarning!.Contains("恢复"));
        True(File.ReadAllText(pairingFile).Contains("\"Clients\""));
        var timestamp = new DateTimeOffset(now).ToUnixTimeMilliseconds().ToString();
        var nonce = LocalApiProtocol.RandomToken(16);
        var signature = LocalApiProtocol.SignRequest(secret, "GET", "/api/rules", timestamp, nonce, Array.Empty<byte>());
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Anchor-Client-Id"] = id,
            ["X-Anchor-Timestamp"] = timestamp,
            ["X-Anchor-Nonce"] = nonce,
            ["X-Anchor-Signature"] = signature,
        };
        True(recovered.TryAuthenticate(headers, "GET", "/api/rules", Array.Empty<byte>(), out _, out _));

        // With no usable backup, a transient/corrupt read must block writes instead of replacing the file.
        var brokenFile = Path.Combine(brokenRoot, "pairing.json");
        File.WriteAllText(brokenFile, "{ broken");
        var blocked = new LocalApiAuth(brokenRoot, () => now);
        True(!string.IsNullOrEmpty(blocked.LastWarning));
        True(!blocked.TryCreatePairingInvite(out _, out var error));
        True(error.Contains("暂时不可用"));
        Eq("{ broken", File.ReadAllText(brokenFile));
        Eq(0, blocked.ListClients().Count);
    }
    finally
    {
        try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        try { Directory.Delete(brokenRoot, recursive: true); } catch { /* best effort */ }
    }
    await Task.CompletedTask;
});

Test("a pairing string binds to the first browser install id and rejects copies", async () =>
{
    var root = Path.Combine(AppContext.BaseDirectory, "pairing-bind-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(root);
    try
    {
        var now = new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
        var auth = new LocalApiAuth(root, () => now);
        True(auth.TryCreatePairingInvite(out var invite, out _));
        var empty = Array.Empty<byte>();
        var timestamp = new DateTimeOffset(now).ToUnixTimeMilliseconds().ToString();
        Dictionary<string, string> Headers(string nonce, string signature, string installId) => new(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Anchor-Client-Id"] = invite!.ClientId,
            ["X-Anchor-Timestamp"] = timestamp,
            ["X-Anchor-Nonce"] = nonce,
            ["X-Anchor-Signature"] = signature,
            ["X-Anchor-Install-Id"] = installId,
        };
        string Sign(string nonce) => LocalApiProtocol.SignRequest(invite!.Secret, "GET", "/api/rules", timestamp, nonce, empty);

        var nonce1 = LocalApiProtocol.RandomToken(16);
        True(auth.TryAuthenticate(Headers(nonce1, Sign(nonce1), "install-aaaa"), "GET", "/api/rules", empty, out _, out _));
        var nonce2 = LocalApiProtocol.RandomToken(16);
        False(auth.TryAuthenticate(Headers(nonce2, Sign(nonce2), "install-bbbb"), "GET", "/api/rules", empty, out _, out _));
        var nonce3 = LocalApiProtocol.RandomToken(16);
        True(auth.TryAuthenticate(Headers(nonce3, Sign(nonce3), "install-aaaa"), "GET", "/api/rules", empty, out _, out _));
    }
    finally
    {
        try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
    }
    await Task.CompletedTask;
});

Test("an unreadable pairing record is preserved by later saves and can still be revoked", async () =>
{
    var root = Path.Combine(AppContext.BaseDirectory, "pairing-bad-secret-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(root);
    try
    {
        var now = new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
        var auth = new LocalApiAuth(root, () => now);
        True(auth.TryCreatePairingInvite(out _, out _));
        var pairingFile = Path.Combine(root, "pairing.json");
        var node = JsonNode.Parse(File.ReadAllText(pairingFile))!;
        node["Clients"]!.AsArray().Add(new JsonObject
        {
            ["Id"] = "broken-client-01",
            ["Name"] = "无法解密的旧浏览器",
            ["SecretProtected"] = "not-a-dpapi-secret",
            ["CreatedUtc"] = now,
            ["LastSeenUtc"] = now,
        });
        File.WriteAllText(pairingFile, node.ToJsonString());

        var loaded = new LocalApiAuth(root, () => now);
        Eq(2, loaded.ListClients().Count);
        True(loaded.LastWarning is not null && loaded.LastWarning.Contains("无法"));
        True(loaded.ListClients().Single(c => c.Id == "broken-client-01").Unreadable);
        // Saving another change must not erase the record that could not be decrypted.
        True(loaded.TryCreatePairingInvite(out _, out _));
        True(File.ReadAllText(pairingFile).Contains("broken-client-01"));
        True(loaded.RevokeClient("broken-client-01"));
        False(File.ReadAllText(pairingFile).Contains("broken-client-01"));
    }
    finally
    {
        try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
    }
    await Task.CompletedTask;
});

Test("unlock page token authorizes only its target and never uses the extension secret", async () =>
{
    using var f = new ApiFixture("page-token");
    EnableSite(f.Service, "youtube.com", 1);
    // The page is not an anonymous token dispenser: without a token it is denied, and the token
    // endpoint itself requires a signed paired-extension request.
    var anonymousPage = await f.RawClient.GetAsync("/unlock?target=" + Uri.EscapeDataString("site:youtube.com") + "&name=YouTube");
    Eq(HttpStatusCode.Forbidden, anonymousPage.StatusCode);
    False((await anonymousPage.Content.ReadAsStringAsync()).Contains("var PAGE_TOKEN ="));
    Eq(HttpStatusCode.Unauthorized, (await f.RawClient.PostAsync("/api/unlock/page", Json(new { target = "site:youtube.com" }))).StatusCode);

    var mintedToken = await MintPageTokenAsync(f, "site:youtube.com");
    var html = await f.RawClient.GetStringAsync("/unlock?target=" + Uri.EscapeDataString("site:youtube.com") + "&pt=" + mintedToken + "&name=YouTube");
    var match = Regex.Match(html, "var PAGE_TOKEN = \"([A-Za-z0-9_-]+)\";");
    True(match.Success);
    var pageToken = match.Groups[1].Value;
    Eq(mintedToken, pageToken);
    var request = new HttpRequestMessage(HttpMethod.Post, "/api/unlock/start")
    {
        Content = Json(new { target = "site:youtube.com" }),
    };
    request.Headers.TryAddWithoutValidation("X-Anchor-Page-Token", pageToken);
    var start = await f.RawClient.SendAsync(request);
    Eq(HttpStatusCode.OK, start.StatusCode);
    True((await ReadJson(start)).GetProperty("success").GetBoolean());

    var wrong = new HttpRequestMessage(HttpMethod.Post, "/api/unlock/start")
    {
        Content = Json(new { target = "site:example.org" }),
    };
    wrong.Headers.TryAddWithoutValidation("X-Anchor-Page-Token", pageToken);
    Eq(HttpStatusCode.Unauthorized, (await f.RawClient.SendAsync(wrong)).StatusCode);

    // Very long targets are truncated consistently for the token, the page JS and later POSTs.
    var longTarget = "site:" + new string('a', 240);
    var longToken = await MintPageTokenAsync(f, longTarget);
    var longPage = await f.RawClient.GetAsync("/unlock?target=" + Uri.EscapeDataString(longTarget) + "&name=x&pt=" + longToken);
    Eq(HttpStatusCode.OK, longPage.StatusCode);

    // A client that has been revoked in the desktop settings can no longer call the API.
    True(f.Server.RevokePairingClient(f.ClientId));
    Eq(HttpStatusCode.Unauthorized, (await f.Client.GetAsync("/api/rules")).StatusCode);
    var revokedPage = new HttpRequestMessage(HttpMethod.Post, "/api/unlock/start")
    {
        Content = Json(new { target = "site:youtube.com" }),
    };
    revokedPage.Headers.TryAddWithoutValidation("X-Anchor-Page-Token", pageToken);
    Eq(HttpStatusCode.Unauthorized, (await f.RawClient.SendAsync(revokedPage)).StatusCode);
});

Test("rules expose category-limited grouped and unruled sites to the extension", async () =>
{
    using var f = new ApiFixture("rules-category-sites");
    f.Service.UpdateConfig(c =>
    {
        c.UsageCategories = new List<string> { "娱乐" };
        c.CategoryLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["娱乐"] = 10 };
        c.SiteRules.Clear();
        c.SiteRules.Add(new SiteRule
        {
            Domain = "youtube.com", DisplayName = "YouTube", Enabled = false, DailyLimitMinutes = 1,
            ServiceGroup = "vid",
        });
        c.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["group:vid"] = "娱乐",
            ["site:example.org"] = "娱乐",
        };
    });
    using var req = new HttpRequestMessage(HttpMethod.Get, "/api/rules");
    req.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);
    var rules = await ReadJson(await f.Client.SendAsync(req));
    var categorySites = rules.GetProperty("categorySites").EnumerateArray()
        .Select(x => new { Domain = x.GetProperty("domain").GetString(), Category = x.GetProperty("categoryName").GetString() })
        .ToList();
    True(categorySites.Any(x => x.Domain == "youtube.com" && x.Category == "娱乐"));
    True(categorySites.Any(x => x.Domain == "example.org" && x.Category == "娱乐"));

    using var heartbeat = new HttpRequestMessage(HttpMethod.Post, "/api/site/heartbeat")
    {
        Content = Json(new { domain = "www.youtube.com", seconds = 5 }),
    };
    heartbeat.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);
    var hb = await ReadJson(await f.Client.SendAsync(heartbeat));
    True(hb.GetProperty("allowed").GetBoolean());
    Eq(5, f.Service.Usage.SiteSeconds["youtube.com"]);
});

Test("rules expose night-scoped unruled sites and a ruleless night block can be unlocked", async () =>
{
    using var f = new ApiFixture("night-unruled-http");
    f.Clock.Now = new DateTime(2026, 12, 26, 2, 0, 0);
    f.Service.UpdateConfig(c =>
    {
        c.NightLock.Enabled = true;
        c.NightLock.Start = "00:00";
        c.NightLock.End = "07:00";
        c.NightLock.ScopeAll = false;
        c.NightLock.ScopeCategories = new List<string> { "游戏" };
        c.NightLock.ScopeTargets = new List<string> { "site:night.example" };
        c.CategoryLimits.Clear();
        c.SiteRules.Clear();
        c.SiteRules.Add(new SiteRule
        {
            Domain = "youtube.com", DisplayName = "YouTube", Enabled = false, DailyLimitMinutes = 1, ServiceGroup = "vid",
        });
        c.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["group:vid"] = "游戏",
            ["site:example.org"] = "游戏",
            ["site:read.example"] = "学习",
        };
    });
    using var req = new HttpRequestMessage(HttpMethod.Get, "/api/rules");
    req.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);
    var rules = await ReadJson(await f.Client.SendAsync(req));
    var categorySites = rules.GetProperty("categorySites").EnumerateArray()
        .Select(x => x.GetProperty("domain").GetString())
        .ToList();
    True(categorySites.Contains("youtube.com"));
    True(categorySites.Contains("example.org"));
    True(categorySites.Contains("night.example"));
    False(categorySites.Contains("read.example"));

    // A site reported by the extension because it is in the night list is blocked even without a rule.
    var hb = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "night.example", seconds = 0 })));
    False(hb.GetProperty("allowed").GetBoolean());
    Eq("night", hb.GetProperty("code").GetString());
    Eq("site:night.example", hb.GetProperty("target").GetString());
    var start = await ReadJson(await f.Client.PostAsync("/api/unlock/start", Json(new { target = "site:night.example" })));
    True(start.GetProperty("success").GetBoolean());
    var unlocked = await ReadJson(await f.Client.PostAsync("/api/unlock", Json(new
    {
        target = "site:night.example", reason = "夜里临时查一条紧急资料，一分钟够。",
    })));
    True(unlocked.GetProperty("success").GetBoolean());
    var allowed = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "night.example", seconds = 0 })));
    True(allowed.GetProperty("allowed").GetBoolean());
    Eq(1, allowed.GetProperty("ticketsRemaining").GetInt32());
});

Test("site heartbeat blocks at the limit and foreign origins are rejected", async () =>
{
    using var f = new ApiFixture("heartbeat");
    EnableSite(f.Service, "youtube.com", 1);

    JsonElement last = default;
    for (var i = 0; i < 12; i++)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/site/heartbeat")
        {
            Content = Json(new { domain = i % 2 == 0 ? "www.youtube.com" : "m.youtube.com", seconds = 5 }),
        };
        req.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);
        var res = await f.Client.SendAsync(req);
        Eq(HttpStatusCode.OK, res.StatusCode);
        Eq(ExtensionOrigin, res.Headers.GetValues("Access-Control-Allow-Origin").Single());
        last = await ReadJson(res);
        if (i < 11)
        {
            True(last.GetProperty("allowed").GetBoolean());
            Eq("allowed", last.GetProperty("code").GetString());
        }
    }
    False(last.GetProperty("allowed").GetBoolean());
    Eq("limit", last.GetProperty("code").GetString());
    Eq("site:youtube.com", last.GetProperty("target").GetString());
    Eq("测试站点", last.GetProperty("ruleName").GetString());
    Eq(60, last.GetProperty("usedSeconds").GetInt32());
    Eq(60, last.GetProperty("limitSeconds").GetInt32());
    Eq(0, last.GetProperty("remainingSeconds").GetInt32());
    True(last.GetProperty("message").GetString()!.Contains("额度"));
    False(last.GetProperty("activeUnlock").GetBoolean());
    Eq(60, f.Service.Usage.SiteSeconds["youtube.com"]);
    Eq(1, f.Service.Usage.BlocksToday);

    // A random website must not be able to call the API and consume/changes tickets.
    using var evil = new HttpRequestMessage(HttpMethod.Post, "/api/site/heartbeat") { Content = Json(new { domain = "youtube.com", seconds = 10 }) };
    evil.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
    var evilRes = await f.Client.SendAsync(evil);
    Eq(HttpStatusCode.Forbidden, evilRes.StatusCode);
    Eq(60, f.Service.Usage.SiteSeconds["youtube.com"]);
    False(evilRes.Headers.Contains("Access-Control-Allow-Origin"));

    // CORS must not block other extensions or the app's own unlock page (loopback origin).
    using var pageOrigin = new HttpRequestMessage(HttpMethod.Post, "/api/site/heartbeat") { Content = Json(new { domain = "youtube.com", seconds = 0 }) };
    pageOrigin.Headers.TryAddWithoutValidation("Origin", $"http://127.0.0.1:{f.Port}");
    var pageRes = await f.Client.SendAsync(pageOrigin);
    Eq(HttpStatusCode.OK, pageRes.StatusCode);
    Eq($"http://127.0.0.1:{f.Port}", pageRes.Headers.GetValues("Access-Control-Allow-Origin").Single());
});

Test("HTTP unlock flow: wait, reason, grant expiry and ticket exhaustion", async () =>
{
    using var f = new ApiFixture("unlock");
    EnableSite(f.Service, "youtube.com", 1);
    for (var i = 0; i < 12; i++)
    {
        var hb = await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 5 }));
        True((await ReadJson(hb)).GetProperty("allowed").GetBoolean() == (i < 11));
    }

    var startRes = await f.Client.PostAsync("/api/unlock/start", Json(new { target = "site:www.youtube.com" }));
    var start = await ReadJson(startRes);
    True(start.GetProperty("success").GetBoolean());
    Eq("site:youtube.com", start.GetProperty("target").GetString());
    Eq(0, start.GetProperty("waitSeconds").GetInt32());
    Eq(2, start.GetProperty("ticketsRemaining").GetInt32());
    Eq(f.Clock.Now, DateTime.Parse(start.GetProperty("eligibleAt").GetString()!));

    var blank = await ReadJson(await f.Client.PostAsync("/api/unlock", Json(new { target = "site:youtube.com", reason = "   " })));
    False(blank.GetProperty("success").GetBoolean());
    True(blank.GetProperty("error").GetString()!.Contains("理由"));
    Eq(2, f.Service.TicketsRemaining);

    var ok = await ReadJson(await f.Client.PostAsync("/api/unlock", Json(new { target = "site:youtube.com", reason = "查教程" })));
    True(ok.GetProperty("success").GetBoolean());
    Eq(1, ok.GetProperty("ticketsRemaining").GetInt32());
    Eq(1, ok.GetProperty("durationMinutes").GetInt32());
    Eq(f.Clock.Now.AddMinutes(1), DateTime.Parse(ok.GetProperty("unlockUntil").GetString()!));
    Eq("查教程", ok.GetProperty("record").GetProperty("reason").GetString());
    Eq("测试站点", ok.GetProperty("record").GetProperty("targetName").GetString());

    var during = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 5 })));
    True(during.GetProperty("allowed").GetBoolean());
    True(during.GetProperty("activeUnlock").GetBoolean());
    Eq(65, during.GetProperty("usedSeconds").GetInt32());

    f.Clock.Now = f.Clock.Now.AddSeconds(61);
    var expired = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 5 })));
    False(expired.GetProperty("allowed").GetBoolean());
    Eq("limit", expired.GetProperty("code").GetString());
    False(expired.GetProperty("activeUnlock").GetBoolean());

    True((await ReadJson(await f.Client.PostAsync("/api/unlock/start", Json(new { target = "site:youtube.com" })))).GetProperty("success").GetBoolean());
    var second = await ReadJson(await f.Client.PostAsync("/api/unlock", Json(new { target = "site:youtube.com", reason = "再看一章" })));
    True(second.GetProperty("success").GetBoolean());
    Eq(0, second.GetProperty("ticketsRemaining").GetInt32());

    f.Clock.Now = f.Clock.Now.AddSeconds(61);
    await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 5 }));
    var thirdStart = await ReadJson(await f.Client.PostAsync("/api/unlock/start", Json(new { target = "site:youtube.com" })));
    False(thirdStart.GetProperty("success").GetBoolean());
    True(thirdStart.GetProperty("error").GetString()!.Contains("用完"));
    Eq(0, thirdStart.GetProperty("ticketsRemaining").GetInt32());
    var health = await ReadJson(await f.Client.GetAsync("/api/health"));
    Eq(0, health.GetProperty("ticketsRemaining").GetInt32());
    Eq(2, f.Service.Usage.Unlocks.Count);
    Eq(2, f.Service.Usage.BlocksToday);
});

Test("loopback unlock page escapes query input and rejects unsafe return URLs", async () =>
{
    using var f = new ApiFixture("html");
    EnableSite(f.Service, "youtube.com", 1);
    var maliciousName = "抖音<script>alert('x')</script>&\"";
    var pageToken = await MintPageTokenAsync(f, "site:youtube.com", maliciousName);
    var url = "/unlock?target=" + Uri.EscapeDataString("site:youtube.com")
              + "&name=" + Uri.EscapeDataString(maliciousName)
              + "&return=" + Uri.EscapeDataString("https://www.youtube.com/watch?v=1")
              + "&pt=" + pageToken;
    var res = await f.Client.GetAsync(url);
    Eq(HttpStatusCode.OK, res.StatusCode);
    Eq("text/html", res.Content.Headers.ContentType!.MediaType);
    Eq("utf-8", res.Content.Headers.ContentType!.CharSet);
    var html = await res.Content.ReadAsStringAsync();
    True(html.Contains("抖音&lt;script&gt;"));
    False(html.Contains("<script>alert('x')</script>"));
    False(html.Contains(maliciousName));
    True(html.Contains("var TARGET = \"site:youtube.com\";"));
    True(html.Contains("var RETURN_URL = \"https://www.youtube.com/watch?v=1\";"));
    True(html.Contains("var RULE_NAME = "));
    True(html.Contains("/api/unlock/start"));
    True(html.Contains("/api/unlock"));
    // Only the page's own script tag should exist.
    Eq(1, CountOccurrences(html, "<script"));
    Eq(1, CountOccurrences(html, "</script>"));

    var badReturn = "/unlock?target=site:youtube.com&name=x&pt=" + pageToken + "&return=" + Uri.EscapeDataString("javascript:alert(1)");
    var badHtml = await f.Client.GetStringAsync(badReturn);
    True(badHtml.Contains("var RETURN_URL = \"\";"));
    False(badHtml.Contains("javascript:alert"));

    var maliciousTargetValue = "site:youtube.com\"</script><script>alert(1)</script>";
    var maliciousToken = await MintPageTokenAsync(f, maliciousTargetValue);
    var maliciousTarget = "/unlock?target=" + Uri.EscapeDataString(maliciousTargetValue) + "&name=x&pt=" + maliciousToken;
    var targetHtml = await f.Client.GetStringAsync(maliciousTarget);
    False(targetHtml.Contains("</script><script>alert(1)"));
    Eq(1, CountOccurrences(targetHtml, "</script>"));
});

Test("malformed requests and unknown routes fail cleanly", async () =>
{
    using var f = new ApiFixture("errors");
    using var badJson = new StringContent("{oops", Encoding.UTF8, "application/json");
    var bad = await f.Client.PostAsync("/api/site/heartbeat", badJson);
    Eq(HttpStatusCode.BadRequest, bad.StatusCode);
    True((await ReadJson(bad)).GetProperty("error").GetString()!.Contains("json"));

    var missing = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { seconds = 5 })));
    Eq("domain is required", missing.GetProperty("error").GetString());

    var missingRes = await f.Client.PostAsync("/api/site/heartbeat", Json(new { seconds = 5 }));
    Eq(HttpStatusCode.BadRequest, missingRes.StatusCode);

    var notFound = await f.Client.GetAsync("/nope");
    Eq(HttpStatusCode.NotFound, notFound.StatusCode);
    Eq("not found", (await ReadJson(notFound)).GetProperty("error").GetString());

    var unknownUnlock = await ReadJson(await f.Client.PostAsync("/api/unlock/start", Json(new { target = "site:not-configured.example" })));
    False(unknownUnlock.GetProperty("success").GetBoolean());
    True(unknownUnlock.GetProperty("error").GetString()!.Contains("找不到"));

    var postHealth = await f.Client.PostAsync("/api/health", Json(new { }));
    Eq(HttpStatusCode.NotFound, postHealth.StatusCode);
});

static void EnableHttpAi(AnchorService svc, bool allowWhenUnavailable = false)
{
    svc.UpdateConfig(c =>
    {
        c.UnlockWaitSeconds = 0;
        c.Ai.Enabled = true;
        c.Ai.Endpoint = "https://ai.example.test/v1/chat/completions";
        c.Ai.Model = "endpoint-model";
        c.Ai.ApiKey = "sk-http-test";
        c.Ai.TimeoutSeconds = 5;
        c.Ai.AllowWhenUnavailable = allowWhenUnavailable;
        c.UnlockDurationMinutes = 30;
    });
}

Test("HTTP multi-round AI negotiation: reject, counter-offer, accept; ticket only on accept", async () =>
{
    var judge = new ScriptedJudge();
    judge.Respond(new AiVerdict { Available = true, Approved = false, Minutes = 0, Comment = "“再玩一会”不够具体。", Model = "fake-model" });
    using var f = new ApiFixture("ai-http", judge);
    EnableHttpAi(f.Service);
    EnableSite(f.Service, "youtube.com", 1);
    for (var i = 0; i < 12; i++)
        await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "www.youtube.com", seconds = 5 }));
    False(f.Service.GetSiteDecision("youtube.com").Allowed);

    var start = await ReadJson(await f.Client.PostAsync("/api/unlock/start", Json(new { target = "site:youtube.com" })));
    True(start.GetProperty("success").GetBoolean());
    True(start.GetProperty("aiEnabled").GetBoolean());
    Eq(30, start.GetProperty("maxGrantMinutes").GetInt32());
    Eq(5, start.GetProperty("maxRounds").GetInt32());

    // Round 1: refusal is a valid negotiation reply: no ticket, no grant, no unlock.
    var refused = await ReadJson(await f.Client.PostAsync("/api/unlock/negotiate", Json(new { target = "site:youtube.com", message = "想再玩一会游戏，5 分钟" })));
    True(refused.GetProperty("success").GetBoolean());
    False(refused.GetProperty("hasOffer").GetBoolean());
    Eq(0, refused.GetProperty("offeredMinutes").GetInt32());
    Eq(1, refused.GetProperty("round").GetInt32());
    Eq(5, refused.GetProperty("maxRounds").GetInt32());
    False(refused.GetProperty("roundLimitReached").GetBoolean());
    Eq("“再玩一会”不够具体。", refused.GetProperty("aiComment").GetString());
    True(refused.GetProperty("aiChecked").GetBoolean());
    Eq(2, refused.GetProperty("ticketsRemaining").GetInt32());
    Eq(1, judge.Calls.Count);
    Eq("endpoint-model", judge.Calls[0].Settings.Model);
    Eq("sk-http-test", judge.Calls[0].Settings.ApiKey);
    Eq("网站", judge.Calls[0].TargetKind);
    Eq(2, f.Service.TicketsRemaining);
    Eq(0, f.Service.Usage.Unlocks.Count);
    False(f.Service.GetSiteDecision("youtube.com").Allowed);

    // Round 2: the user gives specifics and asks for 10 minutes; the AI counters with 6.
    judge.Respond(new AiVerdict { Available = true, Approved = true, Minutes = 6, Comment = "最多先给 6 分钟：说清要查什么。", Model = "fake-model" });
    var offer1 = await ReadJson(await f.Client.PostAsync("/api/unlock/negotiate", Json(new { target = "site:youtube.com", message = "要查明天要交的报告里的资料，先给 10 分钟行不行？" })));
    True(offer1.GetProperty("success").GetBoolean());
    True(offer1.GetProperty("hasOffer").GetBoolean());
    Eq(6, offer1.GetProperty("offeredMinutes").GetInt32());
    Eq(2, offer1.GetProperty("round").GetInt32());
    Eq("最多先给 6 分钟：说清要查什么。", offer1.GetProperty("aiComment").GetString());
    Eq(2, offer1.GetProperty("ticketsRemaining").GetInt32());
    Eq(2, judge.Calls.Count);
    var history = judge.Calls[1].History;
    Eq(3, history.Count);
    Eq("user", history[0].Role);
    Eq("assistant", history[1].Role);
    Eq("user", history[2].Role);
    True(history[1].Content.Contains("不够具体"));
    Eq("要查明天要交的报告里的资料，先给 10 分钟行不行？", history[2].Content);
    Eq(2, f.Service.TicketsRemaining);
    Eq(0, f.Service.Usage.Unlocks.Count);
    False(f.Service.GetSiteDecision("youtube.com").Allowed);

    // Reopening the unlock page returns the retained round/offer so the UI can still show/accept it.
    var reopened = await ReadJson(await f.Client.PostAsync("/api/unlock/start", Json(new { target = "site:youtube.com" })));
    True(reopened.GetProperty("success").GetBoolean());
    Eq(2, reopened.GetProperty("round").GetInt32());
    True(reopened.GetProperty("hasOffer").GetBoolean());
    Eq(6, reopened.GetProperty("offeredMinutes").GetInt32());
    Eq("最多先给 6 分钟：说清要查什么。", reopened.GetProperty("aiComment").GetString());
    True(reopened.GetProperty("aiChecked").GetBoolean());

    // Round 3: user accepts 9 minutes as a counter to the AI's 6; still only an offer until accepted.
    judge.Respond(new AiVerdict { Available = true, Approved = true, Minutes = 9, Comment = "查报告资料，给 9 分钟。", Model = "fake-model" });
    var offer2 = await ReadJson(await f.Client.PostAsync("/api/unlock/negotiate", Json(new { target = "site:youtube.com", message = "那我先 9 分钟，把要引用的两段资料复制出来就停。" })));
    True(offer2.GetProperty("success").GetBoolean());
    True(offer2.GetProperty("hasOffer").GetBoolean());
    Eq(9, offer2.GetProperty("offeredMinutes").GetInt32());
    Eq(3, offer2.GetProperty("round").GetInt32());
    Eq(2, offer2.GetProperty("ticketsRemaining").GetInt32());
    Eq(3, judge.Calls.Count);
    Eq(2, f.Service.TicketsRemaining);
    Eq(0, f.Service.Usage.Unlocks.Count);
    False(f.Service.GetSiteDecision("youtube.com").Allowed);

    // Accepting the offer finally consumes one ticket and grants the AI's final 9 minutes.
    var approved = await ReadJson(await f.Client.PostAsync("/api/unlock/accept", Json(new { target = "site:youtube.com" })));
    True(approved.GetProperty("success").GetBoolean());
    True(approved.GetProperty("aiChecked").GetBoolean());
    False(approved.GetProperty("aiRejected").GetBoolean());
    Eq("查报告资料，给 9 分钟。", approved.GetProperty("aiComment").GetString());
    Eq(1, approved.GetProperty("ticketsRemaining").GetInt32());
    Eq(9, approved.GetProperty("durationMinutes").GetInt32());
    Eq(f.Clock.Now.AddMinutes(9), DateTime.Parse(approved.GetProperty("unlockUntil").GetString()!));
    var record = approved.GetProperty("record");
    True(record.GetProperty("aiChecked").GetBoolean());
    True(record.GetProperty("aiApproved").GetBoolean());
    Eq("查报告资料，给 9 分钟。", record.GetProperty("aiComment").GetString());
    Eq("fake-model", record.GetProperty("aiModel").GetString());
    Eq(9, record.GetProperty("durationMinutes").GetInt32());
    Eq("那我先 9 分钟，把要引用的两段资料复制出来就停。", record.GetProperty("reason").GetString());
    Eq(3, judge.Calls.Count);
    Eq(1, f.Service.TicketsRemaining);
    True(f.Service.GetSiteDecision("youtube.com").Allowed);
    Eq(f.Clock.Now.AddMinutes(9), f.Service.GetSiteDecision("youtube.com").UnlockUntil!.Value);
    var health = await ReadJson(await f.Client.GetAsync("/api/health"));
    Eq(1, health.GetProperty("ticketsRemaining").GetInt32());

    // There is no offer left to accept twice.
    var again = await ReadJson(await f.Client.PostAsync("/api/unlock/accept", Json(new { target = "site:youtube.com" })));
    False(again.GetProperty("success").GetBoolean());
    True(again.GetProperty("error").GetString()!.Contains("没有可接受"));
    Eq(3, judge.Calls.Count);
});

Test("HTTP negotiation rejects requests missing a reason or duration before calling AI", async () =>
{
    var judge = new ScriptedJudge();
    judge.Respond(new AiVerdict { Available = true, Approved = true, Minutes = 5, Comment = "可以给 5 分钟。", Model = "fake-model" });
    using var f = new ApiFixture("ai-http-invalid", judge);
    EnableHttpAi(f.Service);
    EnableSite(f.Service, "youtube.com", 1);
    for (var i = 0; i < 12; i++)
        await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 5 }));
    await f.Client.PostAsync("/api/unlock/start", Json(new { target = "site:youtube.com" }));

    // Missing duration: rejected locally, AI never called, round counter untouched.
    var noDuration = await ReadJson(await f.Client.PostAsync("/api/unlock/negotiate", Json(new { target = "site:youtube.com", message = "要查报告资料" })));
    False(noDuration.GetProperty("success").GetBoolean());
    True(noDuration.GetProperty("error").GetString()!.Contains("时间"));
    Eq(0, noDuration.GetProperty("round").GetInt32());
    False(noDuration.GetProperty("hasOffer").GetBoolean());
    Eq(0, judge.Calls.Count);

    // Missing reason: a bare duration is not a request either.
    var noReason = await ReadJson(await f.Client.PostAsync("/api/unlock/negotiate", Json(new { target = "site:youtube.com", message = "给我 10 分钟" })));
    False(noReason.GetProperty("success").GetBoolean());
    True(noReason.GetProperty("error").GetString()!.Contains("理由"));
    Eq(0, noReason.GetProperty("round").GetInt32());
    Eq(0, judge.Calls.Count);
    Eq(2, f.Service.TicketsRemaining);
    False(f.Service.GetSiteDecision("youtube.com").Allowed);

    // Complete request: reaches the AI and creates the first offer without spending a ticket.
    var valid = await ReadJson(await f.Client.PostAsync("/api/unlock/negotiate", Json(new { target = "site:youtube.com", message = "要查一条课程资料，需要 5 分钟。" })));
    True(valid.GetProperty("success").GetBoolean());
    True(valid.GetProperty("hasOffer").GetBoolean());
    Eq(5, valid.GetProperty("offeredMinutes").GetInt32());
    Eq(1, valid.GetProperty("round").GetInt32());
    Eq(1, judge.Calls.Count);

    // Follow-up that only states a new duration is fine: an earlier user message already gave the reason.
    judge.Respond(new AiVerdict { Available = true, Approved = true, Minutes = 3, Comment = "最多 3 分钟。", Model = "fake-model" });
    var followUp = await ReadJson(await f.Client.PostAsync("/api/unlock/negotiate", Json(new { target = "site:youtube.com", message = "那 3 分钟行吗？" })));
    True(followUp.GetProperty("success").GetBoolean());
    True(followUp.GetProperty("hasOffer").GetBoolean());
    Eq(3, followUp.GetProperty("offeredMinutes").GetInt32());
    Eq(2, followUp.GetProperty("round").GetInt32());
    Eq(2, judge.Calls.Count);

    // Another invalid message keeps the existing offer, round and tickets unchanged and never reaches the AI.
    var invalidAgain = await ReadJson(await f.Client.PostAsync("/api/unlock/negotiate", Json(new { target = "site:youtube.com", message = "就再让我用一下" })));
    False(invalidAgain.GetProperty("success").GetBoolean());
    True(invalidAgain.GetProperty("error").GetString()!.Contains("时间"));
    Eq(2, invalidAgain.GetProperty("round").GetInt32());
    True(invalidAgain.GetProperty("hasOffer").GetBoolean());
    Eq(3, invalidAgain.GetProperty("offeredMinutes").GetInt32());
    Eq(2, judge.Calls.Count);
    Eq(2, f.Service.TicketsRemaining);

    var accepted = await ReadJson(await f.Client.PostAsync("/api/unlock/accept", Json(new { target = "site:youtube.com" })));
    True(accepted.GetProperty("success").GetBoolean());
    Eq(3, accepted.GetProperty("durationMinutes").GetInt32());
    Eq(1, accepted.GetProperty("ticketsRemaining").GetInt32());
    Eq(2, judge.Calls.Count);
});

Test("HTTP AI negotiation unavailable: fail-closed, opt-in fallback offers fixed minutes and unlocks only after accept", async () =>
{
    var judge = new ScriptedJudge();
    judge.Respond(new AiVerdict { Available = false, Error = "mock ai down" });
    using var f = new ApiFixture("ai-http-down", judge);
    EnableHttpAi(f.Service);
    EnableSite(f.Service, "youtube.com", 1);
    for (var i = 0; i < 12; i++)
        await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 5 }));
    await f.Client.PostAsync("/api/unlock/start", Json(new { target = "site:youtube.com" }));

    var failed = await ReadJson(await f.Client.PostAsync("/api/unlock/negotiate", Json(new { target = "site:youtube.com", message = "要查报告资料，大概 10 分钟。" })));
    False(failed.GetProperty("success").GetBoolean());
    True(failed.GetProperty("error").GetString()!.Contains("AI 审核暂时不可用"));
    True(failed.GetProperty("error").GetString()!.Contains("未扣券"));
    Eq(0, failed.GetProperty("round").GetInt32());
    False(failed.GetProperty("hasOffer").GetBoolean());
    Eq(2, failed.GetProperty("ticketsRemaining").GetInt32());
    Eq(2, f.Service.TicketsRemaining);
    Eq(0, f.Service.Usage.Unlocks.Count);
    False(f.Service.GetSiteDecision("youtube.com").Allowed);
    Eq(1, judge.Calls.Count);

    f.Service.UpdateConfig(c => c.Ai.AllowWhenUnavailable = true);
    var fallback = await ReadJson(await f.Client.PostAsync("/api/unlock/negotiate", Json(new { target = "site:youtube.com", message = "要查报告资料，大概 10 分钟。" })));
    True(fallback.GetProperty("success").GetBoolean());
    True(fallback.GetProperty("hasOffer").GetBoolean());
    Eq(10, fallback.GetProperty("offeredMinutes").GetInt32());
    False(fallback.GetProperty("aiChecked").GetBoolean());
    True(fallback.GetProperty("aiComment").GetString()!.Contains("备用设置放行"));
    True(fallback.GetProperty("aiComment").GetString()!.Contains("mock ai down"));
    Eq(2, fallback.GetProperty("ticketsRemaining").GetInt32());
    Eq(2, judge.Calls.Count);
    Eq(2, f.Service.TicketsRemaining);
    Eq(0, f.Service.Usage.Unlocks.Count);
    False(f.Service.GetSiteDecision("youtube.com").Allowed);

    // The fallback is an offer too: the user still has to accept and pay a ticket.
    var accepted = await ReadJson(await f.Client.PostAsync("/api/unlock/accept", Json(new { target = "site:youtube.com" })));
    True(accepted.GetProperty("success").GetBoolean());
    False(accepted.GetProperty("aiChecked").GetBoolean());
    Eq(10, accepted.GetProperty("durationMinutes").GetInt32());
    True(accepted.GetProperty("aiComment").GetString()!.Contains("备用设置放行"));
    Eq(1, accepted.GetProperty("ticketsRemaining").GetInt32());
    Eq(2, judge.Calls.Count);
    Eq(1, f.Service.TicketsRemaining);
    True(f.Service.GetSiteDecision("youtube.com").Allowed);
    var record = accepted.GetProperty("record");
    False(record.GetProperty("aiChecked").GetBoolean());
    Eq(10, record.GetProperty("durationMinutes").GetInt32());

    // /api/rules exposes the AI state for debugging tools and the extension popup.
    var rules = await ReadJson(await f.Client.GetAsync("/api/rules"));
    True(rules.GetProperty("aiEnabled").GetBoolean());
    Eq("endpoint-model", rules.GetProperty("aiModel").GetString());
});

Test("HTTP heartbeat reports night lock, an active grant bypasses it past midnight, and expiry re-blocks", async () =>
{
    using var f = new ApiFixture("night-http");
    EnableSite(f.Service, "youtube.com", 0); // unlimited daily quota: only the global night lock can block it
    f.Clock.Now = new DateTime(2026, 12, 27, 0, 30, 0);

    var rulesRes = await ReadJson(await f.Client.GetAsync("/api/rules"));
    True(rulesRes.GetProperty("nightLock").GetProperty("enabled").GetBoolean());
    Eq("00:00", rulesRes.GetProperty("nightLock").GetProperty("start").GetString());
    Eq("07:00", rulesRes.GetProperty("nightLock").GetProperty("end").GetString());
    Eq(5, rulesRes.GetProperty("aiMaxRounds").GetInt32());
    False(rulesRes.GetProperty("aiEnabled").GetBoolean());

    var blocked = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "www.youtube.com", seconds = 0 })));
    False(blocked.GetProperty("allowed").GetBoolean());
    Eq("night", blocked.GetProperty("code").GetString());
    False(blocked.GetProperty("activeUnlock").GetBoolean());
    Eq("site:youtube.com", blocked.GetProperty("target").GetString());
    True(blocked.GetProperty("message").GetString()!.Contains("统一夜间禁用"));
    True(blocked.GetProperty("message").GetString()!.Contains("00:00–07:00"));

    // With AI off, the ordinary ticket flow may still unlock during the night; it bypasses the night lock until its own expiry.
    var start = await ReadJson(await f.Client.PostAsync("/api/unlock/start", Json(new { target = "site:youtube.com" })));
    True(start.GetProperty("success").GetBoolean());
    var unlocked = await ReadJson(await f.Client.PostAsync("/api/unlock", Json(new { target = "site:youtube.com", reason = "零点后看一小段课程，一分钟够用。" })));
    True(unlocked.GetProperty("success").GetBoolean());
    Eq(1, unlocked.GetProperty("durationMinutes").GetInt32());
    Eq(1, unlocked.GetProperty("ticketsRemaining").GetInt32());
    var grantedUntil = f.Clock.Now.AddMinutes(1);

    var during = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 0 })));
    True(during.GetProperty("allowed").GetBoolean());
    Eq("allowed", during.GetProperty("code").GetString());
    True(during.GetProperty("activeUnlock").GetBoolean());
    Eq(grantedUntil, DateTime.Parse(during.GetProperty("unlockUntil").GetString()!));

    f.Clock.Now = grantedUntil;
    var expired = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 0 })));
    False(expired.GetProperty("allowed").GetBoolean());
    Eq("night", expired.GetProperty("code").GetString());
    False(expired.GetProperty("activeUnlock").GetBoolean());
    True(expired.GetProperty("message").GetString()!.Contains("统一夜间禁用"));

    f.Service.UpdateConfig(c => c.NightLock.Enabled = false);
    var afterDisable = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 0 })));
    True(afterDisable.GetProperty("allowed").GetBoolean());
    Eq("allowed", afterDisable.GetProperty("code").GetString());
    var rulesAfter = await ReadJson(await f.Client.GetAsync("/api/rules"));
    False(rulesAfter.GetProperty("nightLock").GetProperty("enabled").GetBoolean());
});

Test("HTTP category total limit blocks all assigned sites and a per-service unlock releases only one", async () =>
{
    using var f = new ApiFixture("category-http");
    EnableSite(f.Service, "youtube.com", 0);
    EnableSite(f.Service, "bilibili.com", 0);
    f.Service.UpdateConfig(c =>
    {
        c.ServiceCategories["site:youtube.com"] = "娱乐";
        c.ServiceCategories["site:bilibili.com"] = "娱乐";
        c.CategoryLimits["娱乐"] = 1; // 60 seconds shared by both sites
    });

    var first = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 30 })));
    True(first.GetProperty("allowed").GetBoolean());
    var second = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 30 })));
    False(second.GetProperty("allowed").GetBoolean());
    Eq("category", second.GetProperty("code").GetString());
    Eq("site:youtube.com", second.GetProperty("target").GetString());
    Eq("娱乐", second.GetProperty("ruleName").GetString());
    Eq(60, second.GetProperty("usedSeconds").GetInt32());
    Eq(60, second.GetProperty("limitSeconds").GetInt32());
    True(second.GetProperty("message").GetString()!.Contains("分类"));

    // Another site in the same category is blocked by the shared total, even with zero own limit.
    var otherBlocked = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "bilibili.com", seconds = 0 })));
    False(otherBlocked.GetProperty("allowed").GetBoolean());
    Eq("category", otherBlocked.GetProperty("code").GetString());
    Eq("site:bilibili.com", otherBlocked.GetProperty("target").GetString());

    // Unlocking bilibili only lifts bilibili; youtube stays blocked by the same category total.
    var start = await ReadJson(await f.Client.PostAsync("/api/unlock/start", Json(new { target = "site:bilibili.com" })));
    True(start.GetProperty("success").GetBoolean());
    var unlocked = await ReadJson(await f.Client.PostAsync("/api/unlock", Json(new { target = "site:bilibili.com", reason = "看完教程结尾" })));
    True(unlocked.GetProperty("success").GetBoolean());
    var biliDuring = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "bilibili.com", seconds = 0 })));
    True(biliDuring.GetProperty("allowed").GetBoolean());
    True(biliDuring.GetProperty("activeUnlock").GetBoolean());
    var youtubeDuring = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "youtube.com", seconds = 0 })));
    False(youtubeDuring.GetProperty("allowed").GetBoolean());
    Eq("category", youtubeDuring.GetProperty("code").GetString());
    var health = await ReadJson(await f.Client.GetAsync("/api/health"));
    Eq(1, health.GetProperty("ticketsRemaining").GetInt32());

    // Usage keeps accumulating while unlocked; once the grant expires the category blocks again.
    var biliWhileGranted = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "bilibili.com", seconds = 10 })));
    True(biliWhileGranted.GetProperty("allowed").GetBoolean());
    f.Clock.Now = f.Clock.Now.AddMinutes(1);
    var biliExpired = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "bilibili.com", seconds = 0 })));
    False(biliExpired.GetProperty("allowed").GetBoolean());
    Eq("category", biliExpired.GetProperty("code").GetString());
    Eq(70, biliExpired.GetProperty("usedSeconds").GetInt32());
});

Test("unmanaged site heartbeat records usage and is never blocked without a rule", async () =>
{
    using var f = new ApiFixture("unmanaged-site");

    // No enabled site rule for example.org: the opt-in extension still gets usage counted.
    using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/site/heartbeat") { Content = Json(new { domain = "www.example.org", seconds = 5 }) })
    {
        req.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);
        var res = await f.Client.SendAsync(req);
        Eq(HttpStatusCode.OK, res.StatusCode);
        Eq(ExtensionOrigin, res.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var body = await ReadJson(res);
        True(body.GetProperty("allowed").GetBoolean());
        Eq("allowed", body.GetProperty("code").GetString());
    }
    Eq(5, f.Service.Usage.SiteSeconds["example.org"]);
    Eq(0, f.Service.Usage.BlocksToday);
    var detail = RuleEvaluator.BuildServiceUsage(f.Service.Config, f.Service.Usage).Single(r => r.ServiceId == "site:example.org");
    Eq(5, detail.UsedSeconds);
    False(detail.HasSiteRule);
    False(detail.HasAppRule);

    // A disabled rule is treated as unmanaged too: tracking only, no rule/night blocking up to 6 minutes.
    f.Service.UpdateConfig(c =>
    {
        c.SiteRules.RemoveAll(r => RuleEvaluator.NormalizeDomain(r.Domain) == "off.example");
        c.SiteRules.Add(new SiteRule { Domain = "off.example", DisplayName = "停用", Enabled = false, DailyLimitMinutes = 1 });
    });
    for (var i = 0; i < 12; i++)
    {
        var body = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "off.example", seconds = 30 })));
        True(body.GetProperty("allowed").GetBoolean());
        Eq("allowed", body.GetProperty("code").GetString());
    }
    Eq(360, f.Service.Usage.SiteSeconds["off.example"]);
    Eq(0, f.Service.Usage.BlocksToday);

    // Existing category rules still apply to an opted-in unmanaged site: a shared limit is not bypassed.
    f.Service.UpdateConfig(c =>
    {
        c.ServiceCategories["site:study.example"] = "学习";
        c.CategoryLimits["学习"] = 1; // 60 seconds
    });
    JsonElement lastCategory = default;
    for (var i = 0; i < 12; i++)
    {
        lastCategory = await ReadJson(await f.Client.PostAsync("/api/site/heartbeat", Json(new { domain = "study.example", seconds = 5 })));
    }
    False(lastCategory.GetProperty("allowed").GetBoolean());
    Eq("category", lastCategory.GetProperty("code").GetString());
    Eq("site:study.example", lastCategory.GetProperty("target").GetString());
    Eq(60, f.Service.Usage.SiteSeconds["study.example"]);
});

// ---------- runner ----------
var failed = 0;
var passed = 0;
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        passed++;
        Console.WriteLine($"  PASS  {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"  FAIL  {name}");
        Console.WriteLine($"        {ex.GetType().Name}: {ex.Message}");
    }
}
Console.WriteLine();
Console.WriteLine($"  {passed} passed, {failed} failed, {tests.Count} total");
return failed == 0 ? 0 : 1;

static int CountOccurrences(string haystack, string needle)
{
    var count = 0;
    var index = 0;
    while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
    {
        count++;
        index += needle.Length;
    }
    return count;
}

static void Eq<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"expected <{expected}> but got <{actual}>");
}

static void True(bool condition)
{
    if (!condition) throw new Exception("expected true but got false");
}

static void False(bool condition) => True(!condition);

sealed class Clock
{
    public Clock(DateTime now) => Now = now;
    public DateTime Now { get; set; }
}

sealed class ApiFixture : IDisposable
{
    private readonly string _root;
    public Clock Clock { get; }
    public AnchorService Service { get; }
    public LocalApiServer Server { get; }
    public HttpClient RawClient { get; }
    public HttpClient Client { get; }
    public string ClientId { get; }
    public string Secret { get; }
    public int Port { get; }

    public ApiFixture(string name, IAiJudge? judge = null)
    {
        _root = Path.Combine(AppContext.BaseDirectory, "it-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        Clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
        Service = new AnchorService(new AnchorStore(new AnchorPaths(_root)), () => Clock.Now, judge);
        Service.UpdateConfig(c =>
        {
            c.UnlockWaitSeconds = 0;
            c.UnlockDurationMinutes = 1;
            c.UnlockTicketsPerDay = 2;
        });
        Port = FreePort();
        Server = new LocalApiServer(Service, Port);
        Server.Start();
        if (!Server.IsRunning) throw new Exception("test server failed to start: " + Server.LastError);
        var baseAddress = new Uri($"http://127.0.0.1:{Port}");
        RawClient = new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(10) };
        if (!Server.TryCreatePairingInvite(out var invite, out var inviteError) || invite is null)
            throw new Exception("test client pairing failed: " + inviteError);
        ClientId = invite.ClientId;
        Secret = invite.Secret;
        Client = new HttpClient(new SignedApiHandler(ClientId, Secret))
        {
            BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(10),
        };
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public void Dispose()
    {
        Client.Dispose();
        RawClient.Dispose();
        Server.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }
}

sealed class SignedApiHandler : DelegatingHandler
{
    private readonly string _clientId;
    private readonly string _secret;

    public SignedApiHandler(string clientId, string secret) : base(new HttpClientHandler())
    {
        _clientId = clientId;
        _secret = secret;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var pathAndQuery = request.RequestUri?.PathAndQuery ?? "/";
        var isPublic = pathAndQuery.StartsWith("/api/health", StringComparison.Ordinal)
                       || pathAndQuery.StartsWith("/unlock", StringComparison.Ordinal)
                       || request.Method == HttpMethod.Options;
        if (!isPublic)
        {
            var bodyBytes = request.Content is null
                ? Array.Empty<byte>()
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (request.Content is not null)
            {
                var replacement = new ByteArrayContent(bodyBytes);
                foreach (var header in request.Content.Headers)
                    replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
                request.Content = replacement;
            }
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            var nonce = LocalApiProtocol.RandomToken(16);
            var signature = LocalApiProtocol.SignRequest(_secret, request.Method.Method, pathAndQuery, timestamp, nonce, bodyBytes);
            request.Headers.Remove("X-Anchor-Client-Id");
            request.Headers.Remove("X-Anchor-Timestamp");
            request.Headers.Remove("X-Anchor-Nonce");
            request.Headers.Remove("X-Anchor-Signature");
            request.Headers.TryAddWithoutValidation("X-Anchor-Client-Id", _clientId);
            request.Headers.TryAddWithoutValidation("X-Anchor-Timestamp", timestamp);
            request.Headers.TryAddWithoutValidation("X-Anchor-Nonce", nonce);
            request.Headers.TryAddWithoutValidation("X-Anchor-Signature", signature);
        }
        return await base.SendAsync(request, cancellationToken);
    }
}

sealed class ScriptedJudge : IAiJudge
{
    public Func<AiJudgeRequest, AiVerdict> Handler { get; set; } =
        _ => new AiVerdict { Available = true, Approved = true, Minutes = 5, Comment = "可以。", Model = "fake-model" };

    public List<AiJudgeRequest> Calls { get; } = new();

    public void Respond(AiVerdict verdict) => Handler = _ => verdict;

    public Task<AiVerdict> JudgeAsync(AiJudgeRequest request, CancellationToken cancellationToken = default)
    {
        Calls.Add(request);
        return Task.FromResult(Handler(request));
    }
}
