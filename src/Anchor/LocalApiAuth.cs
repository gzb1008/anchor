using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anchor.Core;

namespace Anchor;

public sealed class LocalApiAuthContext
{
    public string ClientId { get; init; } = "";
    public string Secret { get; init; } = "";
    public string Nonce { get; init; } = "";
}

public sealed class PairingInviteInfo
{
    /// <summary>The complete desktop-generated pairing string to paste into the extension popup.</summary>
    public string Invite { get; init; } = "";
    public string ClientId { get; init; } = "";
    /// <summary>Present for tests and diagnostics; the desktop UI only displays Invite.</summary>
    public string Secret { get; init; } = "";
    public DateTime ExpiresUtc { get; init; }
}

public sealed class PairingClientInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public DateTime CreatedUtc { get; init; }
    public DateTime LastSeenUtc { get; init; }
    public DateTime PendingUntilUtc { get; init; }
    public bool Pending => LastSeenUtc == default && PendingUntilUtc != default;
    public bool Unreadable { get; init; }

    public bool IsPendingExpired(DateTime nowUtc) => LastSeenUtc == default && PendingUntilUtc <= nowUtc;

    public string Display
    {
        get
        {
            if (Unreadable)
                return $"{Name} · 密钥无法在当前用户下解密（原记录已保留，可撤销后重新配对）";
            if (LastSeenUtc == default)
                return $"{Name} · 等待导入配对串（有效至 {PendingUntilUtc.ToLocalTime():HH:mm}）";
            var seen = "最近连接 " + LastSeenUtc.ToLocalTime().ToString("MM-dd HH:mm");
            return $"{Name} · 配对于 {CreatedUtc.ToLocalTime():MM-dd HH:mm} · {seen}";
        }
    }
}

/// <summary>
/// Pairing-invite enrollment and HMAC request/replay checks for the loopback API. The desktop
/// generates the per-profile client id and secret and shows them as a one-time pairing string;
/// the extension only imports that string locally. The secret is never uploaded over HTTP, so a
/// port squatter cannot learn it during pairing. Each request is signed with HMAC-SHA256, and
/// responses are signed too. The secret is stored in pairing.json only as DPAPI ciphertext.
/// </summary>
public sealed class LocalApiAuth
{
    public const int PairingInviteLifetimeSeconds = 120;
    public const string PairingInvitePrefix = "ANCHORPAIR1.";
    public const int ClockSkewSeconds = 120;
    public const int NonceLifetimeSeconds = 300;
    public const int PageTokenLifetimeSeconds = 30 * 60;

    private const string PairingFileName = "pairing.json";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _file;
    private readonly string _backupFile;
    private readonly Func<DateTime> _utcNow;
    private readonly object _sync = new();
    private readonly List<ClientRecord> _clients = new();
    private readonly Dictionary<string, DateTime> _usedNonces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PageTokenState> _pageTokens = new(StringComparer.Ordinal);
    private DateTime _lastSavedUtc;
    private bool _writeBlocked;

    /// <summary>Set when pairing.json could not be read/written or a secret could not be decrypted.</summary>
    public string? LastWarning { get; private set; }

    public LocalApiAuth(string rootDir, Func<DateTime>? utcNow = null)
    {
        Directory.CreateDirectory(rootDir);
        _file = Path.Combine(rootDir, PairingFileName);
        _backupFile = Path.Combine(rootDir, "pairing.last-good.json");
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        Load();
    }

    public bool TryCreatePairingInvite(out PairingInviteInfo? invite, out string error)
    {
        invite = null;
        error = "";
        lock (_sync)
        {
            if (_writeBlocked)
            {
                error = "配对文件暂时不可用；为保护原文件，本次运行不会覆盖它，请重启锚点后重试。";
                return false;
            }
            var now = _utcNow().ToUniversalTime();
            string id;
            do { id = "client-" + LocalApiProtocol.RandomToken(16); }
            while (_clients.Any(c => string.Equals(c.Id, id, StringComparison.Ordinal)));
            var secret = LocalApiProtocol.RandomToken(32);
            var record = new ClientRecord
            {
                Id = id,
                Name = "浏览器扩展",
                Secret = secret,
                SecretProtected = DpapiSecretProtector.Protect(secret),
                CreatedUtc = now,
                LastSeenUtc = default,
                PendingUntilUtc = now.AddSeconds(PairingInviteLifetimeSeconds),
            };
            _clients.Add(record);
            if (!SaveLocked())
            {
                _clients.Remove(record);
                error = "配对信息保存失败，请确认数据目录可写后重试。";
                return false;
            }
            invite = new PairingInviteInfo
            {
                Invite = PairingInvitePrefix + id + "." + secret,
                ClientId = id,
                Secret = secret,
                ExpiresUtc = record.PendingUntilUtc,
            };
            return true;
        }
    }

    public IReadOnlyList<PairingClientInfo> ListClients()
    {
        lock (_sync)
        {
            return _clients
                .Where(c => !(c.LastSeenUtc == default && c.PendingUntilUtc <= _utcNow().ToUniversalTime()))
                .OrderBy(c => c.CreatedUtc)
                .Select(c => new PairingClientInfo
                {
                    Id = c.Id, Name = c.Name, CreatedUtc = c.CreatedUtc, LastSeenUtc = c.LastSeenUtc,
                    PendingUntilUtc = c.PendingUntilUtc, Unreadable = c.Unreadable,
                })
                .ToList();
        }
    }

    public bool RevokeClient(string clientId)
    {
        lock (_sync)
        {
            var removedRecords = _clients.Where(c => string.Equals(c.Id, clientId, StringComparison.Ordinal)).ToList();
            if (removedRecords.Count == 0) return false;
            _clients.RemoveAll(c => string.Equals(c.Id, clientId, StringComparison.Ordinal));
            if (!SaveLocked())
            {
                _clients.AddRange(removedRecords);
                return false;
            }
            foreach (var key in _usedNonces.Keys.Where(k => k.StartsWith(clientId + ":", StringComparison.Ordinal)).ToList())
                _usedNonces.Remove(key);
            foreach (var key in _pageTokens.Where(p => string.Equals(p.Value.ClientId, clientId, StringComparison.Ordinal)).Select(p => p.Key).ToList())
                _pageTokens.Remove(key);
            return true;
        }
    }

    /// <summary>Checks the request's headers and signature. The body must be the exact request bytes.</summary>
    public bool TryAuthenticate(IReadOnlyDictionary<string, string> headers, string method, string pathAndQuery,
        byte[] body, out LocalApiAuthContext? context, out string error)
    {
        context = null;
        error = "";
        headers.TryGetValue("X-Anchor-Client-Id", out var clientId);
        headers.TryGetValue("X-Anchor-Timestamp", out var timestamp);
        headers.TryGetValue("X-Anchor-Nonce", out var nonce);
        headers.TryGetValue("X-Anchor-Signature", out var signature);
        headers.TryGetValue("X-Anchor-Install-Id", out var installIdHeader);
        var installId = (installIdHeader ?? "").Trim();
        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(signature))
        {
            error = "pairing_required";
            return false;
        }
        if (!long.TryParse(timestamp, out var timestampMs))
        {
            error = "pairing_required";
            return false;
        }
        var now = _utcNow().ToUniversalTime();
        DateTime requestTime;
        try { requestTime = DateTimeOffset.FromUnixTimeMilliseconds(timestampMs).UtcDateTime; }
        catch (ArgumentOutOfRangeException) { error = "pairing_required"; return false; }
        if (Math.Abs((now - requestTime).TotalSeconds) > ClockSkewSeconds)
        {
            error = "pairing_required";
            return false;
        }
        if (!IsValidId(clientId) || !IsValidToken(nonce) || !IsValidToken(signature, 32, 64))
        {
            error = "pairing_required";
            return false;
        }
        if (installId.Length > 0 && !IsValidToken(installId, 8, 64))
        {
            error = "pairing_required";
            return false;
        }

        lock (_sync)
        {
            var client = _clients.FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.Ordinal));
            if (client is null || client.Unreadable || client.Secret.Length == 0)
            {
                error = "pairing_required";
                return false;
            }
            var firstSeen = client.LastSeenUtc == default;
            if (firstSeen && client.PendingUntilUtc <= now)
            {
                error = "pairing_required";
                return false;
            }
            var nonceKey = clientId + ":" + nonce;
            if (_usedNonces.TryGetValue(nonceKey, out var expires) && expires > now)
            {
                error = "pairing_required";
                return false;
            }
            var expected = LocalApiProtocol.SignRequest(client.Secret, method, pathAndQuery, timestamp, nonce, body);
            if (!LocalApiProtocol.FixedTimeEquals(expected, signature))
            {
                error = "pairing_required";
                return false;
            }
            if (client.InstallId.Length > 0
                && !string.Equals(client.InstallId, installId, StringComparison.Ordinal))
            {
                // A pairing string is bound to the first browser profile that authenticates with
                // it. Copying the same string into another browser profile is rejected; generate
                // a separate invite for the new browser.
                error = "pairing_required";
                return false;
            }
            var boundInstallId = false;
            if (client.InstallId.Length == 0 && installId.Length > 0)
            {
                client.InstallId = installId;
                boundInstallId = true;
            }
            _usedNonces[nonceKey] = now.AddSeconds(NonceLifetimeSeconds);
            if (_usedNonces.Count > 4096)
            {
                foreach (var stale in _usedNonces.Where(p => p.Value <= now).Select(p => p.Key).ToList())
                    _usedNonces.Remove(stale);
            }
            client.LastSeenUtc = now;
            if (firstSeen) client.PendingUntilUtc = default;
            if (firstSeen || boundInstallId || (now - _lastSavedUtc).TotalSeconds >= 30) SaveLocked();
            context = new LocalApiAuthContext { ClientId = client.Id, Secret = client.Secret, Nonce = nonce };
            return true;
        }
    }

    public string CreatePageToken(string? target, string? clientId = null)
    {
        lock (_sync)
        {
            var now = _utcNow().ToUniversalTime();
            if (_pageTokens.Count > 64)
            {
                foreach (var stale in _pageTokens.Where(p => p.Value.ExpiresUtc <= now).Select(p => p.Key).ToList())
                    _pageTokens.Remove(stale);
            }
            var token = LocalApiProtocol.RandomToken(32);
            _pageTokens[token] = new PageTokenState
            {
                Target = (target ?? "").Trim(),
                ClientId = (clientId ?? "").Trim(),
                ExpiresUtc = now.AddSeconds(PageTokenLifetimeSeconds),
            };
            return token;
        }
    }

    public bool ValidatePageToken(string? token, string? target)
    {
        if (string.IsNullOrEmpty(token)) return false;
        lock (_sync)
        {
            if (!_pageTokens.TryGetValue(token, out var state)) return false;
            var now = _utcNow().ToUniversalTime();
            if (state.ExpiresUtc <= now)
            {
                _pageTokens.Remove(token);
                return false;
            }
            if (state.ClientId.Length > 0
                && !_clients.Any(c => string.Equals(c.Id, state.ClientId, StringComparison.Ordinal)))
            {
                _pageTokens.Remove(token);
                return false;
            }
            return string.Equals(state.Target, (target ?? "").Trim(), StringComparison.Ordinal);
        }
    }

    private static bool IsValidId(string? value)
        => !string.IsNullOrEmpty(value) && value.Length is >= 8 and <= 64 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool IsValidSecret(string? value) => IsValidToken(value, 32, 128);

    private static bool IsValidToken(string? value, int min = 8, int max = 128)
        => !string.IsNullOrEmpty(value) && value.Length >= min && value.Length <= max
           && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '=');

    private static string SanitizeName(string? name)
    {
        var cleaned = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = "浏览器扩展";
        if (cleaned.Length > 80) cleaned = cleaned[..80];
        return cleaned;
    }

    private void Load()
    {
        LastWarning = null;
        _writeBlocked = false;
        if (File.Exists(_file))
        {
            if (TryReadClients(_file, out var clients, out var readWarning))
            {
                _clients.AddRange(clients);
                if (!string.IsNullOrEmpty(readWarning))
                {
                    LastWarning = readWarning;
                    return; // keep the original file untouched when some secrets could not be decrypted
                }
                // Refresh the last-good copy from a fully readable main file.
                _ = SaveLocked();
                return;
            }
            if (File.Exists(_backupFile) && TryReadClients(_backupFile, out var recovered, out var backupWarning))
            {
                _clients.AddRange(recovered);
                var recoveryWarning = "主配对文件无法读取，已从最近可用副本恢复。";
                LastWarning = recoveryWarning + backupWarning;
                if (string.IsNullOrEmpty(backupWarning))
                {
                    _ = SaveLocked();
                    LastWarning = LastWarning is null ? recoveryWarning : recoveryWarning + LastWarning;
                }
                return;
            }
            LastWarning = "浏览器配对文件无法读取；为保护原文件，本次运行不会覆盖 pairing.json，请重启锚点后重试。";
            _writeBlocked = true;
            return;
        }
        if (File.Exists(_backupFile))
        {
            if (TryReadClients(_backupFile, out var recovered, out var backupWarning))
            {
                _clients.AddRange(recovered);
                var recoveryWarning = "主配对文件不存在，已从最近可用副本恢复。";
                LastWarning = recoveryWarning + backupWarning;
                if (string.IsNullOrEmpty(backupWarning))
                {
                    _ = SaveLocked();
                    LastWarning = LastWarning is null ? recoveryWarning : recoveryWarning + LastWarning;
                }
                return;
            }
            LastWarning = "浏览器配对文件无法读取；为保护备份，本次运行不会覆盖 pairing.json，请重启锚点后重试。";
            _writeBlocked = true;
        }
    }

    private bool TryReadClients(string path, out List<ClientRecord> clients, out string warning)
    {
        clients = new List<ClientRecord>();
        warning = "";
        try
        {
            var raw = ReadAllTextWithRetry(path);
            var doc = JsonSerializer.Deserialize<PairingFile>(raw, JsonOptions);
            if (doc?.Clients is null) return true;
            foreach (var record in doc.Clients)
            {
                if (record is null || !IsValidId(record.Id) || string.IsNullOrEmpty(record.SecretProtected)) continue;
                try
                {
                    var secret = DpapiSecretProtector.Unprotect(record.SecretProtected);
                    if (!IsValidSecret(secret))
                    {
                        warning = "部分已配对浏览器的密钥无法在当前 Windows 用户下解密；请撤销后重新配对。";
                        clients.Add(new ClientRecord
                        {
                            Id = record.Id, Name = SanitizeName(record.Name), Secret = "",
                            SecretProtected = record.SecretProtected, Unreadable = true,
                            InstallId = record.InstallId ?? "",
                            CreatedUtc = record.CreatedUtc.ToUniversalTime(),
                            LastSeenUtc = record.LastSeenUtc.ToUniversalTime(),
                            PendingUntilUtc = record.PendingUntilUtc.ToUniversalTime(),
                        });
                        continue;
                    }
                    clients.Add(new ClientRecord
                    {
                        Id = record.Id, Name = SanitizeName(record.Name), Secret = secret,
                        SecretProtected = record.SecretProtected,
                        InstallId = record.InstallId ?? "",
                        CreatedUtc = record.CreatedUtc.ToUniversalTime(),
                        LastSeenUtc = record.LastSeenUtc.ToUniversalTime(),
                        PendingUntilUtc = record.PendingUntilUtc.ToUniversalTime(),
                    });
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException or PlatformNotSupportedException)
                {
                    warning = "部分已配对浏览器的密钥无法在当前 Windows 用户下解密；请撤销后重新配对。";
                    // Keep the unreadable record so a later save can never erase it. It is skipped
                    // by authentication and can still be explicitly revoked by the user.
                    clients.Add(new ClientRecord
                    {
                        Id = record.Id, Name = SanitizeName(record.Name), Secret = "",
                        SecretProtected = record.SecretProtected, Unreadable = true,
                        InstallId = record.InstallId ?? "",
                        CreatedUtc = record.CreatedUtc.ToUniversalTime(),
                        LastSeenUtc = record.LastSeenUtc.ToUniversalTime(),
                        PendingUntilUtc = record.PendingUntilUtc.ToUniversalTime(),
                    });
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static string ReadAllTextWithRetry(string path)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                Thread.Sleep(25 * (attempt + 1));
            }
        }
        throw lastError ?? new IOException("Unable to read " + path);
    }

    private bool SaveLocked()
    {
        if (_writeBlocked) return false;
        try
        {
            var doc = new PairingFile
            {
                // Expired pending invites are dropped; unreadable records are preserved verbatim.
                Clients = _clients.Where(c => !(c.LastSeenUtc == default && c.PendingUntilUtc <= _utcNow().ToUniversalTime()))
                    .Select(c => new ClientRecord
                {
                    Id = c.Id, Name = c.Name, SecretProtected = c.SecretProtected,
                    InstallId = c.InstallId,
                    CreatedUtc = c.CreatedUtc, LastSeenUtc = c.LastSeenUtc,
                    PendingUntilUtc = c.PendingUntilUtc,
                }).ToList(),
            };
            var json = JsonSerializer.Serialize(doc, JsonOptions);
            WriteAtomic(_file, json);
            try { WriteAtomic(_backupFile, json); } catch { /* main file is already safely written */ }
            _lastSavedUtc = _utcNow().ToUniversalTime();
            LastWarning = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            LastWarning = "浏览器配对信息保存失败；重启后可能需要重新配对。";
            return false;
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try { File.Move(tmp, path, overwrite: true); return; }
                catch (IOException) when (attempt < 4) { Thread.Sleep(10 * (attempt + 1)); }
            }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
        }
    }

    private sealed class ClientRecord
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        [JsonIgnore]
        public string Secret { get; set; } = "";
        public string SecretProtected { get; set; } = "";
        public string InstallId { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
        public DateTime LastSeenUtc { get; set; }
        public DateTime PendingUntilUtc { get; set; }
        [JsonIgnore]
        public bool Unreadable { get; set; }
    }

    private sealed class PairingFile
    {
        public List<ClientRecord> Clients { get; set; } = new();
    }

    private sealed class PageTokenState
    {
        public string Target { get; set; } = "";
        public string ClientId { get; set; } = "";
        public DateTime ExpiresUtc { get; set; }
    }
}
