namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// Decides where the browser goes after a sign-in. The value comes from the
/// address bar, so anyone can write it into a link.
/// </summary>
public static class SsoReturnPath
{
    private const int MaxLength = 2000;

    /// <summary>
    /// Returns a path of this Sportarr with the URL base in front. A value
    /// that is not a plain page path of this Sportarr becomes the start page.
    /// </summary>
    public static string Normalize(string? returnUrl, string? urlBase)
    {
        var basePath = SsoSettingsRules.NormalizeUrlBase(urlBase);
        var path = returnUrl ?? "";

        // The page sends the path without the URL base. Take the base off
        // when it is there, so it is not added twice.
        if (basePath.Length > 0)
        {
            if (string.Equals(path, basePath, StringComparison.OrdinalIgnoreCase))
            {
                path = "/";
            }
            else if (path.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase))
            {
                path = path[basePath.Length..];
            }
        }

        return basePath + (IsPagePath(path) ? path : "/");
    }

    private static bool IsPagePath(string path)
    {
        if (path.Length == 0 || path.Length > MaxLength || path[0] != '/')
        {
            return false;
        }

        // Two slashes at the start name another host. They have no use in a
        // page path at any place, so none is allowed.
        if (path.Contains("//", StringComparison.Ordinal))
        {
            return false;
        }

        // A page path of this app needs no percent code. A browser reads
        // the code for a letter as the letter and the code for a dot as a
        // dot. "/%61pi/settings" is then a path under /api, and "/%2e%2e"
        // is "..". So the part before "?" holds no code at all.
        var route = path.Split('?', 2)[0];
        if (route.Contains('%'))
        {
            return false;
        }

        for (var i = 0; i < path.Length; i++)
        {
            var c = path[i];
            if (char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '~' or '?' or '=' or '&')
            {
                continue;
            }

            if (c != '%' || !IsHarmlessPercentCode(path, i))
            {
                return false;
            }

            i += 2;
        }

        // A browser takes "." and ".." out of a path before it asks for it.
        // "/x/../api/settings" would then be a path under /api, and
        // "/../other" would leave the URL base.
        if (route.Split('/').Any(segment => segment is "." or ".."))
        {
            return false;
        }

        return !route.Equals("/api", StringComparison.OrdinalIgnoreCase) &&
               !route.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The rule for a percent code in the part after "?". A page can pass
    /// that part on as an address. A browser drops a tab or a line break
    /// before it reads an address, and a code for one of them, or for a
    /// slash, could turn into two slashes on the way. Those codes are refused.
    /// </summary>
    private static bool IsHarmlessPercentCode(string path, int index)
    {
        if (index + 2 >= path.Length ||
            !Uri.IsHexDigit(path[index + 1]) ||
            !Uri.IsHexDigit(path[index + 2]))
        {
            return false;
        }

        var value = Convert.ToInt32(path.Substring(index + 1, 2), 16);
        return value > 0x20 && value != 0x7F && value != '/' && value != '\\' && value != '%';
    }
}
