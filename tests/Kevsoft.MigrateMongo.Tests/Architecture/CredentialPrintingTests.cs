using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Architecture;

/// <summary>
/// A record's compiler-generated <see cref="object.ToString"/> prints every member, so a record holding a password, key,
/// token or connection string prints it wherever the record ends up: a log, an exception message, the debugger. Such a
/// record has to write its own <see cref="object.ToString"/> that hides them (see <c>Redact</c>) or be a class.
/// </summary>
public sealed partial class CredentialPrintingTests
{
    private static readonly string[] Assemblies =
    [
        "Kevsoft.MigrateMongo", "Kevsoft.MigrateMongo.Abstractions", "Kevsoft.MigrateMongo.Aws", "Kevsoft.MigrateMongo.Cli",
        "Kevsoft.MigrateMongo.Contracts", "Kevsoft.MigrateMongo.Hosting", "Kevsoft.MigrateMongo.MongoDriver",
        "Kevsoft.MigrateMongo.Runner", "Kevsoft.MigrateMongo.Scripting", "Kevsoft.MigrateMongo.Tunnel", "migrate-mongo",
    ];

    [Fact]
    public void No_record_prints_a_credential_with_a_generated_ToString()
    {
        var types = Assemblies.Select(Assembly.Load).SelectMany(a => a.GetTypes()).ToList();

        // The check sees records at all: the code has dozens, none of which hold credentials.
        types.Count(HasGeneratedToString).ShouldBeGreaterThan(20);
        types.Where(PrintsCredentials).Select(t => t.FullName).ShouldBeEmpty(
            "These records' generated ToString prints a credential. Override ToString to hide it (Redact.ConnectionString), " +
            "or make the type a class.");
    }

    [Fact]
    public void The_check_finds_a_record_that_would_print_a_credential()
    {
        PrintsCredentials(typeof(Leaky)).ShouldBeTrue();
        PrintsCredentials(typeof(LeakyStruct)).ShouldBeTrue();
        PrintsCredentials(typeof(LeakyUrl)).ShouldBeTrue();
        PrintsCredentials(typeof(Redacted)).ShouldBeFalse();
        PrintsCredentials(typeof(NotACredential)).ShouldBeFalse();
        PrintsCredentials(typeof(NotARecord)).ShouldBeFalse();
    }

    private static bool HasGeneratedToString(Type type) =>
        !type.IsDefined(typeof(CompilerGeneratedAttribute))
        && type.GetMethod(nameof(ToString), BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, Type.EmptyTypes) is { } toString
        && toString.IsDefined(typeof(CompilerGeneratedAttribute));

    private static bool PrintsCredentials(Type type) =>
        HasGeneratedToString(type)
        && type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string) || p.PropertyType == typeof(byte[]) || p.PropertyType == typeof(char[]))
            .Any(p => CredentialName().IsMatch(p.Name));

    // Password, Passphrase, Secret, Token, PrivateKey, ApiKey, Credential(s), UserInfo, ConnectionString, Url, MongoUrl, ...
    [GeneratedRegex("password|passphrase|secret|token|privatekey|apikey|credential|userinfo|connectionstring|url$", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialName();

    private sealed record Leaky(string Host, string Password);

    private readonly record struct LeakyStruct(string AccessToken);

    private sealed record LeakyUrl(string MongoUrl);

    private sealed record Redacted(string Password)
    {
        public override string ToString() => "Redacted { Password = *** }";
    }

    private sealed record NotACredential(string Host, int Port);

    private sealed class NotARecord(string password)
    {
        public string Password { get; } = password;
    }
}
