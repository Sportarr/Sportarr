using System.Text.Encodings.Web;
using System.Text.Json;

namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// The small pages that end a single sign-on in the browser.
/// </summary>
public static class SsoPages
{
    /// <summary>
    /// The page after a sign-in. It sends the browser to the return path.
    ///
    /// A redirect would not do. The provider's site started this page load,
    /// so the browser holds back the session cookie on a redirect from it.
    /// A move that this page starts is a move inside Sportarr, and the
    /// browser sends the cookie.
    /// </summary>
    public static string SignedIn(string returnPath)
    {
        var href = HtmlEncoder.Default.Encode(returnPath);
        // The JSON form of a string is also a safe script string. The
        // default encoder writes the angle brackets and the quotes as codes.
        var script = JsonSerializer.Serialize(returnPath);
        return Page("Signing in",
            $"<p>Signing in.</p><p><a href=\"{href}\">Continue to Sportarr</a></p>",
            $"<meta http-equiv=\"refresh\" content=\"2;url={href}\">",
            $"window.location.replace({script});");
    }

    public static string TestPassed() =>
        Page("Test sign-in", "<p>The test sign-in passed.</p><p>You can close this tab.</p>", "", "window.close();");

    public static string TestFailed(string reason) =>
        Page("Test sign-in", $"<p>The test sign-in failed.</p><p>{HtmlEncoder.Default.Encode(reason)}</p><p>You can close this tab.</p>", "", "");

    private static string Page(string title, string body, string head, string script) =>
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">" +
        "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
        $"<title>{HtmlEncoder.Default.Encode(title)} - Sportarr</title>{head}" +
        "<style>body{background:#111827;color:#e5e7eb;font-family:system-ui,sans-serif;display:flex;min-height:100vh;" +
        "align-items:center;justify-content:center;margin:0}main{text-align:center;padding:1.5rem}a{color:#f87171}</style>" +
        $"</head><body><main>{body}</main>" +
        (script.Length > 0 ? $"<script>{script}</script>" : "") +
        "</body></html>";
}
