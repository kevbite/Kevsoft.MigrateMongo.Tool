using CsCheck;
using Kevsoft.MigrateMongo.Config;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Config;

public sealed class RedactTests
{
    [Theory]
    [InlineData("mongodb://user:pass@host/db", "mongodb://<redacted>@host/db")]
    [InlineData("mongodb://user@host", "mongodb://<redacted>@host")]
    [InlineData("mongodb://u:p%40ss@a:1,b:2/app?replicaSet=rs0&tls=true", "mongodb://<redacted>@a:1,b:2/app?replicaSet=rs0&tls=true")]
    [InlineData("mongodb+srv://user:pass@cluster0.abc.mongodb.net/?retryWrites=true", "mongodb+srv://<redacted>@cluster0.abc.mongodb.net/?retryWrites=true")]
    [InlineData("MONGODB://user:pass@host", "MONGODB://<redacted>@host")]
    // Unescaped characters a password shouldn't hold but users write anyway: everything up to the @ before the hosts goes.
    [InlineData("mongodb://deploy:sensitive-password/path@db.internal:27017", "mongodb://<redacted>@db.internal:27017")]
    [InlineData("mongodb://u:p@ss@host/db", "mongodb://<redacted>@host/db")]
    [InlineData("mongodb://u:p?ss@host/db", "mongodb://<redacted>@host/db")]
    // An @ in an option's value can't be told from one in a password, so it hides the hosts as well.
    [InlineData("mongodb://u:p@host/db?appName=a@b", "mongodb://<redacted>@b")]
    [InlineData("mongodb://host/db?appName=a@b", "mongodb://<redacted>@b")]
    // No user information: nothing to hide but secret options.
    [InlineData("mongodb://host:27017/db?w=majority", "mongodb://host:27017/db?w=majority")]
    [InlineData("mongodb://host/?tls=true&tlsCertificateKeyFilePassword=hunter2", "mongodb://host/?tls=true&tlsCertificateKeyFilePassword=<redacted>")]
    [InlineData("mongodb://host/?sslPEMKeyPassword=hunter2", "mongodb://host/?sslPEMKeyPassword=<redacted>")]
    [InlineData(
        "mongodb://AKIA:secret@host/?authMechanism=MONGODB-AWS&authMechanismProperties=AWS_SESSION_TOKEN:t0ken,SERVICE_NAME:x",
        "mongodb://<redacted>@host/?authMechanism=MONGODB-AWS&authMechanismProperties=AWS_SESSION_TOKEN:<redacted>,SERVICE_NAME:x")]
    [InlineData("mongodb://host/?authMechanismProperties=AWS_SESSION_TOKEN%3At0ken", "mongodb://host/?authMechanismProperties=AWS_SESSION_TOKEN%3A<redacted>")]
    // Options are separated by ; as well as &, and their names may be padded or percent-encoded; the spelling is kept.
    [InlineData("mongodb://host/?tls=true;tlsCertificateKeyFilePassword=hunter2", "mongodb://host/?tls=true;tlsCertificateKeyFilePassword=<redacted>")]
    [InlineData("mongodb://host/?tls=true& tlsCertificateKeyFilePassword=hunter2", "mongodb://host/?tls=true& tlsCertificateKeyFilePassword=<redacted>")]
    [InlineData("mongodb://host/?tlsCertificateKeyFile%50assword=hunter2&w=1", "mongodb://host/?tlsCertificateKeyFile%50assword=<redacted>&w=1")]
    [InlineData("mongodb://host/?tls=true;authMechanismProperties=AWS_SESSION_TOKEN:t0ken", "mongodb://host/?tls=true;authMechanismProperties=AWS_SESSION_TOKEN:<redacted>")]
    // The driver percent-decodes each property before reading its key.
    [InlineData("mongodb://host/?authMechanismProperties=AWS_SESSION_%54OKEN:t0ken", "mongodb://host/?authMechanismProperties=AWS_SESSION_%54OKEN:<redacted>")]
    // Proxy credentials are options too.
    [InlineData("mongodb://db/?proxyHost=proxy&proxyUsername=u&proxyPassword=s3cret", "mongodb://db/?proxyHost=proxy&proxyUsername=<redacted>&proxyPassword=<redacted>")]
    // An @ in an option's value: the options after it are still read, and the rest of a secret one's value hidden.
    [InlineData("mongodb://host/?tlsCertificateKeyFilePassword=hidden@retained-secret", "mongodb://<redacted>@<redacted>")]
    [InlineData("mongodb://host/?appName=a@b&tlsCertificateKeyFilePassword=hunter2", "mongodb://<redacted>@b&tlsCertificateKeyFilePassword=<redacted>")]
    [InlineData("mongodb://host/?appName=a@b;authMechanismProperties=AWS_SESSION_TOKEN:t0ken", "mongodb://<redacted>@b;authMechanismProperties=AWS_SESSION_TOKEN:<redacted>")]
    // Not a URL at all (a mistyped config value): an @ still hides what comes before it.
    [InlineData("localhost:27017", "localhost:27017")]
    [InlineData("user:pass@localhost", "<redacted>@localhost")]
    [InlineData("", "")]
    public void A_connection_string_keeps_where_it_connects_and_hides_its_secrets(string url, string expected)
    {
        Redact.ConnectionString(url).ShouldBe(expected);
    }

    [Fact]
    public void Connection_strings_in_text_are_redacted_wherever_they_are()
    {
        const string text = "Couldn't reach mongodb://u:p@db1/app (timed out); tried MONGODB+SRV://x:y@cluster/ too.\nAt line 2.";

        Redact.ConnectionStrings(text).ShouldBe("Couldn't reach mongodb://<redacted>@db1/app (timed out); tried MONGODB+SRV://<redacted>@cluster/ too.\nAt line 2.");
        Redact.ConnectionStrings("No connection string here.").ShouldBe("No connection string here.");
        // White space in a password: everything up to the @ goes, not just the first word.
        Redact.ConnectionStrings("Couldn't parse mongodb://deploy:sensitive password@db.internal/app (bad).")
            .ShouldBe("Couldn't parse mongodb://<redacted>@db.internal/app (bad).");
        // White space in a secret option's value, or before its name: the rest of the line goes.
        Redact.ConnectionStrings("Bad mongodb://host/?tlsCertificateKeyFilePassword=hidden retained-secret\nAt line 2.")
            .ShouldBe("Bad mongodb://host/?tlsCertificateKeyFilePassword=<redacted>\nAt line 2.");
        Redact.ConnectionStrings("Bad mongodb://host/?tls=true& tlsCertificateKeyFilePassword=hunter2 (x)")
            .ShouldBe("Bad mongodb://host/?tls=true& tlsCertificateKeyFilePassword=<redacted>");
        Redact.ConnectionStrings("Bad mongodb://host/?tls=true &tlsCertificateKeyFilePassword =hunter2")
            .ShouldBe("Bad mongodb://host/?tls=true &tlsCertificateKeyFilePassword =<redacted>");
        Redact.ConnectionStrings("Bad mongodb://host/?proxyPassword= s3cret, then mongodb://u:p@other/ too.")
            .ShouldBe("Bad mongodb://host/?proxyPassword=<redacted>mongodb://<redacted>@other/ too.");
        // Other options with white space after them are left alone, as is the text that follows.
        Redact.ConnectionStrings("Bad mongodb://host/?w=majority (timed out).").ShouldBe("Bad mongodb://host/?w=majority (timed out).");
        Redact.ConnectionStringsOrNull(null).ShouldBeNull();
    }

    [Theory]
    // As MongoDB.Driver 3.9.0 words it.
    [InlineData(
        "mongodb://host/?authMechanism=MONGODB-AWS&authMechanismProperties=AWS_SESSION_TOKEN:t0ken,broken",
        "authMechanismProperties has an invalid value of AWS_SESSION_TOKEN:t0ken,broken.")]
    [InlineData("mongodb://host/?authMechanismProperties=AWS_SESSION_TOKEN%3At%2F0ken,broken", "Invalid value AWS_SESSION_TOKEN:t/0ken,broken.")]
    [InlineData("mongodb://u:pa55word@host/?appName=", "pa55word is wrong.")]
    [InlineData("mongodb://host/?tlsCertificateKeyFilePassword=hunter2;x", "Bad option: hunter2;x")]
    [InlineData("mongodb://host/?proxyHost=p&proxyPassword=pr0xy-s3cret", "Bad proxy pr0xy-s3cret.")]
    [InlineData("mongodb://host/?tlsCertificateKeyFilePassword=hidden@retained-secret", "Bad value retained-secret.")]
    public void A_driver_reason_holding_a_secret_from_the_connection_string_is_left_out(string url, string reason)
    {
        Redact.DriverReason(reason, url).ShouldBeNull();
    }

    [Fact]
    public void A_driver_reason_without_secrets_is_kept_with_its_connection_strings_redacted()
    {
        Redact.DriverReason("Host 'mongodb://u:p@x' is not valid.", "mongodb://host/?authMechanismProperties=AWS_SESSION_TOKEN:t0ken,SERVICE_NAME:mongodb")
            .ShouldBe("Host 'mongodb://<redacted>@x' is not valid.");
        // As later drivers word it, without the value.
        Redact.DriverReason("authMechanismProperties has an invalid value.", "mongodb://host/?authMechanismProperties=AWS_SESSION_TOKEN:t0ken,broken")
            .ShouldBe("authMechanismProperties has an invalid value.");
    }

    [Fact]
    public void No_password_survives_whatever_it_holds()
    {
        var passwords = Gen.String[Gen.Char["abcXYZ019:/?#[]@!$&'()*+,;=%-._~"], 1, 24];
        var users = Gen.String[Gen.Char["abc019-._"], 1, 8];
        Gen.Select(users, passwords, Gen.Bool, Gen.Bool).Sample((user, password, srv, inText) =>
        {
            var url = $"mongodb{(srv ? "+srv" : "")}://{user}:{password}@db.internal:27017/app?w=majority";
            var redacted = inText ? Redact.ConnectionStrings($"failed: {url} (retrying)") : Redact.ConnectionString(url);

            // Short passwords may also occur elsewhere by chance; the user information as a whole must be gone.
            redacted.ShouldNotContain($"{user}:{password}@");
            redacted.ShouldContain("<redacted>@db.internal:27017/app?w=majority");
        });
    }
}
