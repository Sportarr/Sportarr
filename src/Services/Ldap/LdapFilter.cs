using System.Text;

namespace Sportarr.Api.Services.Ldap;

/// <summary>
/// Builds the search filter of a sign-in. The typed username goes into the
/// filter as text, never as filter syntax.
/// </summary>
public static class LdapFilter
{
    /// <summary>
    /// RFC 4515 section 3 lists the five characters that have a meaning in
    /// a filter. Each becomes a backslash and two hex digits. Every other
    /// character stays as it is.
    /// </summary>
    public static string Escape(string value)
    {
        var escaped = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            switch (c)
            {
                case '*': escaped.Append("\\2a"); break;
                case '(': escaped.Append("\\28"); break;
                case ')': escaped.Append("\\29"); break;
                case '\\': escaped.Append("\\5c"); break;
                case '\0': escaped.Append("\\00"); break;
                default: escaped.Append(c); break;
            }
        }

        return escaped.ToString();
    }

    /// <summary>
    /// The filter with every "{username}" replaced by the escaped username.
    /// </summary>
    public static string ForUser(string userFilter, string username) =>
        userFilter.Replace("{username}", Escape(username), StringComparison.Ordinal);
}