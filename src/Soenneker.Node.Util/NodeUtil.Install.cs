using Microsoft.Extensions.Logging;
using Soenneker.Extensions.String;
using Soenneker.Extensions.ValueTask;
using Soenneker.Dictionaries.Singletons;
using Soenneker.Node.Util.Abstract;
using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;
using Soenneker.Hashing.XxHash;
using Soenneker.Locks.Files;
using Soenneker.Utils.Runtime;

namespace Soenneker.Node.Util;

public sealed partial class NodeUtil
{
    private const string _npmMarkerFileName = "npm-install.lockhash";
    private static readonly SingletonDictionary<NpmInstallCacheEntry, NpmInstallRequest> _npmInstalls = new(
        static (directory, request, cancellationToken) => request.Owner.RunNpmInstall(directory, request, cancellationToken));
    
    private static string GetMarkerPath(string directory) =>
        Path.Combine(directory, _npmMarkerFileName);

    private static string GetNodeModulesPath(string directory) =>
        Path.Combine(directory, "node_modules");

    private static string GetPackageLockPath(string directory) =>
        Path.Combine(directory, "package-lock.json");

    private static string GetShrinkwrapPath(string directory) =>
        Path.Combine(directory, "npm-shrinkwrap.json");

    private static string GetPackageJsonPath(string directory) =>
        Path.Combine(directory, "package.json");

    private static string GetNpmInstallCacheKey(string directory)
    {
        directory = Path.TrimEndingDirectorySeparator(directory);

        return RuntimeUtil.IsWindows() ? directory.ToUpperInvariant() : directory;
    }

    private const string _defaultMinimumVersion = "24";

    public async ValueTask<string> EnsureInstalled(string? minVersion = _defaultMinimumVersion, bool installIfMissing = true, CancellationToken cancellationToken = default)
    {
        if (minVersion.IsNullOrWhiteSpace())
        {
            if (_logger.IsEnabled(LogLevel.Information))
                _logger.LogInformation("Ensuring Node.js {Version} is installed.", "any");

            if (await TryLocateAny(cancellationToken).NoSync() is { } anyPath)
            {
                await LogVersion(anyPath, cancellationToken);
                return anyPath;
            }

            if (installIfMissing)
            {
                await TryInstall(null, cancellationToken).NoSync();

                if (await TryLocateAny(cancellationToken).NoSync() is { } installedAny)
                {
                    await LogVersion(installedAny, cancellationToken);
                    return installedAny;
                }
            }

            throw new InvalidOperationException("Node.js not found.");
        }

        return (await EnsureVersion(minVersion, installIfMissing, cancellationToken).NoSync()).Path;
    }

    private async ValueTask<(string Path, ReadOnlyMemory<char> Version)> EnsureVersion(string minVersion, bool installIfMissing,
        CancellationToken cancellationToken)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Ensuring Node.js {Version} is installed.", minVersion);

        if (!TryParseVersion(minVersion, out Version? required))
            throw new ArgumentException($"Bad version string \"{minVersion}\".", nameof(minVersion));

        var result = await LocateVersion(required!, cancellationToken).NoSync();
        if (result is null && installIfMissing)
        {
            await TryInstall(required!, cancellationToken).NoSync();
            result = await LocateVersion(required!, cancellationToken).NoSync();
        }

        if (result is not { } found)
            throw new InvalidOperationException($"Node.js {minVersion} not found.");

        cancellationToken.ThrowIfCancellationRequested();
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Node.js found at {Path}, version {Version}.", found.Path, found.Version.ToString());

        return found;
    }

    public async ValueTask TryInstall(Version? version, CancellationToken cancellationToken = default)
    {
        // Use a stable path across callers; never delete the lock file on release.
        string lockPath = RuntimeUtil.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "soenneker-node-install.lock")
            : "/tmp/soenneker-node-install.lock";
        await using FileLockLease installLock = await new FileLock(lockPath)
            .Acquire(TimeSpan.FromMinutes(20), cancellationToken).NoSync();

        // Another installer may have completed while this caller waited.
        if (await TryLocate(version?.ToString(), cancellationToken).NoSync() is not null)
            return;

        bool latest = version is null;
        int major = version?.Major ?? 0;
        var ver = major.ToString();

        if (RuntimeUtil.IsLinux())
        {
            await InstallLinux(version, cancellationToken).NoSync();
        }
        else if (RuntimeUtil.IsWindows())
        {
            string wingetId = latest ? "OpenJS.NodeJS" : $"OpenJS.NodeJS.{major}";
            string wingetArgs = latest
                ? "install --exact --id OpenJS.NodeJS --silent --disable-interactivity --accept-source-agreements --accept-package-agreements --source winget"
                : $"install --exact --id {wingetId} --silent --disable-interactivity --accept-source-agreements --accept-package-agreements --source winget";

            if (await _processUtil.CommandExistsAndRuns("winget", "--version", _existsTimeout, cancellationToken).NoSync())
            {
                try
                {
                    await _processUtil.StartAndGetOutput(
                        "winget",
                        wingetArgs,
                        "",
                        _installTimeoutWin,
                        cancellationToken
                    ).NoSync();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (_logger.IsEnabled(LogLevel.Warning))
                        _logger.LogWarning(ex, "winget install {WingetId} failed (node may already be installed or install may require elevation).", wingetId);
                }
            }
            else if (await _processUtil.CommandExistsAndRuns("choco", "--version", _existsTimeout, cancellationToken).NoSync())
            {
                try
                {
                    string chocoArgs = latest
                        ? "install nodejs -y --no-progress"
                        : $"install nodejs --version {major}.0.0 -y --no-progress";

                    await _processUtil.StartAndGetOutput(
                        "choco",
                        chocoArgs,
                        "",
                        _installTimeoutWin,
                        cancellationToken
                    ).NoSync();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (_logger.IsEnabled(LogLevel.Warning))
                        _logger.LogWarning(ex, "choco install nodejs failed (node may already be installed or install may require elevation).");
                }
            }
            else
            {
                throw new InvalidOperationException("Neither winget nor Chocolatey is available to install Node.js on this runner.");
            }
        }
        else if (RuntimeUtil.IsMacOs())
        {
            try
            {
                string brewArgs = latest ? "install node" : $"install node@{ver}";
                await _processUtil.StartAndGetOutput(
                    "brew",
                    brewArgs,
                    "",
                    _installTimeoutMac,
                    cancellationToken
                ).NoSync();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                    _logger.LogWarning(ex, "brew install node failed (node may already be installed).");
            }
        }
    }

    public async ValueTask<string> NpmInstall(
        string directory,
        bool cleanInstall = false,          // true => npm ci, false => npm install
        bool omitDevDependencies = false,   // adds --omit=dev
        bool ignoreScripts = false,         // adds --ignore-scripts
        bool noAudit = true,                // adds --no-audit (default true)
        bool noFund = true,                 // adds --no-fund (default true)
        bool skipIfUpToDate = true,         // <--- NEW
        CancellationToken cancellationToken = default)
    {
        if (directory.IsNullOrWhiteSpace())
            throw new ArgumentException("Directory is required.", nameof(directory));

        directory = Path.GetFullPath(directory);

        if (!await _directoryUtil.Exists(directory, cancellationToken).NoSync())
            throw new DirectoryNotFoundException($"Directory not found: {directory}");

        var (nodePath, version) = await EnsureVersion(_defaultMinimumVersion, installIfMissing: true, cancellationToken).NoSync();
        NpmCommand npm = await ResolveNpmCommand(nodePath, cancellationToken).NoSync();
        string nodeVersion = version.ToString();
        string npmVersion = (await npm.Run("--version", directory, _probeTimeout, cancellationToken).NoSync()).Trim();
        string? fingerprint = await ComputeNpmInstallFingerprint(directory, cleanInstall, omitDevDependencies, ignoreScripts, nodeVersion, npmVersion,
            cancellationToken).NoSync();

        bool cacheIsCurrent = skipIfUpToDate && fingerprint is not null &&
                              await IsNpmInstallUpToDate(directory, fingerprint, cancellationToken).NoSync();
        string requestKey = skipIfUpToDate && fingerprint is not null ? fingerprint : Guid.NewGuid().ToString("N");
        string directoryKey = GetNpmInstallCacheKey(directory);
        var request = new NpmInstallRequest(this, requestKey, npm, nodeVersion, npmVersion, fingerprint, cleanInstall, omitDevDependencies, ignoreScripts,
            noAudit, noFund, skipIfUpToDate);

        if (_npmInstalls.TryGet(directoryKey, out NpmInstallCacheEntry? cached) && cached is not null &&
            (!cacheIsCurrent || cached.RequestKey != requestKey))
            await _npmInstalls.Evict(directoryKey, cancellationToken).NoSync();

        while (true)
        {
            NpmInstallCacheEntry result = await _npmInstalls.Get(directoryKey, request, cancellationToken).NoSync();

            if (result.RequestKey == requestKey)
                return result.Output;

            await _npmInstalls.Evict(directoryKey, cancellationToken).NoSync();
        }
    }

    private async ValueTask<NpmInstallCacheEntry> RunNpmInstall(string directory, NpmInstallRequest request, CancellationToken cancellationToken)
    {
        if (_logger.IsEnabled(LogLevel.Warning) && !await _fileUtil.Exists(GetPackageJsonPath(directory), cancellationToken).NoSync())
            _logger.LogWarning("npm install requested but package.json not found in {Directory}.", directory);

        if (request.SkipIfUpToDate && request.Fingerprint is not null &&
            await IsNpmInstallUpToDate(directory, request.Fingerprint, cancellationToken).NoSync())
        {
            if (_logger.IsEnabled(LogLevel.Information))
                _logger.LogInformation("Skipping npm install in {Directory} (node_modules up-to-date).", directory);
            return new NpmInstallCacheEntry(request.RequestKey, string.Empty);
        }

        string args = string.Concat(request.CleanInstall ? "ci" : "install",
            request.OmitDevDependencies ? " --omit=dev" : "",
            request.IgnoreScripts ? " --ignore-scripts" : "",
            request.NoAudit ? " --no-audit" : "",
            request.NoFund ? " --no-fund" : "");

        TimeSpan timeout = RuntimeUtil.IsWindows() ? _npmInstallTimeoutWin : _npmInstallTimeoutUnix;

        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Running {Cmd} {Args} in {Directory}", request.Npm, args, directory);

        // working directory = target directory
        string output = await request.Npm.Run(
            args,
            directory,
            timeout,
            cancellationToken
        ).NoSync();

        string? installedFingerprint = await ComputeNpmInstallFingerprint(directory, request.CleanInstall, request.OmitDevDependencies,
            request.IgnoreScripts, request.NodeVersion, request.NpmVersion, cancellationToken).NoSync();
        await WriteNpmInstallMarkerIfPossible(directory, installedFingerprint, cancellationToken).NoSync();

        return new NpmInstallCacheEntry(request.RequestKey, output);
    }

    private async ValueTask<bool> IsNpmInstallUpToDate(string directory, string fingerprint, CancellationToken ct)
    {
        // Must have node_modules
        if (!await _directoryUtil.Exists(GetNodeModulesPath(directory), ct).NoSync())
            return false;

        // Must have marker
        string markerPath = GetMarkerPath(directory);

        if (!await _fileUtil.Exists(markerPath, ct).NoSync())
            return false;

        string stored;

        try
        {
            stored = (await _fileUtil.Read(markerPath, false, cancellationToken: ct).NoSync()).Trim();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }

        if (stored.Length == 0)
            return false;

        return string.Equals(stored, fingerprint, StringComparison.Ordinal);
    }

    private async ValueTask WriteNpmInstallMarker(string directory, string fingerprint, CancellationToken ct)
    {
        string markerPath = GetMarkerPath(directory);

        if (await _fileUtil.Exists(markerPath, ct).NoSync())
        {
            string existing = (await _fileUtil.Read(markerPath, false, cancellationToken: ct).NoSync()).Trim();
            if (string.Equals(existing, fingerprint, StringComparison.Ordinal))
                return;
        }

        await _fileUtil.WriteAtomically(markerPath, fingerprint, true, ct).NoSync();
    }

    /// <summary>
    /// Writes the npm-install lockhash marker when possible. Swallows errors so marker failures don't fail the build.
    /// </summary>
    private async ValueTask WriteNpmInstallMarkerIfPossible(string directory, string? fingerprint, CancellationToken ct)
    {
        if (fingerprint is null)
            return;

        try
        {
            await WriteNpmInstallMarker(directory, fingerprint, ct).NoSync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // marker failures shouldn't fail the build
        }
    }

    private async ValueTask<string?> ComputeNpmInstallFingerprint(string directory, bool cleanInstall, bool omitDevDependencies, bool ignoreScripts,
        string? nodeVersion, string npmVersion, CancellationToken ct)
    {
        string packageJson = GetPackageJsonPath(directory);
        if (!await _fileUtil.Exists(packageJson, ct).NoSync())
            return null;

        string packageHash = await ComputeHash(packageJson, ct).NoSync();
        string? lockFile = null;
        string shrinkwrap = GetShrinkwrapPath(directory);

        if (await _fileUtil.Exists(shrinkwrap, ct).NoSync())
            lockFile = shrinkwrap;
        else
        {
            string packageLock = GetPackageLockPath(directory);
            if (await _fileUtil.Exists(packageLock, ct).NoSync())
                lockFile = packageLock;
        }

        if (cleanInstall && lockFile is null)
            return null;

        string lockHash = lockFile is null ? string.Empty : await ComputeHash(lockFile, ct).NoSync();
        string material = $"v2|clean:{cleanInstall}|omitDev:{omitDevDependencies}|ignoreScripts:{ignoreScripts}|node:{nodeVersion}|npm:{npmVersion}|package:{packageHash}|lock:{lockHash}";

        return XxHash3Util.Hash(material);
    }

    public async ValueTask<string> InstallPnpm(bool force = false, CancellationToken cancellationToken = default)
    {
        // Ensure Node/npm exists first
        await EnsureInstalled(installIfMissing: true, cancellationToken: cancellationToken).NoSync();

        if (!force)
        {
            try
            {
                string existing = await GetPnpmPath(cancellationToken).NoSync();

                if (!existing.IsNullOrWhiteSpace())
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                        _logger.LogInformation("pnpm already available at {Path}", existing);
                    return existing;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // pnpm not found, continue to install
            }
        }

        await RunNpmCommand("install -g pnpm", cancellationToken).NoSync();

        // Resolve after install
        string pnpmPath = await GetPnpmPath(cancellationToken).NoSync();

        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("pnpm installed at {Path}", pnpmPath);

        return pnpmPath;
    }

    public async ValueTask RunNpmCommand(string args, CancellationToken ct)
    {
        string nodePath = await EnsureInstalled(cancellationToken: ct).NoSync();
        NpmCommand npm = await ResolveNpmCommand(nodePath, ct).NoSync();

        await npm.Run(
            args,
            "",
            _npmInstallTimeoutWin,
            ct).NoSync();
    }

    private async ValueTask<string> ComputeHash(string filePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using FileStream stream = _fileUtil.OpenRead(filePath, log: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);

        // Match the existing text fingerprint, including BOM detection and split surrogate pairs.
        const int chunkSize = 8192;
        var hash = new XxHash3();
        Encoder encoder = Encoding.UTF8.GetEncoder();
        char[] chars = ArrayPool<char>.Shared.Rent(chunkSize);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(chunkSize));
        try
        {
            int count;
            do
            {
                count = await reader.ReadAsync(chars.AsMemory(0, chunkSize), ct).NoSync();
                int written = encoder.GetBytes(chars.AsSpan(0, count), bytes, flush: count == 0);
                hash.Append(bytes.AsSpan(0, written));
            } while (count != 0);

            return hash.GetCurrentHashAsUInt64().ToString("x16", CultureInfo.InvariantCulture);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }
}
