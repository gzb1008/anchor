using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Anchor;

/// <summary>Renders the loopback unlock page that the browser extension redirects blocked tabs to.</summary>
public static class UnlockPage
{
    private static string? _template;

    public static string Render(string? target, string? displayName, string? returnUrl, string? pageToken = null)
    {
        _template ??= LoadTemplate();
        var name = string.IsNullOrWhiteSpace(displayName) ? "这个网站" : displayName!.Trim();
        if (name.Length > 60) name = name[..60];
        var safeReturn = "";
        if (!string.IsNullOrWhiteSpace(returnUrl)
            && Uri.TryCreate(returnUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            safeReturn = returnUrl;
        }
        var cleanTarget = (target ?? "").Trim();
        if (cleanTarget.Length > 200) cleanTarget = cleanTarget[..200];

        return _template
            .Replace("{{TARGET_JS}}", JsString(cleanTarget))
            .Replace("{{PAGE_TOKEN_JS}}", JsString(pageToken ?? ""))
            .Replace("{{NAME_JS}}", JsString(name))
            .Replace("{{RETURN_JS}}", JsString(safeReturn))
            .Replace("{{NAME_HTML}}", WebUtility.HtmlEncode(name));
    }

    public static string RenderDenied(string? message)
    {
        var text = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(message) ? "这个解锁页面无效或已经过期，请从被拦截的网站重新进入。" : message);
        return "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
               "<title>锚点 · 解锁链接无效</title><style>body{margin:0;min-height:100vh;display:grid;place-items:center;padding:24px;" +
               "background:#0b1117;color:#eaf2f8;font-family:\"Microsoft YaHei UI\",\"Microsoft YaHei\",\"Segoe UI\",system-ui,sans-serif}" +
               "main{max-width:560px;padding:32px 34px;border:1px solid #263643;border-radius:22px;background:#121a22}" +
               "h1{margin:0 0 14px;font-size:23px;line-height:1.5}p{margin:0;color:#b8c7d5;font-size:13.5px;line-height:1.9}" +
               "strong{color:#34d3bd}</style></head><body><main><h1>这张解锁页没有有效令牌</h1><p>" + text +
               "</p><p style=\"margin-top:14px\">正常流程是：<strong>先启动锚点并在浏览器扩展弹窗完成配对</strong>，访问受限网站被拦后由扩展带着配对签名打开的解锁页进入。</p></main></body></html>";
    }

    private static string JsString(string value)
    {
        // JavaScriptEncoder.Default escapes <, >, &, quotes so query input cannot break out of a script.
        var json = JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = JavaScriptEncoder.Default });
        return json.Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");
    }

    private static string LoadTemplate()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream("Anchor.Web.unlock.html")
                           ?? throw new InvalidOperationException("Unlock page template is missing from the build.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
