// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text.Json;
using Bicep.Core.Configuration;
using Bicep.Core.Dependencies;
using Bicep.Core.UnitTests.Utils;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Bicep.Cli.IntegrationTests;

[TestClass]
public class DependencyCommandTests : TestBase
{
    [TestMethod]
    public async Task Outdated_JsonFormat_AvmProject_EmitsSchemaVersion1Contract()
    {
        var root = FileHelper.SaveResultFiles(
            TestContext,
            [
                new("bicepconfig.json", """
                {
                  "bicep": {
                    "version": "0.33.1"
                  },
                  "moduleAliases": {
                    "br": {
                      "public": {
                        "registry": "mcr.microsoft.com",
                        "modulePath": "bicep"
                      }
                    }
                  },
                  "extensions": {
                    "msGraph": "br:mcr.microsoft.com/bicep/extensions/microsoftgraph/v1.0:0.1.8-preview"
                  }
                }
                """),
                new("main.bicep", """
                extension msGraph

                module stg 'br/public:avm/res/storage/storage-account:0.14.0' = {
                  name: 'stg'
                }

                module kv 'modules/kv.bicep' = {
                  name: 'kv'
                }
                """),
                new("modules/kv.bicep", """
                module kvMod 'br:mcr.microsoft.com/bicep/avm/res/key-vault/vault:0.9.0' = {
                  name: 'kvMod'
                }
                """),
            ]);

        var publishedAt = new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.Zero);
        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] =
            [
                new("0.14.0", publishedAt),
                new("0.14.3", publishedAt.AddDays(10)),
            ],
            ["mcr.microsoft.com/bicep/avm/res/key-vault/vault"] =
            [
                new("0.9.0"),
                new("0.11.0"),
            ],
            ["mcr.microsoft.com/bicep/extensions/microsoftgraph/v1.0"] =
            [
                new("0.1.8-preview"),
                new("0.2.0-preview"),
            ],
        });
        var cliProvider = CreateCliProvider(["0.33.1", "0.34.44"]);

        var result = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "outdated",
            Path.Combine(root, "main.bicep"),
            "--format",
            "json");

        result.ExitCode.Should().Be(0, $"stderr was: {result.Stderr}");
        result.Stderr.Should().BeEmpty();

        using var doc = JsonDocument.Parse(result.Stdout);
        var json = doc.RootElement;
        json.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        json.GetProperty("errors").GetArrayLength().Should().Be(0);

        // All 5 fields must always be present on `bicep`
        var bicep = json.GetProperty("bicep");
        bicep.TryGetProperty("running", out _).Should().BeTrue();
        bicep.TryGetProperty("constraints", out var constraints).Should().BeTrue();
        bicep.TryGetProperty("satisfied", out _).Should().BeTrue();
        bicep.TryGetProperty("resolved", out var resolved).Should().BeTrue();
        bicep.TryGetProperty("downloadUrl", out _).Should().BeTrue();
        constraints.GetArrayLength().Should().Be(1);
        constraints[0].GetProperty("constraint").GetString().Should().Be("0.33.1");
        constraints[0].GetProperty("declaredIn").EnumerateArray().Select(e => e.GetString()).Should().ContainSingle(p => p!.EndsWith("bicepconfig.json", StringComparison.Ordinal));
        resolved.GetString().Should().Be("0.33.1");

        var deps = json.GetProperty("dependencies");
        deps.GetArrayLength().Should().Be(4);

        var stgDep = deps.EnumerateArray().Single(d => d.GetProperty("name").GetString() == "br:mcr.microsoft.com/bicep/avm/res/storage/storage-account");
        stgDep.GetProperty("kind").GetString().Should().Be("artifacts");
        stgDep.GetProperty("type").GetString().Should().Be("module");
        stgDep.GetProperty("versions")[0].GetProperty("publishedAt").GetString().Should().Be("2026-02-01T12:00:00Z");

        var cliDep = deps.EnumerateArray().Single(d => d.GetProperty("kind").GetString() == "cli");
        cliDep.GetProperty("name").GetString().Should().Be("bicep");
        cliDep.TryGetProperty("type", out _).Should().BeFalse();
    }

    [TestMethod]
    public async Task Outdated_HumanFormat_AppliesPrereleasePolicyAndGroupsTables()
    {
        var root = FileHelper.SaveResultFiles(
            TestContext,
            [
                new("bicepconfig.json", """
                {
                  "bicep": {
                    "version": "0.33.1"
                  }
                }
                """),
                new("main.bicep", """
                module stableMod 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.14.0' = {
                  name: 'stg'
                }

                module preMod 'br:mcr.microsoft.com/bicep/avm/res/key-vault/vault:0.10.0-alpha.1' = {
                  name: 'kv'
                }
                """),
            ]);

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            // Stable current (0.14.0) should skip 0.15.0-beta.1 and pick 0.14.3
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] =
            [
                new("0.14.0"),
                new("0.14.3"),
                new("0.15.0-beta.1"),
            ],
            // Prerelease current (0.10.0-alpha.1) should see newer prerelease 0.10.0-beta.2
            ["mcr.microsoft.com/bicep/avm/res/key-vault/vault"] =
            [
                new("0.10.0-alpha.1"),
                new("0.10.0-beta.2"),
            ],
        });
        var cliProvider = CreateCliProvider(["0.33.1", "0.34.44"]);

        var result = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "outdated",
            Path.Combine(root, "main.bicep"));

        result.ExitCode.Should().Be(0, $"stderr was: {result.Stderr}");
        result.Stdout.Should().Contain("Artifacts");
        result.Stdout.Should().Contain("Bicep CLI");
        result.Stdout.Should().Contain("main.bicep:1");
        result.Stdout.Should().Contain("bicepconfig.json:3");
        result.Stdout.Should().Contain("br:mcr.microsoft.com/bicep/avm/res/storage/storage-account");
        result.Stdout.Should().Contain("0.14.3");
        result.Stdout.Should().NotContain("0.15.0-beta.1");
        result.Stdout.Should().Contain("0.10.0-beta.2");
        result.Stdout.Should().Contain("0.34.44");
    }

    [TestMethod]
    public async Task Outdated_HumanFormat_WhenAllUpToDate_PrintsNoNewerVersionsFound()
    {
        var root = FileHelper.SaveResultFiles(
            TestContext,
            [
                new("main.bicep", """
                module stg 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.14.3' = {
                  name: 'stg'
                }
                """),
            ]);

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] = [new("0.14.3")],
        });
        var cliProvider = CreateCliProvider(["0.34.44"]);

        var result = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "outdated",
            Path.Combine(root, "main.bicep"));

        result.ExitCode.Should().Be(0);
        result.Stdout.Trim().Should().Be("No newer versions found.");
    }

    [TestMethod]
    public async Task Outdated_RepeatablePatternAndKindFilter_WorksEndToEnd()
    {
        var root = FileHelper.SaveResultFiles(
            TestContext,
            [
                new("bicepconfig.json", """
                {
                  "bicep": {
                    "version": "0.33.1"
                  }
                }
                """),
                new("infra/a.bicep", """
                module stg 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.14.0' = {
                  name: 'stg'
                }
                """),
                new("apps/b.bicep", """
                module kv 'br:mcr.microsoft.com/bicep/avm/res/key-vault/vault:0.9.0' = {
                  name: 'kv'
                }
                """),
            ]);

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] = [new("0.14.0"), new("0.14.3")],
            ["mcr.microsoft.com/bicep/avm/res/key-vault/vault"] = [new("0.9.0"), new("0.11.0")],
        });
        var cliProvider = CreateCliProvider(["0.33.1", "0.34.44"]);

        var result = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "outdated",
            "--pattern",
            Path.Combine(root, "infra", "*.bicep"),
            "--pattern",
            Path.Combine(root, "apps", "*.bicep"),
            "--kind",
            "artifacts",
            "--format",
            "json");

        result.ExitCode.Should().Be(0, $"stderr was: {result.Stderr}");
        using var doc = JsonDocument.Parse(result.Stdout);
        var deps = doc.RootElement.GetProperty("dependencies");
        deps.GetArrayLength().Should().Be(2);
        deps.EnumerateArray().All(d => d.GetProperty("kind").GetString() == "artifacts").Should().BeTrue();
    }

    [TestMethod]
    public async Task Outdated_InvalidInputsInJsonMode_AlwaysEmitValidSchemaVersion1Json()
    {
        var root = FileHelper.SaveResultFiles(
            TestContext,
            [new("main.bicep", "param p string = 'ok'")]);

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>());
        var cliProvider = CreateCliProvider([]);

        // Both <file> and --pattern
        var bothResult = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "outdated",
            Path.Combine(root, "main.bicep"),
            "--pattern",
            Path.Combine(root, "*.bicep"),
            "--format",
            "json");

        bothResult.ExitCode.Should().Be(1);
        bothResult.Stderr.Should().Contain(DependencyErrorCodes.InvalidInput);
        using (var doc = JsonDocument.Parse(bothResult.Stdout))
        {
            doc.RootElement.GetProperty("schemaVersion").GetInt32().Should().Be(1);
            doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString().Should().Be(DependencyErrorCodes.InvalidInput);
        }

        // Empty --pattern match
        var emptyPatternResult = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "outdated",
            "--pattern",
            Path.Combine(root, "*.doesnotexist"),
            "--format",
            "json");

        emptyPatternResult.ExitCode.Should().Be(1);
        using (var doc = JsonDocument.Parse(emptyPatternResult.Stdout))
        {
            doc.RootElement.GetProperty("schemaVersion").GetInt32().Should().Be(1);
            doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString().Should().Be(DependencyErrorCodes.InvalidInput);
        }

        // Missing --config file
        var missingConfigResult = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "outdated",
            Path.Combine(root, "main.bicep"),
            "--config",
            Path.Combine(root, "missing-bicepconfig.json"),
            "--format",
            "json");

        missingConfigResult.ExitCode.Should().Be(1);
        using (var doc = JsonDocument.Parse(missingConfigResult.Stdout))
        {
            doc.RootElement.GetProperty("schemaVersion").GetInt32().Should().Be(1);
            doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString().Should().Be(DependencyErrorCodes.ConfigReadFailed);
        }
    }

    [TestMethod]
    public async Task Update_FileAndPatternModes_UpdatesInPlaceAndEmitsHumanAndJson()
    {
        var root = FileHelper.SaveResultFiles(
            TestContext,
            [
                new("bicepconfig.json", """
                {
                  // Keep this comment
                  "bicep": {
                    "version": "0.33.1"
                  },
                  "moduleAliases": {
                    "br": {
                      "public": {
                        "registry": "mcr.microsoft.com",
                        "modulePath": "bicep"
                      }
                    }
                  }
                }
                """),
                new("main.bicep", """
                module stg 'br/public:avm/res/storage/storage-account:0.14.0' = {
                  name: 'stg'
                }
                """),
            ]);

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] = [new("0.14.0"), new("0.14.3")],
        });
        var cliProvider = CreateCliProvider(["0.33.1", "0.34.44"]);

        // 1. Update module using <file> <dependency> in human mode
        var modResult = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "update",
            Path.Combine(root, "main.bicep"),
            "br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.14.3");

        modResult.ExitCode.Should().Be(0, $"stderr was: {modResult.Stderr}");
        modResult.Stdout.Should().Contain("Updated br:mcr.microsoft.com/bicep/avm/res/storage/storage-account 0.14.0 -> 0.14.3 in ");
        File.ReadAllText(Path.Combine(root, "main.bicep")).Should().Contain("'br/public:avm/res/storage/storage-account:0.14.3'");

        // 2. Update CLI pin using --pattern <glob> <dependency> in json mode
        var cliResult = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "update",
            "--pattern",
            Path.Combine(root, "*.bicep"),
            "bicep@0.34.44",
            "--format",
            "json");

        cliResult.ExitCode.Should().Be(0, $"stderr was: {cliResult.Stderr}");
        using var doc = JsonDocument.Parse(cliResult.Stdout);
        doc.RootElement.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("errors").GetArrayLength().Should().Be(0);
        doc.RootElement.GetProperty("changedFiles").GetArrayLength().Should().Be(1);

        var updatedConfig = File.ReadAllText(Path.Combine(root, "bicepconfig.json"));
        updatedConfig.Should().Contain("// Keep this comment");
        updatedConfig.Should().Contain("\"version\": \"0.34.44\"");
    }

    [TestMethod]
    public async Task Update_WithFromOption_OnlyUpdatesMatchingVersion()
    {
        var root = FileHelper.SaveResultFiles(
            TestContext,
            [
                new("main.bicep", """
                module stg1 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.0' = {
                  name: 'stg1'
                }

                module stg2 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.1' = {
                  name: 'stg2'
                }
                """),
            ]);

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] = [new("0.6.0"), new("0.6.1"), new("0.14.3")],
        });
        var cliProvider = CreateCliProvider([]);

        var result = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "update",
            Path.Combine(root, "main.bicep"),
            "br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.14.3",
            "--from",
            "0.6.0",
            "--format",
            "json");

        result.ExitCode.Should().Be(0, $"stderr was: {result.Stderr}");
        var content = File.ReadAllText(Path.Combine(root, "main.bicep"));
        content.Should().Contain("storage-account:0.14.3");
        content.Should().Contain("storage-account:0.6.1");
    }

    [TestMethod]
    public async Task Update_UnknownVersionInJsonMode_WritesNothingAndReturnsError()
    {
        var original = """
            module stg 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.14.0' = {
              name: 'stg'
            }
            """;
        var root = FileHelper.SaveResultFiles(
            TestContext,
            [new("main.bicep", original)]);

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] = [new("0.14.0"), new("0.14.3")],
        });
        var cliProvider = CreateCliProvider([]);

        var result = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "update",
            Path.Combine(root, "main.bicep"),
            "br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:9.9.9",
            "--format",
            "json");

        result.ExitCode.Should().Be(1);
        result.Stderr.Should().Contain(DependencyErrorCodes.TargetVersionNotFound);
        using var doc = JsonDocument.Parse(result.Stdout);
        doc.RootElement.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("changedFiles").GetArrayLength().Should().Be(0);
        doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString().Should().Be(DependencyErrorCodes.TargetVersionNotFound);
        File.ReadAllText(Path.Combine(root, "main.bicep")).Should().Be(original);
    }

    [TestMethod]
    public async Task Outdated_NonBicepEntrypoint_ReturnsInvalidInput()
    {
        var root = FileHelper.SaveResultFiles(
            TestContext,
            [new("README.md", "# readme")]);

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>());
        var cliProvider = CreateCliProvider([]);

        var result = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "outdated",
            Path.Combine(root, "README.md"),
            "--format",
            "json");

        result.ExitCode.Should().Be(1);
        result.Stderr.Should().Contain(DependencyErrorCodes.InvalidInput);
        using var doc = JsonDocument.Parse(result.Stdout);
        doc.RootElement.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString().Should().Be(DependencyErrorCodes.InvalidInput);
    }

    [TestMethod]
    public async Task Outdated_BareExcludeOrPatternOption_FailsClosed()
    {
        var root = FileHelper.SaveResultFiles(
            TestContext,
            [new("main.bicep", "param p string = 'ok'")]);

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>());
        var cliProvider = CreateCliProvider([]);

        var bareExcludeResult = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "outdated",
            Path.Combine(root, "main.bicep"),
            "--exclude");

        bareExcludeResult.ExitCode.Should().NotBe(0);

        var barePatternResult = await Bicep(
            services => RegisterMockProviders(services, artifactProvider.Object, cliProvider.Object),
            "dependency",
            "outdated",
            "--pattern");

        barePatternResult.ExitCode.Should().NotBe(0);
    }

    private static void RegisterMockProviders(
        IServiceCollection services,
        IArtifactVersionProvider artifactProvider,
        ICliReleaseProvider cliProvider)
    {
        services.AddSingleton(artifactProvider);
        services.AddSingleton(cliProvider);
    }

    private static Mock<IArtifactVersionProvider> CreateArtifactProvider(
        IReadOnlyDictionary<string, ImmutableArray<ArtifactVersionInfo>> versionsByKey)
    {
        var mock = new Mock<IArtifactVersionProvider>(MockBehavior.Strict);
        mock.Setup(p => p.ListVersionsAsync(
                It.IsAny<IBicepCloudConfiguration>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .ReturnsAsync((IBicepCloudConfiguration _, string registry, string repository, bool _, string? _, CancellationToken _, bool _) =>
            {
                var key = $"{registry}/{repository}";
                return versionsByKey.TryGetValue(key, out var versions)
                    ? new ArtifactVersionLookupResult(versions)
                    : new ArtifactVersionLookupResult([], new DependencyError(DependencyErrorCodes.RegistryLookupFailed, $"No versions mocked for {key}"));
            });
        return mock;
    }

    private static Mock<ICliReleaseProvider> CreateCliProvider(ImmutableArray<string> versions)
    {
        var mock = new Mock<ICliReleaseProvider>(MockBehavior.Strict);
        mock.Setup(p => p.ListReleasesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CliReleaseLookupResult([.. versions.Select(v => new CliReleaseInfo(v))]));
        mock.Setup(p => p.ReleaseExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string version, CancellationToken _) => versions.Contains(version, StringComparer.Ordinal));
        mock.Setup(p => p.GetDownloadUrl(It.IsAny<string>()))
            .Returns((string version) => $"https://downloads.bicep.azure.com/v{version}/bicep");
        return mock;
    }
}
