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

    public static string Render(string? target, string? displayName, string? returnUrl)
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
            .Replace("{{NAME_JS}}", JsString(name))
            .Replace("{{RETURN_JS}}", JsString(safeReturn))
            .Replace("{{NAME_HTML}}", WebUtility.HtmlEncode(name));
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
