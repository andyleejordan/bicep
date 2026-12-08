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
public class DependencyDiscoveryServiceTests
{
    private static readonly IOUri RepoRoot = IOUri.FromFilePath("/repo/");

    [TestMethod]
    public async Task DiscoverAsync_AvmStyleProject_DiscoversAllSupportedAndUnsupportedReferencesAndCliPin()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/bicepconfig.json"] = """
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
                    "microsoftGraphV1": "br:mcr.microsoft.com/bicep/extensions/microsoftgraph/v1.0:0.1.8-preview"
                  },
                  "implicitExtensions": [
                    "microsoftGraphV1"
                  ]
                }
                """,
            ["/repo/main.bicep"] = """
                import { helper } from 'br/public:avm/utl/types/avm-common-types:0.5.0'
                extension 'br:mcr.microsoft.com/bicep/extensions/kubernetes/v1:1.0.0'

                module localNet './modules/network.bicep' = {
                  name: 'net'
                }

                module stg 'br/public:avm/res/storage/storage-account:0.6.0' = {
                  name: 'stg'
                }

                module latestMod 'br:mcr.microsoft.com/bicep/avm/res/key-vault/vault:latest' = {
                  name: 'kv'
                }

                module digestMod 'br:mcr.microsoft.com/bicep/avm/res/web/site@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef' = {
                  name: 'web'
                }

                module tsMod 'ts:00000000-0000-0000-0000-000000000000/myRg/mySpec:1.0.0' = {
                  name: 'ts'
                }

                test myTest 'br/public:avm/res/storage/storage-account:0.6.0' = {}
                """,
            ["/repo/modules/network.bicep"] = """
                module vnet 'br/public:avm/res/network/virtual-network:0.5.1' = {
                  name: 'vnet'
                }
                """,
            ["/repo/main.bicepparam"] = """
                using 'br/public:avm/res/storage/storage-account:0.6.1'
                """,
        };

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] =
            [
                new("0.6.0", DateTimeOffset.Parse("2025-01-01T00:00:00Z")),
                new("0.6.1", DateTimeOffset.Parse("2025-01-15T00:00:00Z")),
                new("0.14.3", DateTimeOffset.Parse("2025-03-01T00:00:00Z")),
            ],
            ["mcr.microsoft.com/bicep/avm/res/network/virtual-network"] = [new("0.5.1"), new("0.6.0")],
            ["mcr.microsoft.com/bicep/avm/utl/types/avm-common-types"] = [new("0.5.0"), new("0.6.0")],
            ["mcr.microsoft.com/bicep/extensions/microsoftgraph/v1.0"] = [new("0.1.8-preview"), new("0.1.9-preview")],
            ["mcr.microsoft.com/bicep/extensions/kubernetes/v1"] = [new("1.0.0"), new("1.1.0")],
        });
        var cliProvider = CreateCliProvider(["0.33.1", "0.33.93", "0.34.44"]);

        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep"), IOUri.FromFilePath("/repo/main.bicepparam")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.All,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.93"),
            CancellationToken.None);

        result.Errors.Should().BeEmpty();

        // Bicep CLI status: running 0.33.93 does not satisfy exact pin 0.33.1, but pin is satisfiable (no error).
        result.Bicep.Running.Should().Be("0.33.93");
        result.Bicep.Satisfied.Should().BeFalse();
        result.Bicep.Resolved.Should().Be("0.33.1");
        result.Bicep.DownloadUrl.Should().Be("https://downloads.bicep.azure.com/v0.33.1/bicep-linux-x64");
        result.Bicep.Constraints.Should().ContainSingle(c => c.Constraint == "0.33.1" && c.DeclaredIn.SequenceEqual(new[] { "bicepconfig.json" }));

        // Storage account module referenced from main.bicep (checked), main.bicepparam (checked), and test block (unsupported).
        var storageDep = result.Dependencies.Should().ContainSingle(d =>
            d.Kind == DependencyKind.Artifacts &&
            d.Type == ArtifactDependencyType.Module &&
            d.Name == "br:mcr.microsoft.com/bicep/avm/res/storage/storage-account").Subject;
        storageDep.Versions.Select(v => v.Version).Should().Equal("0.6.0", "0.6.1", "0.14.3");
        storageDep.Occurrences.Should().HaveCount(3);
        storageDep.Occurrences.Should().ContainSingle(o =>
            o.Location.File == "main.bicep" &&
            o.Location.Line == 8 &&
            o.Location.Column == 12 &&
            o.Reference == "br/public:avm/res/storage/storage-account:0.6.0" &&
            o.Version == "0.6.0" &&
            o.Status == DependencyOccurrenceStatus.Checked);
        storageDep.Occurrences.Should().ContainSingle(o =>
            o.Location.File == "main.bicepparam" &&
            o.Version == "0.6.1" &&
            o.Status == DependencyOccurrenceStatus.Checked);
        storageDep.Occurrences.Should().ContainSingle(o =>
            o.Location.File == "main.bicep" &&
            o.Status == DependencyOccurrenceStatus.Unsupported &&
            o.Reason == DependencyUnsupportedReasons.ReferenceKindNotSupported);

        // Local child module network.bicep was followed.
        result.Dependencies.Should().ContainSingle(d =>
            d.Name == "br:mcr.microsoft.com/bicep/avm/res/network/virtual-network" &&
            d.Occurrences.Single().Location.File == "modules/network.bicep");

        // Compile-time import from OCI.
        result.Dependencies.Should().ContainSingle(d =>
            d.Name == "br:mcr.microsoft.com/bicep/avm/utl/types/avm-common-types" &&
            d.Occurrences.Single().Version == "0.5.0");

        // Implicit extension attributed to bicepconfig.json (deduplicated across files).
        var graphExt = result.Dependencies.Should().ContainSingle(d =>
            d.Type == ArtifactDependencyType.Extension &&
            d.Name == "br:mcr.microsoft.com/bicep/extensions/microsoftgraph/v1.0").Subject;
        graphExt.Occurrences.Should().ContainSingle(o =>
            o.Location.File == "bicepconfig.json" &&
            o.Version == "0.1.8-preview" &&
            o.Status == DependencyOccurrenceStatus.Checked);

        // Inline extension in main.bicep.
        result.Dependencies.Should().ContainSingle(d =>
            d.Type == ArtifactDependencyType.Extension &&
            d.Name == "br:mcr.microsoft.com/bicep/extensions/kubernetes/v1" &&
            d.Occurrences.Single().Location.File == "main.bicep");

        // Unsupported references: non-comparable tag, digest, template spec.
        result.Dependencies.Should().ContainSingle(d =>
            d.Name == "br:mcr.microsoft.com/bicep/avm/res/key-vault/vault" &&
            d.Occurrences.Single().Status == DependencyOccurrenceStatus.Unsupported &&
            d.Occurrences.Single().Reason == DependencyUnsupportedReasons.NonComparableTag);
        result.Dependencies.Should().ContainSingle(d =>
            d.Name == "br:mcr.microsoft.com/bicep/avm/res/web/site" &&
            d.Occurrences.Single().Status == DependencyOccurrenceStatus.Unsupported &&
            d.Occurrences.Single().Reason == DependencyUnsupportedReasons.DigestReference);
        result.Dependencies.Should().ContainSingle(d =>
            d.Name == "ts:00000000-0000-0000-0000-000000000000/myRg/mySpec" &&
            d.Occurrences.Single().Status == DependencyOccurrenceStatus.Unsupported &&
            d.Occurrences.Single().Reason == DependencyUnsupportedReasons.TemplateSpec);

        // CLI dependency entry.
        var cliDep = result.Dependencies.Should().ContainSingle(d => d.Kind == DependencyKind.Cli && d.Name == "bicep").Subject;
        cliDep.Type.Should().BeNull();
        cliDep.Versions.Select(v => v.Version).Should().Equal("0.33.1", "0.33.93", "0.34.44");
        cliDep.Occurrences.Should().ContainSingle(o =>
            o.Location.File == "bicepconfig.json" &&
            o.Version == "0.33.1" &&
            o.Status == DependencyOccurrenceStatus.Checked);
    }

    [TestMethod]
    public async Task DiscoverAsync_ExcludedFile_IsStillTraversedForChildModules_ButNotReported()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/tests/e2e/main.test.bicep"] = """
                module tested '../../main.bicep' = {
                  name: 'tested'
                }

                module testHelper 'br:mcr.microsoft.com/bicep/test-helper:1.0.0' = {
                  name: 'helper'
                }
                """,
            ["/repo/main.bicep"] = """
                module stg 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.0' = {
                  name: 'stg'
                }
                """,
        };

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] = [new("0.6.0"), new("0.7.0")],
        });
        var cliProvider = CreateCliProvider(["0.33.93"]);

        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/tests/e2e/main.test.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.All,
                ExcludePatterns: ["tests/**"],
                RunningBicepVersion: "0.33.93"),
            CancellationToken.None);

        result.Errors.Should().BeEmpty();
        result.Dependencies.Should().ContainSingle(d => d.Name == "br:mcr.microsoft.com/bicep/avm/res/storage/storage-account");
        result.Dependencies.Should().NotContain(d => d.Name == "mcr.microsoft.com/bicep/test-helper");
    }

    [TestMethod]
    public async Task DiscoverAsync_CliVersionRange_ReportsUnsupportedOccurrence_AndResolvesNewestMatchingRelease()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/bicepconfig.json"] = """
                {
                  "bicep": {
                    "version": ">=0.33.0, <0.34.0"
                  }
                }
                """,
            ["/repo/main.bicep"] = "param p string = 'ok'",
        };

        var artifactProvider = CreateArtifactProvider([]);
        var cliProvider = CreateCliProvider(["0.32.4", "0.33.1", "0.33.93", "0.34.44"]);

        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.All,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.1"),
            CancellationToken.None);

        result.Errors.Should().BeEmpty();
        result.Bicep.Satisfied.Should().BeTrue();
        result.Bicep.Resolved.Should().Be("0.33.93");
        result.Bicep.DownloadUrl.Should().Be("https://downloads.bicep.azure.com/v0.33.93/bicep-linux-x64");

        var cliDep = result.Dependencies.Should().ContainSingle(d => d.Kind == DependencyKind.Cli).Subject;
        var occ = cliDep.Occurrences.Should().ContainSingle().Subject;
        occ.Status.Should().Be(DependencyOccurrenceStatus.Unsupported);
        occ.Reason.Should().Be(DependencyUnsupportedReasons.VersionRange);
        occ.Reference.Should().Be(">=0.33.0, <0.34.0");
        occ.Version.Should().BeNull();
    }

    [TestMethod]
    public async Task DiscoverAsync_ConflictingBicepVersionPins_ReportsBicepVersionConflict()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/app1/bicepconfig.json"] = """{ "bicep": { "version": "0.33.1" } }""",
            ["/repo/app1/main.bicep"] = "param a string = 'a'",
            ["/repo/app2/bicepconfig.json"] = """{ "bicep": { "version": "0.34.44" } }""",
            ["/repo/app2/main.bicep"] = "param b string = 'b'",
        };

        var artifactProvider = CreateArtifactProvider([]);
        var cliProvider = CreateCliProvider(["0.33.1", "0.34.44"]);

        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/app1/main.bicep"), IOUri.FromFilePath("/repo/app2/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.All,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.1"),
            CancellationToken.None);

        result.Bicep.Satisfied.Should().BeFalse();
        result.Bicep.Resolved.Should().BeNull();
        result.Bicep.DownloadUrl.Should().BeNull();
        result.Bicep.Constraints.Should().HaveCount(2);
        result.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.BicepVersionConflict);
    }

    [TestMethod]
    public async Task DiscoverAsync_NoMatchingPublishedBicepRelease_ReportsBicepVersionNotFound()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/bicepconfig.json"] = """{ "bicep": { "version": "99.0.0" } }""",
            ["/repo/main.bicep"] = "param a string = 'a'",
        };

        var artifactProvider = CreateArtifactProvider([]);
        var cliProvider = CreateCliProvider(["0.33.1", "0.34.44"]);

        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.All,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.1"),
            CancellationToken.None);

        result.Bicep.Satisfied.Should().BeFalse();
        result.Bicep.Resolved.Should().BeNull();
        result.Bicep.DownloadUrl.Should().BeNull();
        result.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.BicepVersionNotFound);
    }

    [TestMethod]
    public async Task DiscoverAsync_InvalidBicepVersion_ReportsErrorAndSetsSatisfiedNull()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/bicepconfig.json"] = """{ "bicep": { "version": "not-a-version" } }""",
            ["/repo/main.bicep"] = "param a string = 'a'",
        };

        var artifactProvider = CreateArtifactProvider([]);
        var cliProvider = CreateCliProvider(["0.33.1"]);

        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.All,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.1"),
            CancellationToken.None);

        result.Bicep.Satisfied.Should().BeNull();
        result.Bicep.Resolved.Should().BeNull();
        result.Bicep.DownloadUrl.Should().BeNull();
        result.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.BicepVersionInvalid);
    }

    [TestMethod]
    public async Task DiscoverAsync_RegistryAuthFailure_MarksOccurrenceErrorAndPopulatesErrors()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/main.bicep"] = """
                module priv 'br:private.azurecr.io/modules/app:1.0.0' = {
                  name: 'priv'
                }
                """,
        };

        var artifactProvider = StrictMock.Of<IArtifactVersionProvider>();
        artifactProvider
            .Setup(x => x.ListVersionsAsync(
                It.IsAny<IBicepCloudConfiguration>(),
                "private.azurecr.io",
                "modules/app",
                It.IsAny<bool>(),
                "1.0.0",
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>()))
            .ReturnsAsync(new ArtifactVersionLookupResult(
                [],
                new DependencyError(DependencyErrorCodes.RegistryAuthFailed, "Authentication failed.")));

        var cliProvider = CreateCliProvider(["0.33.1"]);
        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.Artifacts,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.1"),
            CancellationToken.None);

        result.Bicep.Satisfied.Should().BeTrue();
        result.Bicep.Constraints.Should().BeEmpty();
        result.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.RegistryAuthFailed);
        var dep = result.Dependencies.Should().ContainSingle(d => d.Name == "br:private.azurecr.io/modules/app").Subject;
        dep.Occurrences.Should().ContainSingle(o => o.Status == DependencyOccurrenceStatus.Error);
    }

    [TestMethod]
    public async Task DiscoverAsync_IdenticalBicepVersionPinsAcrossConfigs_GroupsDeclaredInPaths()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/app1/bicepconfig.json"] = """{ "bicep": { "version": "0.33.1" } }""",
            ["/repo/app1/main.bicep"] = "param a string = 'a'",
            ["/repo/app2/bicepconfig.json"] = """{ "bicep": { "version": "0.33.1" } }""",
            ["/repo/app2/main.bicep"] = "param b string = 'b'",
        };

        var artifactProvider = CreateArtifactProvider([]);
        var cliProvider = CreateCliProvider(["0.33.1", "0.34.44"]);

        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/app1/main.bicep"), IOUri.FromFilePath("/repo/app2/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.All,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.1"),
            CancellationToken.None);

        result.Errors.Should().BeEmpty();
        var constraint = result.Bicep.Constraints.Should().ContainSingle().Subject;
        constraint.Constraint.Should().Be("0.33.1");
        constraint.DeclaredIn.Should().Equal("app1/bicepconfig.json", "app2/bicepconfig.json");
    }

    [TestMethod]
    public async Task DiscoverAsync_KindFilterArtifacts_PreservesBicepObject_AndOmitsCliDependency()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/bicepconfig.json"] = """{ "bicep": { "version": "0.33.1" } }""",
            ["/repo/main.bicep"] = """
                module stg 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.0' = {
                  name: 'stg'
                }
                """,
        };

        var artifactProvider = CreateArtifactProvider(new Dictionary<string, ImmutableArray<ArtifactVersionInfo>>
        {
            ["mcr.microsoft.com/bicep/avm/res/storage/storage-account"] = [new("0.6.0"), new("0.7.0")],
        });
        var cliProvider = CreateCliProvider(["0.33.1", "0.34.44"]);

        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.Artifacts,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.1"),
            CancellationToken.None);

        result.Bicep.Satisfied.Should().BeTrue();
        result.Bicep.Resolved.Should().Be("0.33.1");
        result.Dependencies.Should().OnlyContain(d => d.Kind == DependencyKind.Artifacts);
    }

    [TestMethod]
    public async Task DiscoverAsync_UnsupportedOccurrences_PreserveVersionWhenPresentAndOmitWhenAbsent()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/bicepconfig.json"] = """{ "bicep": { "version": ">=0.33.0" } }""",
            ["/repo/main.bicep"] = """
                module nonSemVer 'br:contoso.azurecr.io/modules/app:latest' = {
                  name: 'nonSemVer'
                }
                module byDigest 'br:contoso.azurecr.io/modules/pinned@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef' = {
                  name: 'byDigest'
                }
                module tsMod 'ts:00000000-0000-0000-0000-000000000000/rg-shared/my-spec:1.0' = {
                  name: 'tsMod'
                }
                test storageTest 'br:mcr.microsoft.com/bicep/avm/res/storage/storage-account:0.6.0' = {}
                """,
        };

        var artifactProvider = CreateArtifactProvider([]);
        var cliProvider = CreateCliProvider(["0.33.1", "0.34.44"]);

        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.All,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.1"),
            CancellationToken.None);

        result.Errors.Should().BeEmpty();

        var latestOcc = result.Dependencies.Single(d => d.Name == "br:contoso.azurecr.io/modules/app").Occurrences.Single();
        latestOcc.Status.Should().Be(DependencyOccurrenceStatus.Unsupported);
        latestOcc.Reason.Should().Be(DependencyUnsupportedReasons.NonComparableTag);
        latestOcc.Version.Should().Be("latest");

        var digestOcc = result.Dependencies.Single(d => d.Name == "br:contoso.azurecr.io/modules/pinned").Occurrences.Single();
        digestOcc.Status.Should().Be(DependencyOccurrenceStatus.Unsupported);
        digestOcc.Reason.Should().Be(DependencyUnsupportedReasons.DigestReference);
        digestOcc.Version.Should().BeNull();

        var tsOcc = result.Dependencies.Single(d => d.Name == "ts:00000000-0000-0000-0000-000000000000/rg-shared/my-spec").Occurrences.Single();
        tsOcc.Status.Should().Be(DependencyOccurrenceStatus.Unsupported);
        tsOcc.Reason.Should().Be(DependencyUnsupportedReasons.TemplateSpec);
        tsOcc.Version.Should().Be("1.0");

        var testOcc = result.Dependencies.Single(d => d.Name == "br:mcr.microsoft.com/bicep/avm/res/storage/storage-account").Occurrences.Single();
        testOcc.Status.Should().Be(DependencyOccurrenceStatus.Unsupported);
        testOcc.Reason.Should().Be(DependencyUnsupportedReasons.ReferenceKindNotSupported);
        testOcc.Version.Should().Be("0.6.0");

        var cliOcc = result.Dependencies.Single(d => d.Kind == DependencyKind.Cli).Occurrences.Single();
        cliOcc.Status.Should().Be(DependencyOccurrenceStatus.Unsupported);
        cliOcc.Reason.Should().Be(DependencyUnsupportedReasons.VersionRange);
        cliOcc.Version.Should().BeNull();
    }

    [TestMethod]
    public async Task DiscoverAsync_IncompleteGraph_MissingLocalModuleAndUndefinedAlias_ReportErrors()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/main.bicep"] = """
                module missingLocal './missing.bicep' = {
                  name: 'missingLocal'
                }
                module badAlias 'br/missing:foo/bar:1.0.0' = {
                  name: 'badAlias'
                }
                """,
        };

        var artifactProvider = CreateArtifactProvider([]);
        var cliProvider = CreateCliProvider(["0.33.1"]);

        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var result = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.All,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.1"),
            CancellationToken.None);

        result.Errors.Should().HaveCountGreaterThanOrEqualTo(2);
        result.Errors.Should().Contain(e => e.Location != null && e.Location.File == "main.bicep" && e.Location.Line == 1);
        result.Errors.Should().Contain(e => e.Location != null && e.Location.File == "main.bicep" && e.Location.Line == 4);

        var failedDep = result.Dependencies.Should().ContainSingle(d => d.Name == "br/missing:foo/bar").Subject;
        failedDep.Versions.Should().BeEmpty();
        var failedOcc = failedDep.Occurrences.Should().ContainSingle().Subject;
        failedOcc.Status.Should().Be(DependencyOccurrenceStatus.Error);
        failedOcc.Reference.Should().Be("br/missing:foo/bar:1.0.0");
        failedOcc.Version.Should().Be("1.0.0");
    }

    [TestMethod]
    public async Task DiscoverAsync_OlderExactCliPinOutsideReleasesFeed_FallsBackToReleaseExistsAsync()
    {
        var files = new Dictionary<string, string>
        {
            ["/repo/bicepconfig.json"] = """{ "bicep": { "version": "0.28.1" } }""",
            ["/repo/main.bicep"] = "param a string = 'a'",
        };

        var artifactProvider = CreateArtifactProvider([]);
        var cliProviderFound = CreateCliProvider(["0.33.1", "0.34.44"], extraExistingVersions: ["0.28.1"]);

        var serviceFound = CreateService(files, artifactProvider.Object, cliProviderFound.Object);
        var foundResult = await serviceFound.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.All,
                ExcludePatterns: [],
                RunningBicepVersion: "0.34.44"),
            CancellationToken.None);

        foundResult.Errors.Should().BeEmpty();
        foundResult.Bicep.Satisfied.Should().BeFalse();
        foundResult.Bicep.Resolved.Should().Be("0.28.1");
        foundResult.Bicep.DownloadUrl.Should().Be("https://downloads.bicep.azure.com/v0.28.1/bicep-linux-x64");

        var cliProviderMissing = CreateCliProvider(["0.33.1", "0.34.44"]);
        var serviceMissing = CreateService(files, artifactProvider.Object, cliProviderMissing.Object);
        var missingResult = await serviceMissing.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.All,
                ExcludePatterns: [],
                RunningBicepVersion: "0.34.44"),
            CancellationToken.None);

        missingResult.Bicep.Resolved.Should().BeNull();
        missingResult.Errors.Should().ContainSingle(e => e.Code == DependencyErrorCodes.BicepVersionNotFound);
    }

    [TestMethod]
    public async Task DiscoverAsync_ExactCliPinWithEqualsOrTwoSegmentVersion_NormalizesOccurrenceVersion()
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

        var service = CreateService(files, artifactProvider.Object, cliProvider.Object);
        var res1 = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/app1/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.Cli,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.1"),
            CancellationToken.None);

        res1.Errors.Should().BeEmpty();
        var occ1 = res1.Dependencies.Single(d => d.Kind == DependencyKind.Cli).Occurrences.Single();
        occ1.Reference.Should().Be("=0.33.1");
        occ1.Version.Should().Be("0.33.1");

        var res2 = await service.DiscoverAsync(
            new DependencyDiscoveryRequest(
                EntryPointUris: [IOUri.FromFilePath("/repo/app2/main.bicep")],
                WorkingDirectoryUri: RepoRoot,
                KindFilter: DependencyKindFilter.Cli,
                ExcludePatterns: [],
                RunningBicepVersion: "0.33.0"),
            CancellationToken.None);

        res2.Errors.Should().BeEmpty();
        var occ2 = res2.Dependencies.Single(d => d.Kind == DependencyKind.Cli).Occurrences.Single();
        occ2.Reference.Should().Be("0.33");
        occ2.Version.Should().Be("0.33.0");
    }

    private static DependencyDiscoveryService CreateService(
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

        return services.Construct<DependencyDiscoveryService>();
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
                It.IsAny<bool>()))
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
}
