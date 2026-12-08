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
    private static readonly string[] SecretOptions = ["password", "tlsCertificateKeyFilePassword", "sslPEMKeyPassword", "proxyUsername", "proxyPassword"];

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
        var userInformation = "";
        if (at >= start)
        {
            authority = url[..start] + Mask + "@";
            rest = at + 1;
            userInformation = url[start..at];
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
        if (query < 0 && userInformation.Contains('?', StringComparison.Ordinal))
        {
            // The @ was in an option's value, so what follows it is still the query: the option the @ is in carries on
            // up to the next & or ;, and the options after that are read as usual.
            var head = userInformation[(userInformation.LastIndexOfAny(QueryDelimiters) + 1)..];
            var tail = url[rest..];
            var tailEnd = tail.IndexOfAny(OptionDelimiters);
            var first = tailEnd < 0 ? tail : tail[..tailEnd];
            var others = tailEnd < 0 ? "" : OptionPattern().Replace(tail[tailEnd..], m => Option(m.Value, secrets));
            return authority + Continuation(head, first, secrets) + others;
        }

        return query < 0
            ? authority + url[rest..]
            : authority + url[rest..(query + 1)] + OptionPattern().Replace(url[(query + 1)..], m => Option(m.Value, secrets));
    }

    /// <summary>
    /// Text (an error message, an exception's details) with every <c>mongodb://</c> or <c>mongodb+srv://</c> connection
    /// string in it passed through <see cref="ConnectionString"/>. A connection string runs to the next white space, unless
    /// an <c>@</c> follows later on the same line (before any other connection string): a password may hold spaces, so
    /// everything up to that <c>@</c> is taken as its user name and password. Likewise, when the white space may be inside
    /// an option (the last one is a secret one, or has no value yet, or the next text starts with <c>&amp;</c>, <c>;</c>
    /// or <c>=</c>), the connection string runs to the end of the line or the next connection string.
    /// </summary>
    public static string ConnectionStrings(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains("mongodb", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        var redacted = new System.Text.StringBuilder(text.Length);
        var position = 0;
        for (var match = ConnectionStringPattern().Match(text); match.Success; match = ConnectionStringPattern().Match(text, position))
        {
            var end = match.Index + match.Length;
            if (end < text.Length && OptionContinues(match.Value, text, end))
            {
                var lineEnd = text.IndexOfAny(LineBreaks, end);
                end = lineEnd < 0 ? text.Length : lineEnd;
                var next = SchemePattern().Match(text, match.Index + match.Length);
                if (next.Success && next.Index < end)
                {
                    end = next.Index;
                }
            }

            redacted.Append(text, position, match.Index - position).Append(ConnectionString(text[match.Index..end]));
            position = end;
        }

        return redacted.Append(text, position, text.Length - position).ToString();
    }

    // Whether the white space after a connection string may be in one of its options, so a secret could follow it.
    private static bool OptionContinues(string url, string text, int end)
    {
        var delimiter = url.LastIndexOfAny(QueryDelimiters);
        if (delimiter < 0)
        {
            return false;
        }

        var option = url[(delimiter + 1)..];
        var equals = option.IndexOf('=', StringComparison.Ordinal);
        if (equals < 0)
        {
            return true;
        }

        var name = Uri.UnescapeDataString(option[..equals]).Trim();
        if (SecretOptions.Any(s => s.Equals(name, StringComparison.OrdinalIgnoreCase))
            || name.Equals("authMechanismProperties", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var after = text.AsSpan(end).TrimStart(" \t");
        return after.Length > 0 && after[0] is '&' or ';' or '=';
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

    // The part after an @ of an option whose start (head) was taken for user information: hidden when the option is a
    // secret one, or holds a secret authMechanismProperties value.
    private static string Continuation(string head, string tail, List<string>? secrets)
    {
        var option = head + "@" + tail;
        var equals = option.IndexOf('=', StringComparison.Ordinal);
        if (equals < 0)
        {
            return tail;
        }

        if (equals > head.Length)
        {
            // The @ is in the name, which the driver would refuse; the value is all in the tail.
            var redacted = Option(option, secrets);
            return redacted == option ? tail : redacted[(head.Length + 1)..];
        }

        var decodedName = Uri.UnescapeDataString(option[..equals]).Trim();
        if (SecretOptions.Any(s => s.Equals(decodedName, StringComparison.OrdinalIgnoreCase)))
        {
            secrets?.Add(option[(equals + 1)..]);
            secrets?.Add(tail);
            return Mask;
        }

        if (!decodedName.Equals("authMechanismProperties", StringComparison.OrdinalIgnoreCase))
        {
            return tail;
        }

        // The property the @ is in carries on up to the next comma: hidden whole when it's a secret one.
        var properties = tail.Split(',');
        var comma = option.LastIndexOf(',', head.Length);
        var propertyStart = comma > equals ? comma + 1 : equals + 1;
        var property = option[propertyStart..(head.Length + 1 + properties[0].Length)];
        if (Property(property, secrets) != property)
        {
            secrets?.Add(properties[0]);
            properties[0] = Mask;
        }

        return string.Join(',', properties.Select((p, i) => i == 0 ? p : Property(p, secrets)));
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

    private static readonly char[] OptionDelimiters = ['&', ';'];
    private static readonly char[] QueryDelimiters = ['?', '&', ';'];
    private static readonly char[] LineBreaks = ['\r', '\n'];

    [GeneratedRegex(@"mongodb(\+srv)?://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SchemePattern();

    [GeneratedRegex("[^&;]+", RegexOptions.CultureInvariant)]
    private static partial Regex OptionPattern();

    // Up to the last @ on the line that comes before another connection string, then to the next white space; or, with
    // no such @, to the next white space.
    [GeneratedRegex(
        @"mongodb(\+srv)?://(?:(?:(?!mongodb(\+srv)?://)[^\r\n])*@\S*|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionStringPattern();
}
