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
    public static string ConnectionString(string url) => Parse(url, secrets: null);

    // The redacted connection string; the secrets it hid are added to secrets, as they were written.
    private static string Parse(string url, List<string>? secrets)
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
            var userInformation = url[start..at];
            var colon = userInformation.IndexOf(':', StringComparison.Ordinal);
            if (colon >= 0)
            {
                secrets?.Add(userInformation[(colon + 1)..]);
            }
        }
        else
        {
            authority = url[..start];
            rest = start;
        }

        var query = url.IndexOf('?', rest);
        return query < 0
            ? authority + url[rest..]
            : authority + url[rest..(query + 1)] + OptionPattern().Replace(url[(query + 1)..], m => Option(m.Value, secrets));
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

    /// <summary>
    /// The MongoDB driver's reason for refusing <paramref name="url"/>, with connection strings in it redacted, or
    /// <see langword="null"/> when it still holds one of the connection string's secrets after that. The driver quotes
    /// parts of the connection string (the whole <c>authMechanismProperties</c> value, for one) without the
    /// <c>mongodb://</c> that <see cref="ConnectionStrings"/> looks for, so such a reason can't be shown.
    /// </summary>
    public static string? DriverReason(string reason, string url)
    {
        ArgumentNullException.ThrowIfNull(reason);
        ArgumentNullException.ThrowIfNull(url);
        var secrets = new List<string>();
        Parse(url, secrets);
        var redacted = ConnectionStrings(reason);
        return secrets
            .SelectMany(secret => new[] { secret, Uri.UnescapeDataString(secret) })
            .Select(secret => secret.Trim())
            .Any(secret => secret.Length > 0 && redacted.Contains(secret, StringComparison.Ordinal))
            ? null
            : redacted;
    }

    // One name=value option; the driver separates them with & or ;. Names are matched trimmed and percent-decoded, but
    // kept as they were written.
    private static string Option(string option, List<string>? secrets)
    {
        var equals = option.IndexOf('=', StringComparison.Ordinal);
        if (equals < 0)
        {
            return option;
        }

        var name = option[..equals];
        var value = option[(equals + 1)..];
        var decodedName = Uri.UnescapeDataString(name).Trim();
        if (SecretOptions.Any(s => s.Equals(decodedName, StringComparison.OrdinalIgnoreCase)))
        {
            secrets?.Add(value);
            return name + "=" + Mask;
        }

        return decodedName.Equals("authMechanismProperties", StringComparison.OrdinalIgnoreCase)
            ? name + "=" + string.Join(',', value.Split(',').Select(p => Property(p, secrets)))
            : option;
    }

    private static string Property(string property, List<string>? secrets)
    {
        // KEY:value, though the separator may be percent-encoded (%3A) in a connection string. The driver decodes the
        // property before it splits it, so the key is decoded before it's matched.
        var colon = property.IndexOf(':', StringComparison.Ordinal);
        var encoded = property.IndexOf("%3A", StringComparison.OrdinalIgnoreCase);
        var (end, separator) = colon >= 0 && (encoded < 0 || colon < encoded) ? (colon, 1) : (encoded, 3);
        if (end < 0)
        {
            return property;
        }

        var key = Uri.UnescapeDataString(property[..end]);
        if (!SecretPropertyWords.Any(w => key.Contains(w, StringComparison.OrdinalIgnoreCase)))
        {
            return property;
        }

        secrets?.Add(property[(end + separator)..]);
        return property[..(end + separator)] + Mask;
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
