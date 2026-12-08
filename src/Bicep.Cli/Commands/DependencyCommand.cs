// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.CommandLine;
using System.Diagnostics.CodeAnalysis;
using System.IO.Abstractions;
using Bicep.Cli.Arguments;
using Bicep.Cli.Constants;
using Bicep.Cli.Helpers;
using Bicep.Cli.Helpers.Dependencies;
using Bicep.Cli.Services;
using Bicep.Core.Dependencies;
using Bicep.Core.Exceptions;
using Bicep.Core.Utils;
using Bicep.IO.Abstraction;

namespace Bicep.Cli.Commands;

public enum DependencyOutputFormat
{
    Human,
    Json,
}

public class DependencyCommand(
    IOContext io,
    IFileSystem fileSystem,
    IEnvironment environment,
    InputOutputArgumentsResolver argumentsResolver,
    ExplicitConfigurationScopeFactory explicitConfigurationScopeFactory,
    DependencyDiscoveryService discoveryService,
    DependencyUpdateService updateService) : ICommand
{
    internal static Command CreateCommand(CommandLineBuilderContext context)
    {
        var command = new Command(
            CommandNames.Dependency,
            "[Experimental] Inspects and updates Bicep dependencies.")
        {
            CreateOutdatedCommand(context),
            CreateUpdateCommand(context),
        };

        return command;
    }

    private static Command CreateOutdatedCommand(CommandLineBuilderContext context)
    {
        var inputFileArgument = CommonArguments.OptionalInputFile("The path to an input .bicep or .bicepparam file.");
        var patternOption = new Option<string[]>(OptionNames.Pattern)
        {
            Description = "Selects input files matching a glob pattern. May be repeated. Cannot be used with the input file path.",
            Arity = ArgumentArity.OneOrMore,
            AllowMultipleArgumentsPerToken = false,
        };
        var kindOption = new Option<string?>(OptionNames.Kind)
        {
            Description = "Limits discovery to a dependency kind (artifacts or cli).",
        };
        var excludeOption = new Option<string[]>(OptionNames.Exclude)
        {
            Description = "Excludes files matching a glob pattern from results. May be repeated.",
            Arity = ArgumentArity.OneOrMore,
            AllowMultipleArgumentsPerToken = false,
        };
        var configOption = CommonOptions.Config();
        var formatOption = new Option<string?>(OptionNames.Format)
        {
            Description = "Output format (human or json). Defaults to human.",
        };

        var command = new Command(
            CommandNames.DependencyOutdated,
            "[Experimental] Lists dependencies with available versions.")
        {
            inputFileArgument,
            patternOption,
            kindOption,
            excludeOption,
            configOption,
            formatOption,
        };

        command.SetAction((result, ct) =>
        {
            var handler = context.GetCommand<DependencyCommand>();
            return handler.RunOutdatedAsync(
                inputFile: result.GetValue(inputFileArgument),
                patterns: result.GetValue(patternOption) ?? [],
                kind: result.GetValue(kindOption),
                excludes: result.GetValue(excludeOption) ?? [],
                configPath: result.GetValue(configOption),
                format: result.GetValue(formatOption),
                cancellationToken: ct);
        });

        return command;
    }

    private static Command CreateUpdateCommand(CommandLineBuilderContext context)
    {
        var firstPositional = new Argument<string?>("file-or-dependency")
        {
            Description = "The input file path (when not using --pattern) or the target dependency (<name>:<version> or bicep@<version>).",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var secondPositional = new Argument<string?>("dependency")
        {
            Description = "The target dependency (<name>:<version> or bicep@<version>) when specifying an input file path.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var patternOption = new Option<string[]>(OptionNames.Pattern)
        {
            Description = "Selects input files matching a glob pattern. May be repeated. Cannot be used with the input file path.",
            Arity = ArgumentArity.OneOrMore,
            AllowMultipleArgumentsPerToken = false,
        };
        var fromOption = new Option<string?>(OptionNames.From)
        {
            Description = "Updates only occurrences currently matching this version.",
        };
        var excludeOption = new Option<string[]>(OptionNames.Exclude)
        {
            Description = "Excludes files matching a glob pattern from updates. May be repeated.",
            Arity = ArgumentArity.OneOrMore,
            AllowMultipleArgumentsPerToken = false,
        };
        var configOption = CommonOptions.Config();
        var formatOption = new Option<string?>(OptionNames.Format)
        {
            Description = "Output format (human or json). Defaults to human.",
        };

        var command = new Command(
            CommandNames.DependencyUpdate,
            "[Experimental] Updates a dependency version in place.")
        {
            firstPositional,
            secondPositional,
            patternOption,
            fromOption,
            excludeOption,
            configOption,
            formatOption,
        };

        command.SetAction((result, ct) =>
        {
            var handler = context.GetCommand<DependencyCommand>();
            return handler.RunUpdateAsync(
                firstPositional: result.GetValue(firstPositional),
                secondPositional: result.GetValue(secondPositional),
                patterns: result.GetValue(patternOption) ?? [],
                fromVersion: result.GetValue(fromOption),
                excludes: result.GetValue(excludeOption) ?? [],
                configPath: result.GetValue(configOption),
                format: result.GetValue(formatOption),
                cancellationToken: ct);
        });

        return command;
    }

    public async Task<int> RunOutdatedAsync(
        string? inputFile,
        string[] patterns,
        string? kind,
        string[] excludes,
        string? configPath,
        string? format,
        CancellationToken cancellationToken)
    {
        var runningVersion = environment.CurrentVersion.Version;

        if (!TryParseFormat(format, out var outputFormat, out var formatError))
        {
            await WriteErrorHumanAsync(formatError);
            return 1;
        }

        if (!TryParseKind(kind, out var kindFilter, out var kindError))
        {
            return await WriteOutdatedErrorAsync(outputFormat, runningVersion, kindError);
        }

        if (!TryValidateExcludes(excludes, out var excludeError))
        {
            return await WriteOutdatedErrorAsync(outputFormat, runningVersion, excludeError);
        }

        if (!TryResolveEntryPoints(inputFile, patterns, out var entryPointUris, out var inputError))
        {
            return await WriteOutdatedErrorAsync(outputFormat, runningVersion, inputError);
        }

        IDisposable? configScope = null;
        try
        {
            try
            {
                configScope = explicitConfigurationScopeFactory.CreateScope(configPath);
            }
            catch (BicepException ex)
            {
                return await WriteOutdatedErrorAsync(
                    outputFormat,
                    runningVersion,
                    new DependencyError(DependencyErrorCodes.ConfigReadFailed, ex.Message));
            }

            var request = new DependencyDiscoveryRequest(
                EntryPointUris: entryPointUris,
                WorkingDirectoryUri: GetWorkingDirectoryUri(),
                KindFilter: kindFilter,
                ExcludePatterns: [.. excludes],
                RunningBicepVersion: runningVersion);

            var result = await discoveryService.DiscoverAsync(request, cancellationToken);

            if (outputFormat == DependencyOutputFormat.Json)
            {
                await io.Output.Writer.WriteLineAsync(DependencyOutputJsonSerializer.SerializeOutdated(result));
            }
            else if (result.Errors.IsEmpty || result.Dependencies.Length > 0)
            {
                await io.Output.Writer.WriteAsync(DependencyHumanFormatter.FormatOutdated(result));
            }

            foreach (var error in result.Errors)
            {
                await io.Error.Writer.WriteLineAsync(DependencyHumanFormatter.FormatError(error));
            }

            return result.Errors.IsEmpty ? 0 : 1;
        }
        finally
        {
            configScope?.Dispose();
        }
    }

    public async Task<int> RunUpdateAsync(
        string? firstPositional,
        string? secondPositional,
        string[] patterns,
        string? fromVersion,
        string[] excludes,
        string? configPath,
        string? format,
        CancellationToken cancellationToken)
    {
        if (!TryParseFormat(format, out var outputFormat, out var formatError))
        {
            await WriteErrorHumanAsync(formatError);
            return 1;
        }

        string? inputFile;
        string? targetDependency;

        if (patterns.Length > 0)
        {
            if (secondPositional is not null)
            {
                return await WriteUpdateErrorAsync(
                    outputFormat,
                    new DependencyError(DependencyErrorCodes.InvalidInput, "The input file path and --pattern parameter cannot both be specified."));
            }

            if (string.IsNullOrWhiteSpace(firstPositional))
            {
                return await WriteUpdateErrorAsync(
                    outputFormat,
                    new DependencyError(DependencyErrorCodes.InvalidInput, "A target dependency (<name>:<version> or bicep@<version>) must be specified."));
            }

            inputFile = null;
            targetDependency = firstPositional;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(firstPositional) || string.IsNullOrWhiteSpace(secondPositional))
            {
                return await WriteUpdateErrorAsync(
                    outputFormat,
                    new DependencyError(DependencyErrorCodes.InvalidInput, "Specify either '<file> <dependency>' or '--pattern <glob> <dependency>'."));
            }

            inputFile = firstPositional;
            targetDependency = secondPositional;
        }

        if (!TryValidateExcludes(excludes, out var excludeError))
        {
            return await WriteUpdateErrorAsync(outputFormat, excludeError);
        }

        if (!TryResolveEntryPoints(inputFile, patterns, out var entryPointUris, out var inputError))
        {
            return await WriteUpdateErrorAsync(outputFormat, inputError);
        }

        IDisposable? configScope = null;
        try
        {
            try
            {
                configScope = explicitConfigurationScopeFactory.CreateScope(configPath);
            }
            catch (BicepException ex)
            {
                return await WriteUpdateErrorAsync(
                    outputFormat,
                    new DependencyError(DependencyErrorCodes.ConfigReadFailed, ex.Message));
            }

            var request = new DependencyUpdateRequest(
                EntryPointUris: entryPointUris,
                WorkingDirectoryUri: GetWorkingDirectoryUri(),
                TargetDependency: targetDependency,
                FromVersion: fromVersion,
                ExcludePatterns: [.. excludes]);

            var result = await updateService.UpdateAsync(request, cancellationToken);

            if (outputFormat == DependencyOutputFormat.Json)
            {
                await io.Output.Writer.WriteLineAsync(DependencyOutputJsonSerializer.SerializeUpdate(result));
            }
            else
            {
                var humanOutput = DependencyHumanFormatter.FormatUpdate(result);
                if (humanOutput.Length > 0)
                {
                    await io.Output.Writer.WriteAsync(humanOutput);
                }
            }

            foreach (var error in result.Errors)
            {
                await io.Error.Writer.WriteLineAsync(DependencyHumanFormatter.FormatError(error));
            }

            return result.Errors.IsEmpty ? 0 : 1;
        }
        finally
        {
            configScope?.Dispose();
        }
    }

    private bool TryResolveEntryPoints(
        string? inputFile,
        string[] patterns,
        out ImmutableArray<IOUri> entryPoints,
        [NotNullWhen(false)] out DependencyError? error)
    {
        entryPoints = [];

        if (inputFile is not null && patterns.Length > 0)
        {
            error = new DependencyError(DependencyErrorCodes.InvalidInput, "The input file path and --pattern parameter cannot both be specified.");
            return false;
        }

        if (inputFile is null && patterns.Length == 0)
        {
            error = new DependencyError(DependencyErrorCodes.InvalidInput, "Either an input file path or --pattern must be specified.");
            return false;
        }

        try
        {
            if (inputFile is not null)
            {
                var inputUri = argumentsResolver.PathToUri(inputFile);
                ArgumentHelper.ValidateBicepOrBicepParamFile(inputUri);
                if (!fileSystem.File.Exists(inputUri.GetFilePath()))
                {
                    error = new DependencyError(DependencyErrorCodes.InvalidInput, $"Could not find input file \"{inputFile}\".");
                    return false;
                }

                entryPoints = [inputUri];
                error = null;
                return true;
            }

            var uniqueUris = new HashSet<IOUri>();
            foreach (var pattern in patterns)
            {
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    error = new DependencyError(DependencyErrorCodes.InvalidInput, "The --pattern argument cannot be empty.");
                    return false;
                }

                var (rootUri, relativePaths) = argumentsResolver.ResolveFilePattern(pattern);
                foreach (var relativePath in relativePaths)
                {
                    var uri = rootUri.Resolve(relativePath);
                    ArgumentHelper.ValidateBicepOrBicepParamFile(uri);
                    uniqueUris.Add(uri);
                }
            }

            if (uniqueUris.Count == 0)
            {
                error = new DependencyError(DependencyErrorCodes.InvalidInput, "The --pattern argument(s) matched zero files.");
                return false;
            }

            entryPoints = [.. uniqueUris.OrderBy(u => u.ToString(), StringComparer.Ordinal)];
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is BicepException or CommandLineException)
        {
            error = new DependencyError(DependencyErrorCodes.InvalidInput, ex.Message);
            return false;
        }
    }

    private static bool TryValidateExcludes(string[] excludes, [NotNullWhen(false)] out DependencyError? error)
    {
        if (excludes.Any(string.IsNullOrWhiteSpace))
        {
            error = new DependencyError(DependencyErrorCodes.InvalidInput, "The --exclude argument cannot be empty.");
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryParseFormat(string? format, out DependencyOutputFormat outputFormat, [NotNullWhen(false)] out DependencyError? error)
    {
        if (string.IsNullOrEmpty(format) || string.Equals(format, "human", StringComparison.OrdinalIgnoreCase))
        {
            outputFormat = DependencyOutputFormat.Human;
            error = null;
            return true;
        }

        if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            outputFormat = DependencyOutputFormat.Json;
            error = null;
            return true;
        }

        outputFormat = DependencyOutputFormat.Human;
        error = new DependencyError(DependencyErrorCodes.InvalidInput, $"Invalid --format value '{format}'. Expected 'human' or 'json'.");
        return false;
    }

    private static bool TryParseKind(string? kind, out DependencyKindFilter kindFilter, [NotNullWhen(false)] out DependencyError? error)
    {
        if (string.IsNullOrEmpty(kind))
        {
            kindFilter = DependencyKindFilter.All;
            error = null;
            return true;
        }

        if (string.Equals(kind, "artifacts", StringComparison.OrdinalIgnoreCase))
        {
            kindFilter = DependencyKindFilter.Artifacts;
            error = null;
            return true;
        }

        if (string.Equals(kind, "cli", StringComparison.OrdinalIgnoreCase))
        {
            kindFilter = DependencyKindFilter.Cli;
            error = null;
            return true;
        }

        kindFilter = DependencyKindFilter.All;
        error = new DependencyError(DependencyErrorCodes.InvalidInput, $"Invalid --kind value '{kind}'. Expected 'artifacts' or 'cli'.");
        return false;
    }

    private IOUri GetWorkingDirectoryUri()
    {
        var cwd = fileSystem.Directory.GetCurrentDirectory();
        var sep = fileSystem.Path.DirectorySeparatorChar;
        var altSep = fileSystem.Path.AltDirectorySeparatorChar;
        if (!cwd.EndsWith(sep) && !cwd.EndsWith(altSep))
        {
            cwd += sep;
        }

        return IOUri.FromFilePath(cwd);
    }

    private async Task<int> WriteOutdatedErrorAsync(DependencyOutputFormat format, string runningVersion, DependencyError error)
    {
        if (format == DependencyOutputFormat.Json)
        {
            await io.Output.Writer.WriteLineAsync(DependencyOutputJsonSerializer.SerializeOutdatedError(runningVersion, error));
        }

        await WriteErrorHumanAsync(error);
        return 1;
    }

    private async Task<int> WriteUpdateErrorAsync(DependencyOutputFormat format, DependencyError error)
    {
        if (format == DependencyOutputFormat.Json)
        {
            await io.Output.Writer.WriteLineAsync(DependencyOutputJsonSerializer.SerializeUpdateError(error));
        }

        await WriteErrorHumanAsync(error);
        return 1;
    }

    private Task WriteErrorHumanAsync(DependencyError error)
        => io.Error.Writer.WriteLineAsync(DependencyHumanFormatter.FormatError(error));
}
