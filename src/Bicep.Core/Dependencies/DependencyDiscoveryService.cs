// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Bicep.Core.Artifacts;
using Bicep.Core.Artifacts.Redirects;
using Bicep.Core.Artifacts.References;
using Bicep.Core.Artifacts.Restore;
using Bicep.Core.Configuration;
using Bicep.Core.Diagnostics;
using Bicep.Core.Extensions;
using Bicep.Core.Navigation;
using Bicep.Core.RegistryClients.Oci;
using Bicep.Core.SemanticVersioning;
using Bicep.Core.SourceGraph;
using Bicep.Core.Syntax;
using Bicep.Core.Text;
using Bicep.IO.Abstraction;

namespace Bicep.Core.Dependencies;

public class DependencyDiscoveryService(
    IFileExplorer fileExplorer,
    RedirectingArtifactResolver artifactResolver,
    IRemoteArtifactRestorer artifactRestorer,
    ISourceFileFactory sourceFileFactory,
    IBicepConfigurationManager configurationManager,
    IArtifactVersionProvider artifactVersionProvider,
    ICliReleaseProvider cliReleaseProvider)
{
    private const int MaxConcurrentRegistryQueries = 8;

    public async Task<DependencyDiscoveryResult> DiscoverAsync(
        DependencyDiscoveryRequest request,
        CancellationToken cancellationToken)
    {
        var scan = ScanWorkspace(request.EntryPointUris, request.WorkingDirectoryUri, request.ExcludePatterns);
        var errors = scan.ConfigAndLoadErrors.ToBuilder();
        var dependencies = ImmutableArray.CreateBuilder<DependencyEntry>();

        // 1. Evaluate Bicep CLI pin status (always present in output, even when --kind artifacts).
        var runningVersion = NormalizeRunningVersion(request.RunningBicepVersion ?? ThisAssembly.AssemblyFileVersion);
        var (bicepStatus, cliVersions, cliLookupFailed) = await EvaluateBicepCliAsync(
            scan,
            runningVersion,
            errors,
            cancellationToken);

        // 2. Discover artifact versions & build artifact dependency entries.
        if (request.KindFilter != DependencyKindFilter.Cli)
        {
            var artifactEntries = await BuildArtifactDependenciesAsync(scan.ArtifactSites, errors, cancellationToken);
            dependencies.AddRange(artifactEntries);
        }

        // 3. Build Bicep CLI dependency entry if requested and at least one non-excluded pin exists.
        if (request.KindFilter != DependencyKindFilter.Artifacts)
        {
            var nonExcludedCliPins = scan.CliPinSites
                .Where(pin => !pin.IsExcluded)
                .OrderBy(pin => pin.RelativeFilePath, StringComparer.Ordinal)
                .ThenBy(pin => pin.Line)
                .ThenBy(pin => pin.Column)
                .ToImmutableArray();

            if (!nonExcludedCliPins.IsEmpty)
            {
                var cliOccurrences = nonExcludedCliPins.Select(pin =>
                {
                    var location = new DependencyLocation(pin.RelativeFilePath, pin.Line, pin.Column);
                    if (!pin.ParsedRange.IsExactVersion)
                    {
                        return new DependencyOccurrence(
                            location,
                            pin.RawConstraint,
                            Version: null,
                            DependencyOccurrenceStatus.Unsupported,
                            DependencyUnsupportedReasons.VersionRange);
                    }

                    var status = cliLookupFailed
                        ? DependencyOccurrenceStatus.Error
                        : DependencyOccurrenceStatus.Checked;
                    return new DependencyOccurrence(
                        location,
                        pin.RawConstraint,
                        Version: pin.ExactVersion?.ToString() ?? pin.RawConstraint,
                        status);
                }).ToImmutableArray();

                dependencies.Add(new DependencyEntry(
                    DependencyKind.Cli,
                    Type: null,
                    Name: "bicep",
                    Versions: cliVersions,
                    Occurrences: cliOccurrences));
            }
        }

        var orderedDependencies = dependencies
            .OrderBy(d => d.Kind == DependencyKind.Artifacts ? 0 : 1)
            .ThenBy(d => d.Type ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(d => d.Name, StringComparer.Ordinal)
            .ToImmutableArray();

        return new DependencyDiscoveryResult(
            bicepStatus,
            orderedDependencies,
            errors.ToImmutable());
    }

    public WorkspaceDependencyScan ScanWorkspace(
        ImmutableArray<IOUri> entryPointUris,
        IOUri workingDirectoryUri,
        ImmutableArray<string> excludePatterns)
    {
        var isExcluded = DependencyPathMatcher.CreateExclusionPredicate(excludePatterns);
        var workspace = new ActiveSourceFileSet();
        var allArtifactLookups = new Dictionary<IArtifactReferenceSyntax, ArtifactDependency>();
        var implicitExtensionsByFile = new Dictionary<IOUri, ImmutableHashSet<ImplicitExtension>>();
        var errors = new List<DependencyError>();
        var seenErrors = new HashSet<(string Code, string Message, string? File, int? Line)>();
        var reportedFailedSourceUris = new HashSet<IOUri>();
        var hasConfigOrVersionParseFailure = false;

        foreach (var entryUri in entryPointUris.Distinct())
        {
            try
            {
                var grouping = SourceFileGroupingBuilder.Build(
                    fileExplorer,
                    artifactResolver,
                    artifactRestorer,
                    workspace,
                    sourceFileFactory,
                    entryUri);

                workspace.UpsertSourceFiles(grouping.SourceFiles);

                foreach (var (syntax, dependency) in grouping.ArtifactLookup)
                {
                    allArtifactLookups.TryAdd(syntax, dependency);

                    if (dependency is ArtifactDependency.Loaded { Artifact: ModuleArtifact moduleArtifact } &&
                        grouping.SourceFileLookup.TryGetValue(moduleArtifact.EntryPoint.Uri, out var fileResult) &&
                        !fileResult.IsSuccess(out _, out var errorBuilder))
                    {
                        reportedFailedSourceUris.Add(moduleArtifact.EntryPoint.Uri);
                        var span = syntax.Path?.Span ?? (syntax as SyntaxBase)?.Span ?? TextSpan.Nil;
                        var diag = errorBuilder(DiagnosticBuilder.ForPosition(span));
                        var relRefPath = DependencyPathMatcher.GetNormalizedRelativePath(dependency.ReferencingFile.FileHandle.Uri, workingDirectoryUri);
                        var (zeroLine, zeroCol) = TextCoordinateConverter.GetPosition(dependency.ReferencingFile.LineStarts, span.Position);
                        AddUniqueError(
                            errors,
                            seenErrors,
                            new DependencyError(
                                DependencyErrorCodes.InvalidInput,
                                diag.Message,
                                new DependencyLocation(relRefPath, zeroLine + 1, zeroCol + 1)));
                    }
                }

                foreach (var (fileUri, fileResult) in grouping.SourceFileLookup)
                {
                    if (!fileResult.IsSuccess(out _, out var errorBuilder) && reportedFailedSourceUris.Add(fileUri))
                    {
                        var diag = errorBuilder(DiagnosticBuilder.ForPosition(TextSpan.Nil));
                        var relFilePath = DependencyPathMatcher.GetNormalizedRelativePath(fileUri, workingDirectoryUri);
                        AddUniqueError(
                            errors,
                            seenErrors,
                            new DependencyError(
                                DependencyErrorCodes.InvalidInput,
                                diag.Message,
                                new DependencyLocation(relFilePath, 1, 1)));
                    }
                }

                foreach (var (sourceFile, extensions) in grouping.ImplicitExtensions)
                {
                    if (sourceFile is BicepSourceFile bicepFile)
                    {
                        implicitExtensionsByFile[bicepFile.FileHandle.Uri] = extensions;
                    }
                }
            }
            catch (DiagnosticException ex)
            {
                var relPath = DependencyPathMatcher.GetNormalizedRelativePath(entryUri, workingDirectoryUri);
                AddUniqueError(
                    errors,
                    seenErrors,
                    new DependencyError(
                        DependencyErrorCodes.InvalidInput,
                        ex.Diagnostic.Message,
                        new DependencyLocation(relPath, 1, 1)));
            }
        }

        // Cache raw text of bicepconfig.json files we inspect.
        var configContentCache = new Dictionary<IOUri, string?>();
        string? ReadConfigContent(IOUri configUri)
        {
            if (configContentCache.TryGetValue(configUri, out var cached))
            {
                return cached;
            }

            var content = fileExplorer.GetFile(configUri).TryReadAllText().IsSuccess(out var text) ? text : null;
            configContentCache[configUri] = content;
            return content;
        }

        var cliPinsByConfigUri = new Dictionary<IOUri, DiscoveredCliPinSite>();
        var configExtensionSitesByKey = new Dictionary<(IOUri ConfigUri, string Alias), DiscoveredArtifactSite>();
        var artifactSites = new List<DiscoveredArtifactSite>();
        var reachableFiles = workspace
            .OfType<BicepSourceFile>()
            .OrderBy(f => f.FileHandle.Uri.Path, StringComparer.Ordinal)
            .ToImmutableArray();

        foreach (var sourceFile in reachableFiles)
        {
            var chain = configurationManager.GetConfigurationChain(sourceFile.FileHandle.Uri);
            var effectiveConfig = chain.GetEffectiveConfiguration();

            // Record configuration diagnostics.
            foreach (var (configFileUri, diagnostics) in chain.EnumerateDiagnosticsPerFile())
            {
                var relConfigPath = DependencyPathMatcher.GetNormalizedRelativePath(configFileUri, workingDirectoryUri);
                foreach (var diag in diagnostics.Where(d => d.Level == DiagnosticLevel.Error))
                {
                    hasConfigOrVersionParseFailure = true;
                    var isBicepVersionError = diag.Message.Contains("bicep.version", StringComparison.OrdinalIgnoreCase);
                    var code = isBicepVersionError
                        ? DependencyErrorCodes.BicepVersionInvalid
                        : DependencyErrorCodes.ConfigReadFailed;

                    DependencyLocation? location = new(relConfigPath, 1, 1);
                    if (isBicepVersionError &&
                        ReadConfigContent(configFileUri) is { } cfgText &&
                        BicepConfigJsonEditor.TryFindBicepVersion(cfgText) is { } versionLoc)
                    {
                        location = new DependencyLocation(relConfigPath, versionLoc.Line, versionLoc.Column);
                    }

                    AddUniqueError(errors, seenErrors, new DependencyError(code, diag.Message, location));
                }
            }

            // Record bicep.version pin from the declaring config file.
            if (effectiveConfig.Compiler.Version is { } versionRange &&
                effectiveConfig.Compiler.DeclaringConfigUri is { } declaringUri &&
                !cliPinsByConfigUri.ContainsKey(declaringUri))
            {
                var relConfigPath = DependencyPathMatcher.GetNormalizedRelativePath(declaringUri, workingDirectoryUri);
                var configText = ReadConfigContent(declaringUri);
                var jsonLoc = configText is not null ? BicepConfigJsonEditor.TryFindBicepVersion(configText) : null;
                var rawConstraint = jsonLoc?.Value ?? versionRange.ToString();
                var line = jsonLoc?.Line ?? 1;
                var column = jsonLoc?.Column ?? 1;

                cliPinsByConfigUri[declaringUri] = new DiscoveredCliPinSite(
                    declaringUri,
                    relConfigPath,
                    isExcluded(relConfigPath),
                    rawConstraint,
                    versionRange,
                    line,
                    column,
                    jsonLoc);
            }

            // Collect implicit extensions from bicepconfig.json.
            if (implicitExtensionsByFile.TryGetValue(sourceFile.FileHandle.Uri, out var implicitExts))
            {
                foreach (var implicitExt in implicitExts)
                {
                    if (implicitExt.Dependency is ArtifactDependency.Failed failedImplicit)
                    {
                        var diag = failedImplicit.Error(DiagnosticBuilder.ForPosition(TextSpan.Nil));
                        var errorUri = effectiveConfig.Extensions.TryGetExtensionSource(implicitExt.Name).IsSuccess(out var failedEntry) &&
                            failedEntry.DeclaringConfigUri is { } failedConfigUri
                                ? failedConfigUri
                                : sourceFile.FileHandle.Uri;
                        var relErrPath = DependencyPathMatcher.GetNormalizedRelativePath(errorUri, workingDirectoryUri);
                        AddUniqueError(
                            errors,
                            seenErrors,
                            new DependencyError(
                                DependencyErrorCodes.InvalidInput,
                                diag.Message,
                                new DependencyLocation(relErrPath, 1, 1)));
                        continue;
                    }

                    if (implicitExt.Dependency?.Reference is not RemoteArtifactReference remoteRef)
                    {
                        continue;
                    }

                    if (!effectiveConfig.Extensions.TryGetExtensionSource(implicitExt.Name).IsSuccess(out var extEntry) ||
                        extEntry.BuiltIn ||
                        extEntry.DeclaringConfigUri is not { } extConfigUri)
                    {
                        continue;
                    }

                    TryAddConfigExtensionSite(
                        configExtensionSitesByKey,
                        extConfigUri,
                        implicitExt.Name,
                        extEntry.Value,
                        remoteRef,
                        workingDirectoryUri,
                        isExcluded,
                        ReadConfigContent);
                }
            }
        }

        // Collect all syntax-based artifact references across reachable files.
        foreach (var (syntax, dependency) in allArtifactLookups)
        {
            var sourceFile = dependency.ReferencingFile;

            if (dependency is ArtifactDependency.Failed failed)
            {
                var span = syntax.Path?.Span ?? (syntax as SyntaxBase)?.Span ?? TextSpan.Nil;
                var diag = failed.Error(DiagnosticBuilder.ForPosition(span));
                var relFailedPath = DependencyPathMatcher.GetNormalizedRelativePath(sourceFile.FileHandle.Uri, workingDirectoryUri);
                var (failedLine, failedCol) = TextCoordinateConverter.GetPosition(sourceFile.LineStarts, span.Position);

                AddUniqueError(
                    errors,
                    seenErrors,
                    new DependencyError(
                        DependencyErrorCodes.InvalidInput,
                        diag.Message,
                        new DependencyLocation(relFailedPath, failedLine + 1, failedCol + 1)));

                if (syntax.Path is StringSyntax failedPathSyntax &&
                    failedPathSyntax.TryGetLiteralValue() is { } failedRawRef &&
                    (failed.Reference is RemoteArtifactReference || IsRemoteArtifactReferenceText(failedRawRef)))
                {
                    var (failedName, failedVersion) = ExtractFailedReferenceIdentity(failed.Reference, failedRawRef);
                    var failedDepType = syntax is ExtensionDeclarationSyntax
                        ? ArtifactDependencyType.Extension
                        : ArtifactDependencyType.Module;
                    artifactSites.Add(new DiscoveredArtifactSite(
                        sourceFile.FileHandle.Uri,
                        relFailedPath,
                        isExcluded(relFailedPath),
                        failedDepType,
                        failedName,
                        failedRawRef,
                        failedVersion,
                        DependencyOccurrenceStatus.Error,
                        UnsupportedReason: null,
                        failedLine + 1,
                        failedCol + 1,
                        failedPathSyntax.Span,
                        JsonStringLocation: null,
                        OciReference: failed.Reference as OciArtifactReference));
                }

                continue;
            }

            if (dependency.Reference is not RemoteArtifactReference remoteRef)
            {
                continue;
            }

            // `extension <alias>` declares its OCI reference in bicepconfig.json, not in the .bicep file.
            if (syntax is ExtensionDeclarationSyntax { SpecificationString: IdentifierSyntax identifier })
            {
                var config = configurationManager.GetConfigurationChain(sourceFile.FileHandle.Uri).GetEffectiveConfiguration();
                if (config.Extensions.TryGetExtensionSource(identifier.IdentifierName).IsSuccess(out var extEntry) &&
                    !extEntry.BuiltIn &&
                    extEntry.DeclaringConfigUri is { } extConfigUri)
                {
                    TryAddConfigExtensionSite(
                        configExtensionSitesByKey,
                        extConfigUri,
                        identifier.IdentifierName,
                        extEntry.Value,
                        remoteRef,
                        workingDirectoryUri,
                        isExcluded,
                        ReadConfigContent);
                }

                continue;
            }

            if (syntax.Path is not StringSyntax pathSyntax ||
                pathSyntax.TryGetLiteralValue() is not { } rawReference)
            {
                continue;
            }

            var relPath = DependencyPathMatcher.GetNormalizedRelativePath(sourceFile.FileHandle.Uri, workingDirectoryUri);
            var (zeroLine, zeroCol) = TextCoordinateConverter.GetPosition(sourceFile.LineStarts, pathSyntax.Span.Position);
            var isTestDeclaration = syntax is TestDeclarationSyntax;

            artifactSites.Add(CreateArtifactSite(
                sourceFile.FileHandle.Uri,
                relPath,
                isExcluded(relPath),
                rawReference,
                remoteRef,
                zeroLine + 1,
                zeroCol + 1,
                pathSyntax.Span,
                jsonStringLocation: null,
                forceUnsupportedReason: isTestDeclaration ? DependencyUnsupportedReasons.ReferenceKindNotSupported : null));
        }

        artifactSites.AddRange(configExtensionSitesByKey.Values);

        return new WorkspaceDependencyScan(
            reachableFiles,
            [.. artifactSites],
            [.. cliPinsByConfigUri.Values],
            [.. errors],
            hasConfigOrVersionParseFailure);
    }

    private static void TryAddConfigExtensionSite(
        Dictionary<(IOUri ConfigUri, string Alias), DiscoveredArtifactSite> sitesByKey,
        IOUri configUri,
        string alias,
        string rawValue,
        RemoteArtifactReference remoteRef,
        IOUri workingDirectoryUri,
        Func<string, bool> isExcluded,
        Func<IOUri, string?> readConfigContent)
    {
        var key = (configUri, alias);
        if (sitesByKey.ContainsKey(key))
        {
            return;
        }

        var relPath = DependencyPathMatcher.GetNormalizedRelativePath(configUri, workingDirectoryUri);
        var configText = readConfigContent(configUri);
        var jsonLoc = configText is not null ? BicepConfigJsonEditor.TryFindExtensionEntry(configText, alias) : null;
        var line = jsonLoc?.Line ?? 1;
        var column = jsonLoc?.Column ?? 1;

        sitesByKey[key] = CreateArtifactSite(
            configUri,
            relPath,
            isExcluded(relPath),
            jsonLoc?.Value ?? rawValue,
            remoteRef,
            line,
            column,
            bicepStringSpan: null,
            jsonStringLocation: jsonLoc,
            forceUnsupportedReason: null);
    }

    private static DiscoveredArtifactSite CreateArtifactSite(
        IOUri fileUri,
        string relativeFilePath,
        bool isExcluded,
        string rawReference,
        RemoteArtifactReference remoteRef,
        int line,
        int column,
        TextSpan? bicepStringSpan,
        JsonStringLiteralLocation? jsonStringLocation,
        string? forceUnsupportedReason)
    {
        switch (remoteRef)
        {
            case OciArtifactReference ociRef:
                {
                    var depType = ociRef.Type == ArtifactType.Extension
                        ? ArtifactDependencyType.Extension
                        : ArtifactDependencyType.Module;
                    var canonicalName = $"br:{ociRef.Registry}/{ociRef.Repository}";

                    string status;
                    string? reason;
                    string? version;

                    if (forceUnsupportedReason is not null)
                    {
                        status = DependencyOccurrenceStatus.Unsupported;
                        reason = forceUnsupportedReason;
                        version = ociRef.Tag;
                    }
                    else if (ociRef.Digest is not null)
                    {
                        status = DependencyOccurrenceStatus.Unsupported;
                        reason = DependencyUnsupportedReasons.DigestReference;
                        version = null;
                    }
                    else if (ociRef.Tag is null || !StrictSemVer.TryParse(ociRef.Tag, out _))
                    {
                        status = DependencyOccurrenceStatus.Unsupported;
                        reason = DependencyUnsupportedReasons.NonComparableTag;
                        version = ociRef.Tag;
                    }
                    else
                    {
                        status = DependencyOccurrenceStatus.Checked;
                        reason = null;
                        version = ociRef.Tag;
                    }

                    return new DiscoveredArtifactSite(
                        fileUri,
                        relativeFilePath,
                        isExcluded,
                        depType,
                        canonicalName,
                        rawReference,
                        version,
                        status,
                        reason,
                        line,
                        column,
                        bicepStringSpan,
                        jsonStringLocation,
                        ociRef);
                }

            case TemplateSpecArtifactReference tsRef:
                {
                    var canonicalName = $"ts:{tsRef.SubscriptionId}/{tsRef.ResourceGroupName}/{tsRef.TemplateSpecName}";
                    var reason = forceUnsupportedReason ?? DependencyUnsupportedReasons.TemplateSpec;
                    return new DiscoveredArtifactSite(
                        fileUri,
                        relativeFilePath,
                        isExcluded,
                        ArtifactDependencyType.Module,
                        canonicalName,
                        rawReference,
                        Version: tsRef.Version,
                        DependencyOccurrenceStatus.Unsupported,
                        reason,
                        line,
                        column,
                        bicepStringSpan,
                        jsonStringLocation,
                        OciReference: null);
                }

            default:
                return new DiscoveredArtifactSite(
                    fileUri,
                    relativeFilePath,
                    isExcluded,
                    ArtifactDependencyType.Module,
                    remoteRef.FullyQualifiedReference,
                    rawReference,
                    Version: null,
                    DependencyOccurrenceStatus.Unsupported,
                    forceUnsupportedReason ?? DependencyUnsupportedReasons.ReferenceKindNotSupported,
                    line,
                    column,
                    bicepStringSpan,
                    jsonStringLocation,
                    OciReference: null);
        }
    }

    private async Task<ImmutableArray<DependencyEntry>> BuildArtifactDependenciesAsync(
        ImmutableArray<DiscoveredArtifactSite> allSites,
        ImmutableArray<DependencyError>.Builder errors,
        CancellationToken cancellationToken)
    {
        var nonExcluded = allSites.Where(s => !s.IsExcluded).ToImmutableArray();
        if (nonExcluded.IsEmpty)
        {
            return [];
        }

        var groups = nonExcluded
            .GroupBy(s => (s.DependencyType, s.CanonicalName))
            .ToImmutableArray();

        using var semaphore = new SemaphoreSlim(MaxConcurrentRegistryQueries, MaxConcurrentRegistryQueries);

        var tasks = groups.Select(async group =>
        {
            var sites = group
                .OrderBy(s => s.RelativeFilePath, StringComparer.Ordinal)
                .ThenBy(s => s.Line)
                .ThenBy(s => s.Column)
                .ToImmutableArray();

            var checkedSites = sites.Where(s => s.Status == DependencyOccurrenceStatus.Checked).ToImmutableArray();
            ArtifactVersionLookupResult? lookupResult = null;

            if (!checkedSites.IsEmpty)
            {
                var representative = checkedSites[0];
                if (representative.OciReference is { } ociRef)
                {
                    var minVersion = StrictSemVer
                        .ParseAndSortAscending(checkedSites.Select(s => s.Version).WhereNotNull())
                        .Select(x => x.Version)
                        .FirstOrDefault();

                    await semaphore.WaitAsync(cancellationToken);
                    try
                    {
                        lookupResult = await artifactVersionProvider.ListVersionsAsync(
                            ociRef.Context.Cloud,
                            ociRef.Registry,
                            ociRef.Repository,
                            ociRef.UseOrasSdk,
                            minVersion,
                            cancellationToken);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }
            }

            var lookupError = lookupResult?.Error;
            var versions = lookupResult?.Versions ?? [];

            var occurrences = sites.Select(site =>
            {
                var location = new DependencyLocation(site.RelativeFilePath, site.Line, site.Column);
                if (site.Status == DependencyOccurrenceStatus.Checked && lookupError is not null)
                {
                    return new DependencyOccurrence(
                        location,
                        site.RawReference,
                        site.Version,
                        DependencyOccurrenceStatus.Error);
                }

                return new DependencyOccurrence(
                    location,
                    site.RawReference,
                    site.Version,
                    site.Status,
                    site.UnsupportedReason);
            }).ToImmutableArray();

            var entry = new DependencyEntry(
                DependencyKind.Artifacts,
                group.Key.DependencyType,
                group.Key.CanonicalName,
                versions,
                occurrences);

            var errorWithLocation = lookupError is not null
                ? lookupError with
                {
                    Location = new DependencyLocation(checkedSites[0].RelativeFilePath, checkedSites[0].Line, checkedSites[0].Column)
                }
                : null;

            return (Entry: entry, Error: errorWithLocation);
        });

        var results = await Task.WhenAll(tasks);
        var entries = ImmutableArray.CreateBuilder<DependencyEntry>(results.Length);
        foreach (var (entry, error) in results)
        {
            entries.Add(entry);
            if (error is not null)
            {
                errors.Add(error);
            }
        }

        return entries.ToImmutable();
    }

    private async Task<(BicepCliStatus Status, ImmutableArray<ArtifactVersionInfo> Versions, bool LookupFailed)> EvaluateBicepCliAsync(
        WorkspaceDependencyScan scan,
        string runningVersion,
        ImmutableArray<DependencyError>.Builder errors,
        CancellationToken cancellationToken)
    {
        var constraints = scan.CliPinSites
            .GroupBy(p => p.RawConstraint, StringComparer.Ordinal)
            .Select(g => new BicepVersionConstraint(
                g.Key,
                [.. g.Select(p => p.RelativeFilePath).Order(StringComparer.Ordinal)]))
            .OrderBy(c => c.DeclaredIn[0], StringComparer.Ordinal)
            .ThenBy(c => c.Constraint, StringComparer.Ordinal)
            .ToImmutableArray();

        if (scan.HasConfigOrVersionParseFailure)
        {
            return (new BicepCliStatus(runningVersion, constraints, Satisfied: null, Resolved: null, DownloadUrl: null), [], false);
        }

        if (scan.CliPinSites.IsEmpty)
        {
            return (new BicepCliStatus(runningVersion, [], Satisfied: true, Resolved: null, DownloadUrl: null), [], false);
        }

        // Compute intersection of all bicep.version constraints.
        VersionRange? overlap = null;
        foreach (var pin in scan.CliPinSites)
        {
            if (overlap is null)
            {
                overlap = pin.ParsedRange;
            }
            else if (!overlap.TryGetOverlap(pin.ParsedRange, out overlap))
            {
                errors.Add(new DependencyError(
                    DependencyErrorCodes.BicepVersionConflict,
                    $"Conflicting bicep.version constraints across configuration files: {string.Join(", ", constraints.Select(c => $"{string.Join(", ", c.DeclaredIn)} ({c.Constraint})"))}."));
                return (new BicepCliStatus(runningVersion, constraints, Satisfied: false, Resolved: null, DownloadUrl: null), [], false);
            }
        }

        var parsedRunning = SemanticVersion.TryParse(runningVersion, out var semRunning) ? semRunning : null;
        var satisfied = parsedRunning is not null && overlap is not null && overlap.IsSatisfiedBy(parsedRunning);

        var lookupResult = await cliReleaseProvider.ListReleasesAsync(cancellationToken);
        if (lookupResult.Error is not null)
        {
            errors.Add(lookupResult.Error);
            return (new BicepCliStatus(runningVersion, constraints, Satisfied: null, Resolved: null, DownloadUrl: null), [], true);
        }

        var versions = lookupResult.Releases
            .Select(r => new ArtifactVersionInfo(r.Version, r.PublishedAt))
            .ToImmutableArray();

        // Find the newest published CLI release satisfying the intersected constraint.
        string? resolved = null;
        if (overlap is not null)
        {
            for (var i = lookupResult.Releases.Length - 1; i >= 0; i--)
            {
                var release = lookupResult.Releases[i];
                if (SemanticVersion.TryParse(release.Version, out var releaseSemVer) && overlap.IsSatisfiedBy(releaseSemVer))
                {
                    resolved = release.Version;
                    break;
                }
            }
        }

        // The CDN /releases feed is truncated to the latest ~30 releases, so fall back to a HEAD check
        // for older exact version pins before declaring them missing.
        if (resolved is null &&
            overlap is { IsExactVersion: true } &&
            overlap.LowerBound?.Version is { } exactVersion &&
            await cliReleaseProvider.ReleaseExistsAsync(exactVersion.ToString(), cancellationToken))
        {
            resolved = exactVersion.ToString();
        }

        if (resolved is null)
        {
            errors.Add(new DependencyError(
                DependencyErrorCodes.BicepVersionNotFound,
                $"No published Bicep CLI release satisfies the configured bicep.version constraint '{overlap}'."));
            return (new BicepCliStatus(runningVersion, constraints, Satisfied: satisfied, Resolved: null, DownloadUrl: null), versions, false);
        }

        var downloadUrl = cliReleaseProvider.GetDownloadUrl(resolved);
        return (new BicepCliStatus(runningVersion, constraints, Satisfied: satisfied, Resolved: resolved, DownloadUrl: downloadUrl), versions, false);
    }

    public static string NormalizeRunningVersion(string rawVersion)
    {
        var parts = rawVersion.Split('.');
        if (parts.Length >= 3 &&
            int.TryParse(parts[0], out var major) &&
            int.TryParse(parts[1], out var minor) &&
            int.TryParse(parts[2], out var patch))
        {
            return $"{major}.{minor}.{patch}";
        }

        return rawVersion;
    }

    private static bool IsRemoteArtifactReferenceText(string rawReference)
        => rawReference.StartsWith("br:", StringComparison.OrdinalIgnoreCase) ||
            rawReference.StartsWith("br/", StringComparison.OrdinalIgnoreCase) ||
            rawReference.StartsWith("ts:", StringComparison.OrdinalIgnoreCase) ||
            rawReference.StartsWith("ts/", StringComparison.OrdinalIgnoreCase) ||
            rawReference.StartsWith("oci:", StringComparison.OrdinalIgnoreCase) ||
            rawReference.Contains("::", StringComparison.Ordinal);

    private static (string Name, string? Version) ExtractFailedReferenceIdentity(ArtifactReference? reference, string rawReference)
    {
        if (reference is OciArtifactReference ociRef)
        {
            return ($"br:{ociRef.Registry}/{ociRef.Repository}", ociRef.Tag);
        }

        if (reference is TemplateSpecArtifactReference tsRef)
        {
            return ($"ts:{tsRef.SubscriptionId}/{tsRef.ResourceGroupName}/{tsRef.TemplateSpecName}", tsRef.Version);
        }

        var atIndex = rawReference.IndexOf('@');
        if (atIndex > 0)
        {
            return (rawReference[..atIndex], null);
        }

        var lastColon = rawReference.LastIndexOf(':');
        var lastSlash = rawReference.LastIndexOf('/');
        if (lastColon > lastSlash && lastColon < rawReference.Length - 1)
        {
            return (rawReference[..lastColon], rawReference[(lastColon + 1)..]);
        }

        return (rawReference, null);
    }

    private static void AddUniqueError(
        List<DependencyError> errors,
        HashSet<(string Code, string Message, string? File, int? Line)> seen,
        DependencyError error)
    {
        if (seen.Add((error.Code, error.Message, error.Location?.File, error.Location?.Line)))
        {
            errors.Add(error);
        }
    }
}
