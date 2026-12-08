// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Bicep.Core.Configuration;
using Bicep.Core.Dependencies;
using Bicep.Core.UnitTests.Mock;
using Bicep.Core.UnitTests.Utils;
using Bicep.IO.Abstraction;
using Bicep.IO.InMemory;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Bicep.Core.UnitTests.Dependencies;

[TestClass]
public class DependencyUpdateServiceTests
{
    private static readonly IOUri RepoRoot = IOUri.FromFilePath("/repo/");

    [TestMethod]
    public async Task UpdateAsync_ArtifactAcrossMultipleFiles_PreservesOriginalSpellingCommentsAndLineEndings_AndSkipsAlreadyNewer()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/bicepconfig.json"] = """
                {
                  "moduleAliases": {
                    "br": {
                      "public": {
                        "registry": "mcr.microsoft.com",
                        "modulePath": "bicep"
                      }
                    }
                  }
                }
                """,
            ["/repo/main.bicep"] =
                "// Header comment\r\n" +
                "module stgAlias 'br/public:avm/res/storage/storage-account:0.6.0' = {\r\n" +
                "  name: 'stg1'\r\n" +
                "}\r\n" +
                "module stgFull 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.1' = {\r\n" +
                "  name: 'stg2'\r\n" +
                "}\r\n" +
                "module stgAlreadyNewer 'br/public:avm/res/storage/storage-account:0.15.0' = {\r\n" +
                "  name: 'stg3'\r\n" +
                "}\r\n",
            ["/repo/main.bicepparam"] = """
                using 'br/public:avm/res/storage/storage-account:0.6.0'
                """,
        };

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] =
            [
                new("0.6.0"), new("0.6.1"), new("0.14.3"), new("0.15.0"),
            ],
        });
        var cliProvider = CreateCliProvider(["0.33.1"]);

        var (service, fileExplorer) = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep"), IOUri.FromFilePath("/repo/main.bicepparam")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "br/public:avm/res/storage/storage-account:0.14.3",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        result.Errors.Should().BeEmpty();
        result.ChangedFiles.Should().Equal("main.bicep", "main.bicepparam");
        result.Changes.Should().HaveCount(3);

        var updatedMain = fileExplorer.GetFile(IOUri.FromFilePath("/repo/main.bicep")).ReadAllText();
        updatedMain.Should().Contain("// Header comment\r\n");
        updatedMain.Should().Contain("'br/public:avm/res/storage/storage-account:0.14.3'");
        updatedMain.Should().Contain("'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.14.3'");
        // Already newer occurrence must be left untouched.
        updatedMain.Should().Contain("'br/public:avm/res/storage/storage-account:0.15.0'");

        var updatedParam = fileExplorer.GetFile(IOUri.FromFilePath("/repo/main.bicepparam")).ReadAllText();
        updatedParam.Should().Contain("'br/public:avm/res/storage/storage-account:0.14.3'");
    }

    [TestMethod]
    public async Task UpdateAsync_WithFromFilter_OnlyUpdatesExactMatchingCurrentVersion()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/main.bicep"] = """
                module stg1 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.0' = {
                  name: 'stg1'
                }
                module stg2 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.1' = {
                  name: 'stg2'
                }
                """,
        };

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] = [new("0.6.0"), new("0.6.1"), new("0.14.3")],
        });
        var cliProvider = CreateCliProvider(["0.33.1"]);

        var (service, fileExplorer) = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.14.3",
                FromVersion: "0.6.0",
                ExcludePatterns: []),
            CancellationToken.None);

        result.Errors.Should().BeEmpty();
        result.ChangedFiles.Should().Equal("main.bicep");
        result.Changes.Should().ContainSingle(c => c.OldVersion == "0.6.0" && c.NewVersion == "0.14.3");

        var updatedMain = fileExplorer.GetFile(IOUri.FromFilePath("/repo/main.bicep")).ReadAllText();
        updatedMain.Should().Contain("storage-account:0.14.3");
        updatedMain.Should().Contain("storage-account:0.6.1");
    }

    [TestMethod]
    public async Task UpdateAsync_BicepConfigExtensionAndCliPin_PreservesJsoncComments()
    {
        var originalConfig = """
            {
              // Pin CLI and Graph extension
              "bicep": {
                "version": "0.33.1"
              },
              "extensions": {
                "microsoftGraphV1": "br:mcr.microsoft.com/bicep/extensions/microsoftgraph/v1.0:0.1.8-preview"
              },
              "implicitExtensions": [
                "microsoftGraphV1"
              ]
            }
            """;
        var files = new Dictionary<string, string>
        {
            ["/repo/bicepconfig.json"] = originalConfig,
            ["/repo/main.bicep"] = "param p string = 'ok'",
        };

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/extensions/microsoftgraph/v1.0"] = [new("0.1.8-preview"), new("0.2.0-preview")],
        });
        var cliProvider = CreateCliProvider(["0.33.1", "0.34.44"]);

        var (service, fileExplorer) = CreateService(files, artifactProvider.Object, cliProvider.Object);

        var extResult = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "br:mcr.microsoft.com/bicep/extensions/microsoftgraph/v1.0:0.2.0-preview",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        extResult.Errors.Should().BeEmpty();
        extResult.ChangedFiles.Should().Equal("bicepconfig.json");

        var cliResult = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "bicep@0.34.44",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        cliResult.Errors.Should().BeEmpty();
        cliResult.ChangedFiles.Should().Equal("bicepconfig.json");

        var updatedConfig = fileExplorer.GetFile(IOUri.FromFilePath("/repo/bicepconfig.json")).ReadAllText();
        updatedConfig.Should().Contain("// Pin CLI and Graph extension");
        updatedConfig.Should().Contain("\"version\": \"0.34.44\"");
        updatedConfig.Should().Contain("\"microsoftGraphV1\": \"br:mcr.microsoft.com/bicep/extensions/microsoftgraph/v1.0:0.2.0-preview\"");
    }

    [TestMethod]
    public async Task UpdateAsync_TargetVersionNotFound_WritesNothing()
    {
        var originalMain = """
            module stg 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.0' = {
              name: 'stg'
            }
            """;
        var files = new Dictionary<string, string> { ["/repo/main.bicep"] = originalMain };

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] = [new("0.6.0"), new("0.7.0")],
        });
        var cliProvider = CreateCliProvider(["0.33.1"]);

        var (service, fileExplorer) = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "mcr.microsoft.com/bicep/avm/res/storage/storage-account:9.9.9",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        result.ChangedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.TargetVersionNotFound);
        fileExplorer.GetFile(IOUri.FromFilePath("/repo/main.bicep")).ReadAllText().Should().Be(originalMain);
    }

    [TestMethod]
    public async Task UpdateAsync_NonComparableTargetTag_ReturnsNonComparableTag_AndWritesNothing()
    {
        var originalMain = "module stg 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.0' = { name: 'stg' }";
        var files = new Dictionary<string, string> { ["/repo/main.bicep"] = originalMain };

        var (service, fileExplorer) = CreateService(files, CreateArtifactProvider([]).Object, CreateCliProvider([]).Object);
        var result = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "mcr.microsoft.com/bicep/avm/res/storage/storage-account:latest",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        result.ChangedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.NonComparableTag);
        fileExplorer.GetFile(IOUri.FromFilePath("/repo/main.bicep")).ReadAllText().Should().Be(originalMain);
    }

    [TestMethod]
    public async Task UpdateAsync_CliRangePin_ReturnsNonExactCliPin_AndWritesNothing()
    {
        var originalConfig = """{ "bicep": { "version": ">=0.33.0, <0.35.0" } }""";
        var files = new Dictionary<string, string>
        {
            ["/repo/bicepconfig.json"] = originalConfig,
            ["/repo/main.bicep"] = "param p string = 'ok'",
        };

        var (service, fileExplorer) = CreateService(files, CreateArtifactProvider([]).Object, CreateCliProvider(["0.33.1", "0.34.44"]).Object);
        var result = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "bicep@0.34.44",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        result.ChangedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.NonExactCliPin);
        fileExplorer.GetFile(IOUri.FromFilePath("/repo/bicepconfig.json")).ReadAllText().Should().Be(originalConfig);
    }

    [TestMethod]
    public async Task UpdateAsync_AmbiguousAliasAcrossConfigs_ReturnsAmbiguousDependency_AndWritesNothing()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/app1/bicepconfig.json"] = """
                {
                  "moduleAliases": {
                    "br": {
                      "corp": { "registry": "reg1.azurecr.io", "modulePath": "mods" }
                    }
                  }
                }
                """,
            ["/repo/app1/main.bicep"] = "module m 'br/corp:app:1.0.0' = { name: 'm' }",
            ["/repo/app2/bicepconfig.json"] = """
                {
                  "moduleAliases": {
                    "br": {
                      "corp": { "registry": "reg2.azurecr.io", "modulePath": "mods" }
                    }
                  }
                }
                """,
            ["/repo/app2/main.bicep"] = "module m 'br/corp:app:1.0.0' = { name: 'm' }",
        };

        var (service, _) = CreateService(files, CreateArtifactProvider([]).Object, CreateCliProvider([]).Object);
        var result = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/app1/main.bicep"), IOUri.FromFilePath("/repo/app2/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "br/corp:app:2.0.0",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        result.ChangedFiles.Should().BeEmpty();
        result.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.AmbiguousDependency);
    }

    [TestMethod]
    public async Task UpdateAsync_ExcludedFile_IsNotEdited()
    {
        var excludedContent = "module stg 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.0' = { name: 'stg' }";
        var files = new Dictionary<string, string>
        {
            ["/repo/tests/main.test.bicep"] = excludedContent,
            ["/repo/main.bicep"] = "module stg 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.0' = { name: 'stg' }",
        };

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] = [new("0.6.0"), new("0.14.3")],
        });

        var (service, fileExplorer) = CreateService(files, artifactProvider.Object, CreateCliProvider([]).Object);
        var result = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/tests/main.test.bicep"), IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.14.3",
                FromVersion: null,
                ExcludePatterns: ["tests/**"]),
            CancellationToken.None);

        result.Errors.Should().BeEmpty();
        result.ChangedFiles.Should().Equal("main.bicep");
        fileExplorer.GetFile(IOUri.FromFilePath("/repo/tests/main.test.bicep")).ReadAllText().Should().Be(excludedContent);
        fileExplorer.GetFile(IOUri.FromFilePath("/repo/main.bicep")).ReadAllText().Should().Contain("storage-account:0.14.3");
    }

    private static (DependencyUpdateService Service, InMemoryFileExplorer FileExplorer) CreateService(
        IDictionary<string, string> files,
        IArtifactVersionProvider artifactVersionProvider,
        ICliReleaseProvider cliReleaseProvider)
    {
        var fileExplorer = new InMemoryFileExplorer();
        foreach (var (path, content) in files)
        {
            fileExplorer.GetFile(IOUri.FromFilePath(path)).EnsureExists().WriteAllText(content);
        }

        var services = new ServiceBuilder()
            .WithFileExplorer(fileExplorer)
            .WithRegistration(s =>
            {
                s.AddSingleton(artifactVersionProvider);
                s.AddSingleton(cliReleaseProvider);
            })
            .Build();

        return (services.Construct<DependencyUpdateService>(), fileExplorer);
    }

    private static Mock<IArtifactVersionProvider> CreateArtifactProvider(
        Dictionary<string, ImmutableArray<ArtifactVersionInfo>> versionsByName)
    {
        var mock = StrictMock.Of<IArtifactVersionProvider>();
        mock.Setup(x => x.ListVersionsAsync(
                It.IsAny<IBicepCloudConfiguration>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>(),
                false))
            .ReturnsAsync((IBicepCloudConfiguration _, string registry, string repo, bool _, string? _, CancellationToken _, bool _) =>
            {
                var key = $"{registry}/{repo}";
                return versionsByName.TryGetValue(key, out var versions)
                    ? new ArtifactVersionLookupResult(versions)
                    : new ArtifactVersionLookupResult([]);
            });
        return mock;
    }

    private static Mock<ICliReleaseProvider> CreateCliProvider(
        IEnumerable<string> versions,
        IEnumerable<string>? extraExistingVersions = null)
    {
        var versionList = versions.ToImmutableArray();
        var versionSet = new HashSet<string>(versionList, StringComparer.Ordinal);
        if (extraExistingVersions is not null)
        {
            versionSet.UnionWith(extraExistingVersions);
        }

        var releases = versionList.Select(v => new CliReleaseInfo(v)).ToImmutableArray();
        var mock = StrictMock.Of<ICliReleaseProvider>();
        mock.Setup(x => x.ListReleasesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CliReleaseLookupResult(releases));
        mock.Setup(x => x.ReleaseExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string version, CancellationToken _) => versionSet.Contains(version));
        mock.Setup(x => x.GetDownloadUrl(It.IsAny<string>()))
            .Returns((string version) => $"https://downloads.bicep.azure.com/v{version}/bicep-linux-x64");
        return mock;
    }

    [TestMethod]
    public async Task UpdateAsync_NonComparableTagPreflight_FailsWhenMixedOrAlone_AndSucceedsWhenFilteredWithFrom()
    {
        var mixedContent = """
            module v1 'br:contoso.azurecr.io/modules/app:1.0.0' = {
              name: 'v1'
            }
            module latestMod 'br:contoso.azurecr.io/modules/app:latest' = {
              name: 'latestMod'
            }
            """;

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["contoso.azurecr.io/modules/app"] = [new("1.0.0"), new("2.0.0")],
        });
        var cliProvider = CreateCliProvider(["0.33.1"]);

        // 1. Mixed 1.0.0 + latest without --from fails pre-write with non-comparable-tag and leaves file untouched.
        var (service1, explorer1) = CreateService(new Dictionary<string, string> { ["/repo/main.bicep"] = mixedContent }, artifactProvider.Object, cliProvider.Object);
        var mixedFail = await service1.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "br:contoso.azurecr.io/modules/app:2.0.0",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        mixedFail.ChangedFiles.Should().BeEmpty();
        mixedFail.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.NonComparableTag);
        explorer1.GetFile(IOUri.FromFilePath("/repo/main.bicep")).ReadAllText().Should().Be(mixedContent);

        // 2. With --from 1.0.0, succeeds and updates only 1.0.0.
        var mixedWithFrom = await service1.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "br:contoso.azurecr.io/modules/app:2.0.0",
                FromVersion: "1.0.0",
                ExcludePatterns: []),
            CancellationToken.None);

        mixedWithFrom.Errors.Should().BeEmpty();
        mixedWithFrom.ChangedFiles.Should().Equal("main.bicep");
        var updatedText = explorer1.GetFile(IOUri.FromFilePath("/repo/main.bicep")).ReadAllText();
        updatedText.Should().Contain("br:contoso.azurecr.io/modules/app:2.0.0");
        updatedText.Should().Contain("br:contoso.azurecr.io/modules/app:latest");

        // 3. Sole latest occurrence fails with non-comparable-tag (not no-matching-occurrences).
        var soleLatestContent = """
            module latestMod 'br:contoso.azurecr.io/modules/app:latest' = {
              name: 'latestMod'
            }
            """;
        var (service2, _) = CreateService(new Dictionary<string, string> { ["/repo/main.bicep"] = soleLatestContent }, artifactProvider.Object, cliProvider.Object);
        var soleLatestFail = await service2.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "br:contoso.azurecr.io/modules/app:2.0.0",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        soleLatestFail.ChangedFiles.Should().BeEmpty();
        soleLatestFail.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.NonComparableTag);
    }

    [TestMethod]
    public async Task UpdateAsync_CliPinWithEqualsOrTwoSegmentSyntax_UpdatesAndRejectsPrereleaseTarget()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/app1/bicepconfig.json"] = """{ "bicep": { "version": "=0.33.1" } }""",
            ["/repo/app1/main.bicep"] = "param a string = 'a'",
            ["/repo/app2/bicepconfig.json"] = """{ "bicep": { "version": "0.33" } }""",
            ["/repo/app2/main.bicep"] = "param b string = 'b'",
        };

        var artifactProvider = CreateArtifactProvider([]);
        var cliProvider = CreateCliProvider(["0.33.0", "0.33.1", "0.34.44"]);
        var (service, explorer) = CreateService(files, artifactProvider.Object, cliProvider.Object);

        // Update =0.33.1 using normalized --from 0.33.1.
        var res1 = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/app1/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "bicep@0.34.44",
                FromVersion: "0.33.1",
                ExcludePatterns: []),
            CancellationToken.None);

        res1.Errors.Should().BeEmpty();
        res1.ChangedFiles.Should().Equal("app1/bicepconfig.json");
        explorer.GetFile(IOUri.FromFilePath("/repo/app1/bicepconfig.json")).ReadAllText().Should().Contain("\"0.34.44\"");

        // Update 0.33 to 0.34.44.
        var res2 = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/app2/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "bicep@0.34.44",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        res2.Errors.Should().BeEmpty();
        res2.ChangedFiles.Should().Equal("app2/bicepconfig.json");
        explorer.GetFile(IOUri.FromFilePath("/repo/app2/bicepconfig.json")).ReadAllText().Should().Contain("\"0.34.44\"");

        // Prerelease target rejected as invalid-input.
        var prereleaseResult = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/app1/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "bicep@0.35.0-alpha.1",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        prereleaseResult.ChangedFiles.Should().BeEmpty();
        prereleaseResult.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.InvalidInput);
    }

    [TestMethod]
    public async Task UpdateAsync_IncompleteGraph_RefusesToWrite()
    {
        var originalMain = """
            module missing './missing.bicep' = {
              name: 'missing'
            }
            module stg 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.0' = {
              name: 'stg'
            }
            """;
        var files = new Dictionary<string, string>
        {
            ["/repo/main.bicep"] = originalMain,
        };

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] = [new("0.6.0"), new("0.7.0")],
        });
        var cliProvider = CreateCliProvider(["0.33.1"]);
        var (service, explorer) = CreateService(files, artifactProvider.Object, cliProvider.Object);

        var result = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.7.0",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        result.ChangedFiles.Should().BeEmpty();
        result.Errors.Should().NotBeEmpty();
        explorer.GetFile(IOUri.FromFilePath("/repo/main.bicep")).ReadAllText().Should().Be(originalMain);
    }

    [TestMethod]
    public async Task UpdateAsync_ArtifactAliasTarget_ResolvesAndUpdatesMatchingOccurrences()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/bicepconfig.json"] = """
                {
                  "experimentalFeaturesEnabled": { "artifactAliasesAndRedirects": true },
                  "artifacts": {
                    "aliases": {
                      "company": { "type": "oci", "registry": "contoso.azurecr.io", "repositoryPrefix": "bicep/modules" }
                    }
                  }
                }
                """,
            ["/repo/main.bicep"] = """
                module aliased 'company::storage:1.0.0' = {
                  name: 'aliased'
                }
                module canonical 'br:contoso.azurecr.io/bicep/modules/storage:1.0.0' = {
                  name: 'canonical'
                }
                """,
        };

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["contoso.azurecr.io/bicep/modules/storage"] = [new("1.0.0"), new("1.2.0")],
        });
        var cliProvider = CreateCliProvider(["0.33.1"]);
        var (service, explorer) = CreateService(files, artifactProvider.Object, cliProvider.Object);

        var result = await service.UpdateAsync(
            new DependencyUpdateRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                TargetDependency: "company::storage:1.2.0",
                FromVersion: null,
                ExcludePatterns: []),
            CancellationToken.None);

        result.Errors.Should().BeEmpty();
        result.ChangedFiles.Should().Equal("main.bicep");
        var updated = explorer.GetFile(IOUri.FromFilePath("/repo/main.bicep")).ReadAllText();
        updated.Should().Contain("'company::storage:1.2.0'");
        updated.Should().Contain("'br:contoso.azurecr.io/bicep/modules/storage:1.2.0'");
    }
}
