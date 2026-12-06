using Kevsoft.MigrateMongo.Tool;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Tool;

public sealed class ScaffoldingTests
{
    [Theory]
    [InlineData("AddEmailIndexToUsers", "AddEmailIndexToUsers")]
    [InlineData("add email-index", "AddEmailIndex")]
    [InlineData("seed_roles", "SeedRoles")]
    [InlineData("1st", null)]
    [InlineData("---", null)]
    public void ToClassName(string input, string? expected) => Scaffolding.ToClassName(input).ShouldBe(expected);

    [Theory]
    [InlineData("AddEmailIndexToUsers", "add-email-index-to-users")]
    [InlineData("SeedV2Roles", "seed-v-2-roles")]
    [InlineData("ImportCSVData", "import-csv-data")]
    [InlineData("Initial", "initial")]
    public void ToKebabCase(string input, string expected) => Scaffolding.ToKebabCase(input).ShouldBe(expected);

    [Fact]
    public void NewId_is_a_14_digit_utc_timestamp() =>
        Scaffolding.NewId(new DateTime(2026, 10, 9, 14, 52, 10, DateTimeKind.Utc)).ShouldBe("20261009145210");

    [Theory]
    [InlineData("MyApp.Migrations", "MyApp.Migrations")]
    [InlineData("my-app.1migrations", "my_app._1migrations")]
    public void ToNamespace(string input, string expected) => Scaffolding.ToNamespace(input).ShouldBe(expected);

    [Theory]
    [InlineData("Shop.Database", "shop.database")]
    [InlineData("My App (db)", "my-app--db")]
    [InlineData("--", "migrations")]
    public void ToPackageName(string input, string expected) => Scaffolding.ToPackageName(input).ShouldBe(expected);

    [Fact]
    public void RenderMigrationTemplate_replaces_the_known_placeholders_only() =>
        Scaffolding.RenderMigrationTemplate(
                "namespace {{namespace}};\n[Migration(\"{{id}}\", \"{{name}}\")]\nclass {{className}} : BaseMigration { string S => $$\"\"\"{{other}}\"\"\"; }",
                "Shop.Migrations", "20261013091500", "AddProducts", "add-products")
            .ShouldBe("namespace Shop.Migrations;\n[Migration(\"20261013091500\", \"add-products\")]\nclass AddProducts : BaseMigration { string S => $$\"\"\"{{other}}\"\"\"; }");

    [Fact]
    public void ProjectFile_references_the_aws_package_at_the_runner_version_when_asked()
    {
        Scaffolding.ProjectFile("net10.0", "1.2.3", "3.5.0").ShouldNotContain("Kevsoft.MigrateMongo.Aws");
        Scaffolding.ProjectFile("net10.0", "1.2.3", "3.5.0", aws: true).ShouldContain("""<PackageReference Include="Kevsoft.MigrateMongo.Aws" Version="1.2.3" />""");
    }

    [Fact]
    public void ConfigFile_shows_an_aws_url_when_asked()
    {
        Scaffolding.ConfigFile(".", "shop").ShouldNotContain("MONGODB-AWS");
        Scaffolding.ConfigFile(".", "shop", aws: true).ShouldContain("authSource=%24external&authMechanism=MONGODB-AWS");
    }

    [Fact]
    public void PackageJson_makes_a_new_package_with_the_tool_typescript_and_the_migrate_scripts() =>
        Scaffolding.PackageJson(null, "shop", "1.2.3", "tsconfig.json", "")
            .ShouldBe("""
                {
                  "name": "shop",
                  "private": true,
                  "type": "module",
                  "scripts": {
                    "migrate:status": "migrate-mongo status",
                    "migrate:up": "migrate-mongo up",
                    "migrate:down": "migrate-mongo down",
                    "typecheck": "tsc -p tsconfig.json"
                  },
                  "devDependencies": {
                    "@kevsoft/migrate-mongo": "^1.2.3",
                    "typescript": "^5.9.0"
                  }
                }

                """.ReplaceLineEndings("\n"));

    [Fact]
    public void PackageJson_passes_a_config_file_with_another_name_to_the_migrate_scripts() =>
        Scaffolding.PackageJson(null, "shop", "1.2.3-beta.1", "jsconfig.json", " --file db.yaml")
            .ShouldBe("""
                {
                  "name": "shop",
                  "private": true,
                  "type": "module",
                  "scripts": {
                    "migrate:status": "migrate-mongo status --file db.yaml",
                    "migrate:up": "migrate-mongo up --file db.yaml",
                    "migrate:down": "migrate-mongo down --file db.yaml",
                    "typecheck": "tsc -p jsconfig.json"
                  },
                  "devDependencies": {
                    "@kevsoft/migrate-mongo": "^1.2.3-beta.1",
                    "typescript": "^5.9.0"
                  }
                }

                """.ReplaceLineEndings("\n"));

    [Theory]
    [InlineData("migrate-mongo.yaml", "")]
    [InlineData("db.prod_1.yaml", " --file db.prod_1.yaml")]
    [InlineData("db config.yaml", " --file \"db config.yaml\"")]
    [InlineData("db&(1);'x'.yaml", " --file \"db&(1);'x'.yaml\"")]
    [InlineData("db$HOME.yaml", null)]
    [InlineData("db%PATH%.yaml", null)]
    [InlineData("db\"x\".yaml", null)]
    [InlineData("db!.yaml", null)]
    [InlineData("db`x`.yaml", null)]
    public void ConfigArgument_quotes_names_the_npm_script_shells_would_split(string fileName, string? expected) =>
        Scaffolding.ConfigArgument(fileName).ShouldBe(expected);

    [Fact]
    public void PackageJson_adds_what_is_missing_to_an_existing_package_and_leaves_the_rest()
    {
        const string existing = "{\r\n  \"name\": \"api\",\r\n  \"version\": \"2.0.0\",\r\n  \"scripts\": {\r\n    \"build\": \"tsc && node dist/index.js\",\r\n    \"typecheck\": \"tsc --noEmit\"\r\n  },\r\n  \"dependencies\": {\r\n    \"typescript\": \"5.8.3\"\r\n  }\r\n}\r\n";

        Scaffolding.PackageJson(existing, "unused", "1.2.3", "tsconfig.json", null)
            .ShouldBe("{\r\n  \"name\": \"api\",\r\n  \"version\": \"2.0.0\",\r\n  \"scripts\": {\r\n    \"build\": \"tsc && node dist/index.js\",\r\n    \"typecheck\": \"tsc --noEmit\"\r\n  },\r\n  \"dependencies\": {\r\n    \"typescript\": \"5.8.3\"\r\n  },\r\n  \"devDependencies\": {\r\n    \"@kevsoft/migrate-mongo\": \"^1.2.3\"\r\n  }\r\n}\r\n");
    }

    [Fact]
    public void PackageJson_leaves_a_package_that_has_everything_alone()
    {
        const string existing = """
            {
              "scripts": { "migrate:status": "x", "migrate:up": "x", "migrate:down": "x", "typecheck": "x" },
              "devDependencies": { "@kevsoft/migrate-mongo": "file:../npm", "typescript": "^6.0.0" }
            }
            """;

        Scaffolding.PackageJson(existing, "unused", "1.2.3", "jsconfig.json", "").ShouldBeNull();
    }

    [Theory]
    [InlineData("[]", "Couldn't read package.json: It isn't a JSON object.")]
    [InlineData("""{ "scripts": [] }""", "Couldn't update package.json: 'scripts' isn't an object.")]
    public void PackageJson_explains_a_package_it_cannot_update(string existing, string message) =>
        Should.Throw<ToolException>(() => Scaffolding.PackageJson(existing, "unused", "1.2.3", "jsconfig.json", ""))
            .Message.ShouldBe(message);

    [Fact]
    public void Script_migration_templates_check_javascript_and_leave_typescript_to_tsc()
    {
        Scaffolding.ScriptMigrationFile(typeScript: false).ShouldStartWith("// @ts-check");
        Scaffolding.MinimalScriptMigrationFile(typeScript: false).ShouldStartWith("// @ts-check");
        Scaffolding.ScriptMigrationFile(typeScript: true).ShouldStartWith("import { defineMigration } from '@kevsoft/migrate-mongo';");
        Scaffolding.MinimalScriptMigrationFile(typeScript: true).ShouldStartWith("import { defineMigration } from '@kevsoft/migrate-mongo';");
    }
}
