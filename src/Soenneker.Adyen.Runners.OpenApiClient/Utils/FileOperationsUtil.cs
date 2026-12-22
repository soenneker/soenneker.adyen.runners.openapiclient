using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.OpenApi;
using Soenneker.Extensions.String;
using Soenneker.Git.Util.Abstract;
using Soenneker.Adyen.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.Path.Abstract;
using System.Collections.Generic;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.OpenApi.Merger.Abstract;
using System.Runtime.InteropServices;

namespace Soenneker.Adyen.Runners.OpenApiClient.Utils;

public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private static readonly Action<ILogger, string, Exception?> _fileDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted file: {FilePath}");
    private static readonly Action<ILogger, string, Exception?> _directoryDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted empty directory: {DirectoryPath}");

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IConfiguration _configuration;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;
    private readonly IKiotaUtil _kiotaUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IPathUtil _pathUtil;
    private readonly IOpenApiMerger _openApiMerger;
    private readonly IOpenApiFixer _openApiFixer;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IConfiguration configuration, IGitUtil gitUtil, IDotnetUtil dotnetUtil,
        IFileUtil fileUtil, IDirectoryUtil directoryUtil, IPathUtil pathUtil, IOpenApiMerger openApiMerger, IKiotaUtil kiotaUtil,
        IOpenApiFixer openApiFixer)
    {
        _logger = logger;
        _configuration = configuration;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
        _kiotaUtil = kiotaUtil;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _pathUtil = pathUtil;
        _openApiMerger = openApiMerger;
        _openApiFixer = openApiFixer;
    }

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string gitDirectory = await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariantFast()}", cancellationToken: cancellationToken);

        string targetFilePath = Path.Combine(gitDirectory, "openapi.json");

        await _fileUtil.DeleteIfExists(targetFilePath, cancellationToken: cancellationToken);

        string openApiGitUrl = _configuration["Adyen:ClientGenerationUrl"] ?? "https://github.com/Adyen/adyen-openapi";

        string sourceDirectory = await _gitUtil.CloneToTempDirectory(NormalizeGitRepositoryUrl(openApiGitUrl), cancellationToken: cancellationToken);
        string latestJsonDirectory = await PrepareLatestJsonFiles(sourceDirectory, cancellationToken);

        OpenApiDocument merged = await _openApiMerger.MergeDirectory(latestJsonDirectory, cancellationToken);
        string json = _openApiMerger.ToJson(merged);

        await _fileUtil.Write(targetFilePath, json, true, cancellationToken);

        string fixedFilePath = Path.Combine(gitDirectory, "fixed.json");

        await _openApiFixer.Fix(targetFilePath, fixedFilePath, cancellationToken);

        await _kiotaUtil.EnsureInstalled(cancellationToken);

        string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);

        await DeleteAllExceptCsproj(srcDirectory, cancellationToken);

        await _kiotaUtil.Generate(fixedFilePath, "AdyenOpenApiClient", Constants.Library, gitDirectory, cancellationToken).NoSync();
        await _openApiFixer.SanitizeGeneratedEnumMembers(srcDirectory, cancellationToken).NoSync();

        await BuildAndPush(gitDirectory, cancellationToken).NoSync();
    }

    private async ValueTask<string> PrepareLatestJsonFiles(string sourceDirectory, CancellationToken cancellationToken)
    {
        string jsonSourceDirectory = Path.Combine(sourceDirectory, "json");

        if (!await _directoryUtil.Exists(jsonSourceDirectory, cancellationToken).NoSync())
            throw new DirectoryNotFoundException($"Adyen JSON directory was not found: '{jsonSourceDirectory}'.");

        string targetDirectory = await _pathUtil.GetUniqueTempDirectory("adyen-openapi-json", cancellationToken: cancellationToken).NoSync();

        List<string> jsonFiles = await _directoryUtil.GetFilesByExtension(jsonSourceDirectory, ".json", recursive: false, cancellationToken).NoSync();

        var latestFiles = SelectLatestFiles(jsonFiles);

        foreach (var latestFile in latestFiles.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string destinationPath = Path.Join(targetDirectory.AsSpan(), Path.GetFileName(latestFile.FilePath.AsSpan()));
            // Repair source schemas before the merger validates the combined document.
            await _openApiFixer.Fix(latestFile.FilePath, destinationPath, cancellationToken).NoSync();
        }

        _logger.LogInformation("Selected and fixed {Count} latest versioned Adyen JSON files from {SourceDirectory}", latestFiles.Count, jsonSourceDirectory);

        return targetDirectory;
    }

    private static Dictionary<string, (string FilePath, int Version)> SelectLatestFiles(List<string> jsonFiles)
    {
        var latestFiles = new Dictionary<string, (string FilePath, int Version)>(StringComparer.OrdinalIgnoreCase);
        var lookup = latestFiles.GetAlternateLookup<ReadOnlySpan<char>>();

        foreach (string path in jsonFiles)
        {
            ReadOnlySpan<char> fileName = Path.GetFileName(path.AsSpan());
            // A terminal LF was accepted by the original end anchor. Embedded LFs are not part of a name.
            if (!fileName.IsEmpty && fileName[^1] == '\n')
                fileName = fileName[..^1];

            if (fileName.Length < 9 || !fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                continue;

            ReadOnlySpan<char> stem = fileName[..^5];
            int separator = stem.LastIndexOf('-');
            if (separator <= 0 || separator > stem.Length - 3 || stem[separator + 1] is not ('v' or 'V'))
                continue;

            ReadOnlySpan<char> name = stem[..separator];
            ReadOnlySpan<char> digits = stem[(separator + 2)..];
            if (name.Contains('\n') || !IsVersion(digits))
                continue;

            int version = int.Parse(digits);
            ref var latest = ref CollectionsMarshal.GetValueRefOrAddDefault(lookup, name, out bool exists);
            if (!exists || version > latest.Version)
                latest = (path, version);
        }

        return latestFiles;
    }

    private static bool IsVersion(ReadOnlySpan<char> digits)
    {
        // Preserve the decimal-digit category of \d and int.Parse's overflow and format errors.
        foreach (char digit in digits)
        {
            if (!char.IsDigit(digit))
                return false;
        }

        return true;
    }

    private static string NormalizeGitRepositoryUrl(string url)
    {
        const string treeSegment = "/tree/";
        int treeIndex = url.IndexOf(treeSegment, StringComparison.OrdinalIgnoreCase);

        return treeIndex > -1 ? url[..treeIndex] : url;
    }

    /// <summary>
    /// Deletes all except csproj.
    /// </summary>
    /// <param name="directoryPath">The directory path.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async ValueTask DeleteAllExceptCsproj(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (!(await _directoryUtil.Exists(directoryPath, cancellationToken)))
        {
            _logger.LogWarning("Directory does not exist: {DirectoryPath}", directoryPath);
            return;
        }

        try
        {
            // Delete all files except .csproj
            List<string> files = await _directoryUtil.GetFilesByExtension(directoryPath, "", true, cancellationToken);
            foreach (string file in files)
            {
                if (!file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await _fileUtil.Delete(file, ignoreMissing: true, log: false, cancellationToken);
                        _fileDeleted(_logger, file, null);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to delete file: {FilePath}", file);
                    }
                }
            }

            // Delete all empty subdirectories
            List<string> dirs = await _directoryUtil.GetAllDirectoriesRecursively(directoryPath, cancellationToken);
            // Process children before parents without allocating LINQ sorting buffers.
            dirs.Sort(static (left, right) => right.Length.CompareTo(left.Length));
            foreach (string dir in dirs)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        await _directoryUtil.Delete(dir, cancellationToken);
                        _directoryDeleted(_logger, dir, null);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to delete directory: {DirectoryPath}", dir);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while cleaning the directory: {DirectoryPath}", directoryPath);
        }
    }

    private async ValueTask BuildAndPush(string gitDirectory, CancellationToken cancellationToken)
    {
        string projFilePath = Path.Combine(gitDirectory, "src", Constants.Library, $"{Constants.Library}.csproj");

        await _dotnetUtil.Restore(projFilePath, cancellationToken: cancellationToken);

        bool successful = await _dotnetUtil.Build(projFilePath, true, "Release", false, cancellationToken: cancellationToken);

        if (!successful)
        {
            _logger.LogError("Build was not successful, exiting...");
            return;
        }

        string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");
        string name = EnvironmentUtil.GetVariableStrict("GIT__NAME");
        string email = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");

        await _gitUtil.CommitAndPush(gitDirectory, $"Update {Constants.Library}", gitHubToken, name, email, cancellationToken);
    }
}
