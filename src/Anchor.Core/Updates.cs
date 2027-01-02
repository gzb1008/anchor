using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Anchor.Core;

public sealed class UpdateAsset
{
    public string Name { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public long Size { get; init; }
    /// <summary>Optional GitHub asset digest, e.g. "sha256:abc…".</summary>
    public string Digest { get; init; } = "";
}

public sealed class UpdateInfo
{
    public string CurrentVersion { get; init; } = "";
    public string LatestVersion { get; init; } = "";
    public bool HasUpdate { get; init; }
    public string ReleaseName { get; init; } = "";
    public string ReleaseUrl { get; init; } = "";
    public string PublishedAt { get; init; } = "";
    public string Notes { get; init; } = "";
    public UpdateAsset? Installer { get; init; }
    public UpdateAsset? ChecksumsAsset { get; init; }
}

public enum UpdateSignatureState
{
    Unsigned,
    Invalid,
    Trusted,
}

/// <summary>
/// Version check and verified download for GitHub releases. Only invoked from an explicit user action;
/// nothing here runs in the background. Download integrity is checked against the release asset digest
/// (or its SHA256SUMS.txt) and the installer is never executed by this class.
/// </summary>
public static class UpdateChecker
{
    public const string ReleaseApiUrl = "https://api.github.com/repos/gzb1008/anchor/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/gzb1008/anchor/releases";
    public const string OfficialRepoPrefix = "https://github.com/gzb1008/anchor/";
    private const string UserAgent = "Anchor-UpdateChecker/1.0";
    private const int MaxMetadataBytes = 2 * 1024 * 1024;
    private const long MaxDownloadBytes = 300L * 1024 * 1024;

    /// <summary>Strips a leading "v", whitespace and prerelease/build suffixes, then returns the numeric version.</summary>
    public static string NormalizeVersion(string? raw)
    {
        var value = (raw ?? "").Trim();
        if (value.StartsWith("v", StringComparison.OrdinalIgnoreCase)) value = value[1..];
        var cut = value.IndexOfAny(new[] { '-', '+' });
        if (cut >= 0) value = value[..cut];
        if (Version.TryParse(value, out var parsed))
            return $"{parsed.Major}.{parsed.Minor}.{Math.Max(parsed.Build, 0)}";
        return value;
    }

    public static bool IsNewerVersion(string? current, string? latest)
    {
        var a = NormalizeVersion(current);
        var b = NormalizeVersion(latest);
        if (!Version.TryParse(a, out var currentVersion) || !Version.TryParse(b, out var latestVersion)) return false;
        return latestVersion > currentVersion;
    }

    public static UpdateInfo ParseLatestRelease(string json, string currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("GitHub 返回的发布信息格式不正确。");
        var tag = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String ? tagEl.GetString() ?? "" : "";
        var latest = NormalizeVersion(tag);
        if (latest.Length == 0) throw new InvalidDataException("GitHub 发布信息里没有版本号。");

        var assets = new List<UpdateAsset>();
        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() ?? "" : "";
                var url = item.TryGetProperty("browser_download_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String ? urlEl.GetString() ?? "" : "";
                var size = item.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out var s) ? s : 0;
                var digest = item.TryGetProperty("digest", out var digestEl) && digestEl.ValueKind == JsonValueKind.String ? digestEl.GetString() ?? "" : "";
                if (name.Length > 0) assets.Add(new UpdateAsset { Name = name, DownloadUrl = url, Size = size, Digest = digest });
            }
        }

        UpdateAsset? installer = assets.FirstOrDefault(a =>
            string.Equals(a.Name, $"Anchor-Setup-{latest}.exe", StringComparison.OrdinalIgnoreCase));
        installer ??= assets.FirstOrDefault(a =>
            a.Name.StartsWith("Anchor-Setup-", StringComparison.OrdinalIgnoreCase)
            && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        var checksums = assets.FirstOrDefault(a => string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

        var releaseName = root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String ? nameProp.GetString() ?? "" : "";
        var releaseUrl = root.TryGetProperty("html_url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String ? urlProp.GetString() ?? "" : "";
        if (!releaseUrl.StartsWith(OfficialRepoPrefix, StringComparison.OrdinalIgnoreCase)) releaseUrl = ReleasesPageUrl;
        var published = root.TryGetProperty("published_at", out var pubProp) && pubProp.ValueKind == JsonValueKind.String ? pubProp.GetString() ?? "" : "";
        var notes = root.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String ? bodyProp.GetString() ?? "" : "";

        return new UpdateInfo
        {
            CurrentVersion = NormalizeVersion(currentVersion),
            LatestVersion = latest,
            HasUpdate = IsNewerVersion(currentVersion, latest),
            ReleaseName = releaseName.Length > 0 ? releaseName : tag,
            ReleaseUrl = releaseUrl,
            PublishedAt = published,
            Notes = notes,
            Installer = installer,
            ChecksumsAsset = checksums,
        };
    }

    public static async Task<UpdateInfo> CheckLatestAsync(string currentVersion, HttpClient? client = null, CancellationToken cancellationToken = default)
    {
        var own = client is null;
        var http = client ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseApiUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"GitHub 返回 HTTP {(int)response.StatusCode}。可以稍后再试，或直接打开发布页面手动下载。");
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var bytes = await ReadLimitedAsync(stream, MaxMetadataBytes, cancellationToken);
            return ParseLatestRelease(Encoding.UTF8.GetString(bytes), currentVersion);
        }
        finally
        {
            if (own) http.Dispose();
        }
    }

    public static string? DigestHex(string? digest)
    {
        var value = (digest ?? "").Trim();
        if (!value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) return null;
        var hex = value[7..].Trim().ToLowerInvariant();
        return IsSha256Hex(hex) ? hex : null;
    }

    public static string? ParseHashFromSums(string sumsText, string assetName)
    {
        var wanted = (assetName ?? "").Trim();
        if (wanted.Length == 0) return null;
        foreach (var rawLine in (sumsText ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var hash = parts[0].Trim().ToLowerInvariant();
            var name = parts[^1].Trim().TrimStart('*');
            if (!IsSha256Hex(hash)) continue;
            if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase)) return hash;
        }
        return null;
    }

    /// <summary>
    /// Expected SHA-256 for the installer: the release asset's "digest" when GitHub provides it,
    /// otherwise the matching line of the release's SHA256SUMS.txt asset. Returns null when neither exists.
    /// </summary>
    public static async Task<string?> ResolveExpectedHashAsync(UpdateInfo info, HttpClient? client = null, CancellationToken cancellationToken = default)
    {
        if (info.Installer is null) return null;
        var digest = DigestHex(info.Installer.Digest);
        if (digest is not null) return digest;
        var sums = info.ChecksumsAsset;
        if (sums is null || !TryAllowedUri(sums.DownloadUrl, out var uri)) return null;

        var own = client is null;
        var http = client ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"获取 SHA256SUMS.txt 失败：HTTP {(int)response.StatusCode}。");
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var bytes = await ReadLimitedAsync(stream, 64 * 1024, cancellationToken);
            return ParseHashFromSums(Encoding.UTF8.GetString(bytes), info.Installer.Name);
        }
        finally
        {
            if (own) http.Dispose();
        }
    }

    /// <summary>
    /// Downloads the installer into a .part file while hashing it, verifies the SHA-256 against the release
    /// metadata, and only then moves it to destinationPath. A mismatch deletes the partial download and throws.
    /// </summary>
    public static async Task<string> DownloadVerifiedAsync(
        UpdateInfo info, string destinationPath, string expectedSha256, IProgress<double>? progress = null,
        HttpClient? client = null, CancellationToken cancellationToken = default)
    {
        var asset = info.Installer ?? throw new InvalidOperationException("发布信息里没有可下载的安装包。");
        if (!TryAllowedUri(asset.DownloadUrl, out var uri))
            throw new InvalidOperationException("下载地址不是受信任的 GitHub HTTPS 地址，已拒绝下载。");
        var expected = (expectedSha256 ?? "").Trim().ToLowerInvariant();
        if (!IsSha256Hex(expected)) throw new ArgumentException("缺少有效的 SHA-256 校验值，已拒绝下载。");
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("缺少保存路径。");

        var directory = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var partPath = destinationPath + ".part";
        var own = client is null;
        var http = client ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"下载安装包失败：HTTP {(int)response.StatusCode}。");
            var total = response.Content.Headers.ContentLength ?? asset.Size;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    done += read;
                    if (done > MaxDownloadBytes) throw new InvalidDataException("安装包超过 300 MB 的大小上限，已停止下载。");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    if (total > 0) progress?.Report(Math.Min(1.0, (double)done / total));
                }
            }
            var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
                throw new InvalidDataException("安装包 SHA-256 与发布校验值不一致，已删除下载文件。");
            File.Move(partPath, destinationPath, overwrite: true);
            progress?.Report(1.0);
            return actual;
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
        finally
        {
            if (own) http.Dispose();
        }
    }

    public static bool IsAllowedDownloadUrl(string? url) => TryAllowedUri(url, out _);

    private static bool TryAllowedUri(string? raw, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate((raw ?? "").Trim(), UriKind.Absolute, out var parsed)) return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        var host = parsed.Host;
        if (!host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && !host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)) return false;
        uri = parsed;
        return true;
    }

    private static bool IsSha256Hex(string value)
    {
        if (value.Length != 64) return false;
        foreach (var ch in value)
            if (!Uri.IsHexDigit(ch)) return false;
        return true;
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes) throw new InvalidDataException("服务器返回的数据过大。");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}

/// <summary>
/// Authenticode verification through WinVerifyTrust: verifies the embedded signature and its trust chain.
/// A missing signature is reported as Unsigned, any other failure as Invalid; only a zero WinVerifyTrust
/// result is Trusted (the only state in which the UI offers to run an installer automatically).
/// </summary>
public static class AuthenticodeVerifier
{
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdCacheOnlyUrlRetrieval = 0x1000;
    private const uint WtdRevokeWholeChain = 1;

    /// <summary>
    /// SHA-256 fingerprint of the official release signing certificate (hex). Fill this constant
    /// before shipping signed releases. While empty, automatic update installation fails closed:
    /// a valid OS-trusted signature from an arbitrary publisher is not enough to auto-run an installer.
    /// </summary>
    public const string PinnedPublisherSha256 = "";

    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, IntPtr data);

    public static UpdateSignatureState Verify(string? path) => VerifyDetailed(path, out _);

    /// <summary>Verification used for automatic update installation: trust chain + revocation + publisher pin.</summary>
    public static UpdateSignatureState VerifyForUpdate(string? path)
    {
        if (string.IsNullOrWhiteSpace(PinnedPublisherSha256)) return UpdateSignatureState.Invalid;
        var state = VerifyDetailed(path, out _, checkRevocation: true);
        if (state != UpdateSignatureState.Trusted) return state;
        try
        {
#pragma warning disable SYSLIB0057 // no X509CertificateLoader replacement extracts a signer from a signed file yet
            using var signed = X509Certificate.CreateFromSignedFile(path!);
#pragma warning restore SYSLIB0057
            var fingerprint = Convert.ToHexString(SHA256.HashData(signed.GetRawCertData()));
            return string.Equals(fingerprint, PinnedPublisherSha256.Trim(), StringComparison.OrdinalIgnoreCase)
                ? UpdateSignatureState.Trusted
                : UpdateSignatureState.Invalid;
        }
        catch
        {
            return UpdateSignatureState.Invalid;
        }
    }

    /// <summary>Same as Verify, also returning the raw WinVerifyTrust result (useful for diagnostics).</summary>
    public static UpdateSignatureState VerifyDetailed(string? path, out int winTrustResult)
        => VerifyDetailed(path, out winTrustResult, checkRevocation: false);

    private static UpdateSignatureState VerifyDetailed(string? path, out int winTrustResult, bool checkRevocation)
    {
        winTrustResult = 0;
        if (!OperatingSystem.IsWindows()) return UpdateSignatureState.Invalid;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return UpdateSignatureState.Invalid;
        var fileInfo = new WinTrustFileInfo
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
            pcwszFilePath = path,
            hFile = IntPtr.Zero,
            pgKnownSubject = IntPtr.Zero,
        };
        var data = new WinTrustData
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
            dwUIChoice = WtdUiNone,
            fdwRevocationChecks = checkRevocation ? WtdRevokeWholeChain : WtdRevokeNone,
            dwUnionChoice = WtdChoiceFile,
            dwStateAction = WtdStateActionVerify,
            dwProvFlags = WtdCacheOnlyUrlRetrieval,
            pSignatureSettings = IntPtr.Zero,
        };
        var fileInfoPtr = IntPtr.Zero;
        var dataPtr = IntPtr.Zero;
        try
        {
            fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
            data.pFile = fileInfoPtr;
            dataPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustData>());
            Marshal.StructureToPtr(data, dataPtr, false);
            var result = WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, dataPtr);
            winTrustResult = result;
            if (result == 0) return UpdateSignatureState.Trusted;
            var code = unchecked((uint)result);
            // TRUST_E_NOSIGNATURE / TRUST_E_SUBJECT_FORM_UNKNOWN / TRUST_E_PROVIDER_UNKNOWN
            if (code == 0x800B0100 || code == 0x800B0003 || code == 0x800B0004) return UpdateSignatureState.Unsigned;
            return UpdateSignatureState.Invalid;
        }
        catch
        {
            return UpdateSignatureState.Invalid;
        }
        finally
        {
            if (dataPtr != IntPtr.Zero)
            {
                try
                {
                    var closeData = Marshal.PtrToStructure<WinTrustData>(dataPtr);
                    closeData.dwStateAction = WtdStateActionClose;
                    Marshal.StructureToPtr(closeData, dataPtr, false);
                    WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, dataPtr);
                }
                catch { /* ignore cleanup failure */ }
                Marshal.FreeHGlobal(dataPtr);
            }
            if (fileInfoPtr != IntPtr.Zero)
            {
                try { Marshal.DestroyStructure<WinTrustFileInfo>(fileInfoPtr); } catch { /* ignore cleanup failure */ }
                Marshal.FreeHGlobal(fileInfoPtr);
            }
        }
    }
}
