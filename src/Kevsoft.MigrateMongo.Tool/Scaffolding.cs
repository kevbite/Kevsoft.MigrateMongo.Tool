using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Scripting;

namespace Kevsoft.MigrateMongo.Tool;

internal static class Scaffolding
{
    public static string ConfigFile(string projectRelativePath, string databaseName, bool aws = false) => $"""
        # Kevsoft.MigrateMongo configuration. See https://github.com/kevbite/Kevsoft.MigrateMongo.Tool
        project: {projectRelativePath}
        mongodb:
        {(aws ? AwsUrlComment : "")}  url: ${"{"}MONGODB_URL{"}"}
          databaseName: {databaseName}
        stateCollection: _migrations
        lockTtl: 300
        lockWaitTimeout: 60
        onChecksumMismatch: fail   # fail | warn | ignore
        transaction: auto          # auto | always | never
        # environments:
        #   prod:
        #     mongodb:
        #       url: ${"{"}PROD_MONGODB_URL{"}"}

        """;

    private const string AwsUrlComment = """
          # AWS IAM auth, e.g. mongodb+srv://cluster0.xxxxx.mongodb.net/?authSource=%24external&authMechanism=MONGODB-AWS
          # Credentials come from the standard AWS sources: AWS_* environment variables, web identity, ECS/EC2 roles.

        """;

    public static string ProjectFile(string targetFramework, string runnerVersion, string driverVersion, bool aws = false) => $"""
        <Project Sdk="Microsoft.NET.Sdk">

          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>{targetFramework}</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>

          <ItemGroup>
            <PackageReference Include="Kevsoft.MigrateMongo.Runner" Version="{runnerVersion}" />
        {(aws ? AwsPackageReference(runnerVersion, driverVersion) : "")}    <PackageReference Include="MongoDB.Driver" Version="{driverVersion}" />
          </ItemGroup>

        </Project>

        """;

    private static string AwsPackageReference(string runnerVersion, string driverVersion) => $"""
            <PackageReference Include="Kevsoft.MigrateMongo.Aws" Version="{runnerVersion}" />
            <PackageReference Include="MongoDB.Driver.Authentication.AWS" Version="{driverVersion}" />

        """;

    public const string ProgramFile = """
        using Kevsoft.MigrateMongo;

        return await MigrateMongoRunner.RunAsync(args);

        """;

    public const string EditorConfigFile = """
        # Ctrl+C and SIGTERM stop a running migration through its CancellationToken,
        # so warn when a method that takes one isn't passed it.
        [*.cs]
        dotnet_diagnostic.CA2016.severity = warning

        """;

    public static string MigrationFile(string @namespace, string id, string className, string name) => $$"""
        using Kevsoft.MigrateMongo;
        using MongoDB.Bson;
        using MongoDB.Driver;

        namespace {{@namespace}};

        [Migration("{{id}}", "{{name}}")]
        public sealed class {{className}} : IMigration
        {
            public Task UpAsync(MigrationContext context, CancellationToken cancellationToken)
            {
                // Make this method async, then track collections so each operation is recorded with the migration:
                //
                // var orders = context.Track(context.Database.GetCollection<BsonDocument>("orders"));
                // var result = await orders.UpdateManyAsync(
                //     Builders<BsonDocument>.Filter.Eq("status", "pending"),
                //     Builders<BsonDocument>.Update.Set("status", "open"),
                //     cancellationToken: cancellationToken);
                //
                // Record anything else worth keeping:
                //
                // context.Results.Set("reopened", result.ModifiedCount);
                // context.Results.Note("Orders without a customer were skipped.", NoteLevel.Warning);
                //
                // See what ran with `migrate-mongo show {{id}}`.
                throw new NotImplementedException();
            }

            public Task DownAsync(MigrationContext context, CancellationToken cancellationToken)
            {
                // Undo UpAsync. Tracked operations and results here are recorded against the rollback.
                throw new NotImplementedException();
            }
        }

        """;

    public static string MinimalMigrationFile(string @namespace, string id, string className, string name) => $$"""
        using Kevsoft.MigrateMongo;
        using MongoDB.Bson;
        using MongoDB.Driver;

        namespace {{@namespace}};

        [Migration("{{id}}", "{{name}}")]
        public sealed class {{className}} : IMigration
        {
            public Task UpAsync(MigrationContext context, CancellationToken cancellationToken)
            {
                throw new NotImplementedException();
            }

            public Task DownAsync(MigrationContext context, CancellationToken cancellationToken)
            {
                throw new NotImplementedException();
            }
        }

        """;

    /// <summary>Renders a user's <c>migrationTemplate</c>. Anything other than the known placeholders is left untouched.</summary>
    public static string RenderMigrationTemplate(string template, string @namespace, string id, string className, string name) =>
        template
            .Replace("{{namespace}}", @namespace, StringComparison.Ordinal)
            .Replace("{{id}}", id, StringComparison.Ordinal)
            .Replace("{{className}}", className, StringComparison.Ordinal)
            .Replace("{{name}}", name, StringComparison.Ordinal);

    /// <summary>Renders a JavaScript or TypeScript <c>migrationTemplate</c>, which has no namespace.</summary>
    public static string RenderScriptMigrationTemplate(string template, string id, string className, string name) =>
        template
            .Replace("{{id}}", id, StringComparison.Ordinal)
            .Replace("{{className}}", className, StringComparison.Ordinal)
            .Replace("{{name}}", name, StringComparison.Ordinal);

    /// <summary>Turns user input such as <c>add email-index</c> into a C# class name (<c>AddEmailIndex</c>).</summary>
    public static string? ToClassName(string input)
    {
        var builder = new StringBuilder();
        var upperNext = true;
        foreach (var c in input)
        {
            if (char.IsLetterOrDigit(c) && c < 128)
            {
                builder.Append(upperNext ? char.ToUpperInvariant(c) : c);
                upperNext = false;
            }
            else
            {
                upperNext = true;
            }
        }

        return builder.Length > 0 && char.IsLetter(builder[0]) ? builder.ToString() : null;
    }

    /// <summary><c>AddEmailIndexToUsers</c> → <c>add-email-index-to-users</c>.</summary>
    public static string ToKebabCase(string className)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < className.Length; i++)
        {
            var c = className[i];
            var startsWord = i > 0 && char.IsUpper(c) &&
                             (!char.IsUpper(className[i - 1]) || (i + 1 < className.Length && char.IsLower(className[i + 1])));
            var startsNumber = i > 0 && char.IsDigit(c) && !char.IsDigit(className[i - 1]);
            if (startsWord || startsNumber)
            {
                builder.Append('-');
            }

            builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }

    public static string NewId(DateTime utcNow) => utcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    /// <summary>A namespace-safe version of a project name (e.g. <c>My-App.Migrations</c> → <c>My_App.Migrations</c>).</summary>
    public static string ToNamespace(string projectName)
    {
        var parts = projectName.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(part =>
        {
            var cleaned = new string(part.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray());
            return char.IsDigit(cleaned[0]) ? "_" + cleaned : cleaned;
        });
        return string.Join('.', parts);
    }

    public static string ScriptConfigFile(string scriptsRelativePath, string databaseName) => $"""
        # Kevsoft.MigrateMongo configuration. See https://github.com/kevbite/Kevsoft.MigrateMongo.Tool
        scripts: {scriptsRelativePath}   # holds migrations/ and collections/
        mongodb:
          url: ${"{"}MONGODB_URL{"}"}
          databaseName: {databaseName}
        stateCollection: _migrations
        lockTtl: 300
        lockWaitTimeout: 60
        onChecksumMismatch: fail   # fail | warn | ignore
        transaction: auto          # auto | always | never
        # environments:
        #   prod:
        #     mongodb:
        #       url: ${"{"}PROD_MONGODB_URL{"}"}

        """;

    public static string ScriptMigrationFile(bool typeScript) => WithoutTsCheck(typeScript, """
        // @ts-check
        import { defineMigration } from '@kevsoft/migrate-mongo';

        export default defineMigration({
          async up(db, context) {
            // Every write is recorded in the migration's history; `migrate-mongo show <id>` lists them.
            // const result = await db.collection('users').updateMany({ email: { $exists: false } }, { $set: { email: null } });
            // context.results.set('backfilled', result.modifiedCount);
            throw new Error('Not implemented yet.');
          },

          async down(db, context) {
            throw new Error('Not implemented yet.');
          },
        });

        """);

    public static string MinimalScriptMigrationFile(bool typeScript) => WithoutTsCheck(typeScript, """
        // @ts-check
        import { defineMigration } from '@kevsoft/migrate-mongo';

        export default defineMigration({
          async up(db, context) {
            throw new Error('Not implemented yet.');
          },

          async down(db, context) {
            throw new Error('Not implemented yet.');
          },
        });

        """);

    /// <summary>TypeScript files are always type checked, so they don't need the <c>// @ts-check</c> line.</summary>
    private static string WithoutTsCheck(bool typeScript, string template) =>
        typeScript ? template[(template.IndexOf('\n') + 1)..] : template;

    /// <summary>
    /// Type checks JavaScript migrations against the types in the <c>@kevsoft/migrate-mongo</c> package. TypeScript files
    /// are checked too, with the same limits as <see cref="TsConfigFile"/>, as a project can mix the two.
    /// </summary>
    public static string JsConfigFile => """
        {
          "compilerOptions": {
            "allowJs": true,
            "checkJs": true,
            "noEmit": true,
            "strict": true,
            "noImplicitAny": false,
            "erasableSyntaxOnly": true,
            "verbatimModuleSyntax": true,
            "allowImportingTsExtensions": true,
            "module": "preserve",
            "moduleResolution": "bundler",
            "target": "es2022",
            "lib": ["es2022"],
            "types": ["@kevsoft/migrate-mongo/globals"]
          },
          "include": ["migrations/**/*.js", "migrations/**/*.ts", "migrations/**/*.mts", "collections/**/*.js", "collections/**/*.ts", "collections/**/*.mts"]
        }

        """;

    /// <summary>
    /// Type checks TypeScript migrations, allowing only the TypeScript that the tool runs: types that can be erased
    /// (<c>erasableSyntaxOnly</c>) and imports with their <c>.ts</c> extension. JavaScript files are checked too, as a
    /// project can mix the two.
    /// </summary>
    public static string TsConfigFile => """
        {
          "compilerOptions": {
            "allowJs": true,
            "checkJs": true,
            "noEmit": true,
            "strict": true,
            "erasableSyntaxOnly": true,
            "verbatimModuleSyntax": true,
            "allowImportingTsExtensions": true,
            "module": "preserve",
            "moduleResolution": "bundler",
            "target": "es2022",
            "lib": ["es2022"],
            "types": ["@kevsoft/migrate-mongo/globals"]
          },
          "include": ["migrations/**/*.js", "migrations/**/*.ts", "migrations/**/*.mts", "collections/**/*.js", "collections/**/*.ts", "collections/**/*.mts"]
        }

        """;

    public const string TypeScriptVersion = "^5.9.0";

    /// <summary>
    /// The <c> --file</c> argument for the npm scripts, which npm runs with sh, or cmd on Windows. Plain names go as they
    /// are and others in double quotes, which both shells take literally unless the name has a character either one
    /// treats specially inside them; then there's no safe way to write it, so it's null and the scripts are left out.
    /// </summary>
    public static string? ConfigArgument(string fileName)
    {
        if (fileName == ConfigLoader.DefaultFileName)
        {
            return "";
        }

        if (fileName.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
        {
            return $" --file {fileName}";
        }

        return fileName.Any(c => c is '"' or '$' or '`' or '\\' or '%' or '!' || char.IsControl(c)) ? null : $" --file \"{fileName}\"";
    }

    /// <summary>
    /// The package.json for a scripts folder: <paramref name="existing"/> with anything missing added, or a new one.
    /// Keys that are already there are left as they are. Returns null when there's nothing to add.
    /// </summary>
    /// <param name="existing">The current package.json, or null if there isn't one.</param>
    /// <param name="name">The package name for a new package.json.</param>
    /// <param name="toolVersion">The version of <c>@kevsoft/migrate-mongo</c> to depend on.</param>
    /// <param name="typeCheckConfig">jsconfig.json or tsconfig.json.</param>
    /// <param name="configArgument">
    /// How the npm scripts find the config file (<see cref="ConfigArgument"/>), or null to leave out the <c>migrate:*</c>
    /// scripts because the config isn't next to package.json or its name can't be passed safely.
    /// </param>
    public static string? PackageJson(string? existing, string name, string toolVersion, string typeCheckConfig, string? configArgument)
    {
        JsonObject package;
        if (existing is null)
        {
            package = new JsonObject { ["name"] = name, ["private"] = true, ["type"] = "module" };
        }
        else
        {
            try
            {
                package = JsonNode.Parse(existing) as JsonObject ?? throw new JsonException("It isn't a JSON object.");
            }
            catch (JsonException e)
            {
                throw new ToolException(ExitCodes.Failure, $"Couldn't read package.json: {e.Message}");
            }
        }

        var changed = existing is null;
        var scripts = Section(package, "scripts");
        if (configArgument is not null)
        {
            changed |= Add(scripts, "migrate:status", "migrate-mongo status" + configArgument);
            changed |= Add(scripts, "migrate:up", "migrate-mongo up" + configArgument);
            changed |= Add(scripts, "migrate:down", "migrate-mongo down" + configArgument);
        }

        changed |= Add(scripts, "typecheck", $"tsc -p {typeCheckConfig}");

        var devDependencies = Section(package, "devDependencies");
        foreach (var (dependency, version) in new[] { (ScriptModule.Name, "^" + toolVersion), ("typescript", TypeScriptVersion) })
        {
            if (package["dependencies"] is not JsonObject dependencies || !dependencies.ContainsKey(dependency))
            {
                changed |= Add(devDependencies, dependency, version);
            }
        }

        if (!changed)
        {
            return null;
        }

        var newLine = existing?.Contains("\r\n", StringComparison.Ordinal) == true ? "\r\n" : "\n";
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            IndentSize = 2,
            NewLine = newLine,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            package.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + newLine;

        static JsonObject Section(JsonObject package, string key)
        {
            if (package[key] is JsonObject section)
            {
                return section;
            }

            if (package.ContainsKey(key))
            {
                throw new ToolException(ExitCodes.Failure, $"Couldn't update package.json: '{key}' isn't an object.");
            }

            section = new JsonObject();
            package[key] = section;
            return section;
        }

        static bool Add(JsonObject section, string key, string value)
        {
            if (section.ContainsKey(key))
            {
                return false;
            }

            section[key] = value;
            return true;
        }
    }

    /// <summary>A lower-case npm package name made from a directory name.</summary>
    public static string ToPackageName(string directoryName)
    {
        var cleaned = new string(directoryName.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray()).Trim('-', '.', '_');
        return cleaned.Length > 0 ? cleaned : "migrations";
    }
}
