using System.Text.RegularExpressions;

namespace Kevsoft.MigrateMongo.Config;

/// <summary>
/// Hides the secrets in MongoDB connection strings before they reach output: messages, logs, <c>--json</c>, the history
/// stored in the database, or a type's <see cref="object.ToString"/>. Everything that shows a connection string, or text
/// that may hold one, goes through here. It errs on the side of hiding too much: when it can't tell where the user name
/// and password end, it hides more of the string rather than less.
/// </summary>
internal static partial class Redact
{
    /// <summary>What a secret is replaced with, as the MongoDB driver's <c>MongoUrl.ToString()</c> does.</summary>
    public const string Mask = "<redacted>";

    // Options whose whole value is a secret. Names are compared ignoring case, as the driver does.
    private static readonly string[] SecretOptions = ["password", "tlsCertificateKeyFilePassword", "sslPEMKeyPassword"];

    // authMechanismProperties holds KEY:value pairs; the secret ones (AWS_SESSION_TOKEN, say) have one of these in the key.
    private static readonly string[] SecretPropertyWords = ["TOKEN", "SECRET", "PASSWORD", "KEY"];

    /// <summary>
    /// The connection string with its user name and password (everything before the last <c>@</c>) and the
    /// values of secret options (<c>tlsCertificateKeyFilePassword</c>, an <c>AWS_SESSION_TOKEN</c> in
    /// <c>authMechanismProperties</c>, ...) replaced by <see cref="Mask"/>. The rest (scheme, hosts, database and other
    /// options) is kept, so it still says where the tool would connect. Text with no <c>@</c> after the scheme and no secret
    /// options comes back as it is.
    /// </summary>
    public static string ConnectionString(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        var start = schemeEnd < 0 ? 0 : schemeEnd + 3;

        // The user information ends at the last @: hosts can't hold one, but a password can (unescaped, along with ? and
        // /, which a driver refuses but a config file can still have). An @ in an option's value hides the hosts too.
        var at = url.LastIndexOf('@');

        string authority;
        int rest;
        if (at >= start)
        {
            authority = url[..start] + Mask + "@";
            rest = at + 1;
        }
        else
        {
            authority = url[..start];
            rest = start;
        }

        var query = url.IndexOf('?', rest);
        return query < 0
            ? authority + url[rest..]
            : authority + url[rest..(query + 1)] + Options(url[(query + 1)..]);
    }

    /// <summary>
    /// Text (an error message, an exception's details) with every <c>mongodb://</c> or <c>mongodb+srv://</c> connection
    /// string in it passed through <see cref="ConnectionString"/>. A connection string runs to the next white space, unless
    /// an <c>@</c> follows later on the same line (before any other connection string): a password may hold spaces, so
    /// everything up to that <c>@</c> is taken as its user name and password.
    /// </summary>
    public static string ConnectionStrings(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Contains("mongodb", StringComparison.OrdinalIgnoreCase)
            ? ConnectionStringPattern().Replace(text, m => ConnectionString(m.Value))
            : text;
    }

    /// <inheritdoc cref="ConnectionStrings(string)"/>
    public static string? ConnectionStringsOrNull(string? text) => text is null ? null : ConnectionStrings(text);

    // Options are separated by & or ;. Names are matched trimmed and percent-decoded, but kept as they were written.
    private static string Options(string query) =>
        OptionPattern().Replace(query, m =>
        {
            var option = m.Value;
            var equals = option.IndexOf('=', StringComparison.Ordinal);
            if (equals < 0)
            {
                return option;
            }

            var name = option[..equals];
            var decodedName = Uri.UnescapeDataString(name).Trim();
            if (SecretOptions.Any(s => s.Equals(decodedName, StringComparison.OrdinalIgnoreCase)))
            {
                return name + "=" + Mask;
            }

            return decodedName.Equals("authMechanismProperties", StringComparison.OrdinalIgnoreCase)
                ? name + "=" + string.Join(',', option[(equals + 1)..].Split(',').Select(Property))
                : option;
        });

    private static string Property(string property)
    {
        // KEY:value, though the separator may be percent-encoded (%3A) in a connection string.
        var colon = property.IndexOf(':', StringComparison.Ordinal);
        var encoded = property.IndexOf("%3A", StringComparison.OrdinalIgnoreCase);
        var (end, separator) = colon >= 0 && (encoded < 0 || colon < encoded) ? (colon, 1) : (encoded, 3);
        if (end < 0)
        {
            return property;
        }

        // The driver decodes the property before it splits it, so the key is decoded before it's matched.
        var key = Uri.UnescapeDataString(property[..end]);
        return SecretPropertyWords.Any(w => key.Contains(w, StringComparison.OrdinalIgnoreCase))
            ? property[..(end + separator)] + Mask
            : property;
    }

    [GeneratedRegex("[^&;]+", RegexOptions.CultureInvariant)]
    private static partial Regex OptionPattern();

    // Up to the last @ on the line that comes before another connection string, then to the next white space; or, with
    // no such @, to the next white space.
    [GeneratedRegex(
        @"mongodb(\+srv)?://(?:(?:(?!mongodb(\+srv)?://)[^\r\n])*@\S*|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionStringPattern();
}
