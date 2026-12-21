using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.File.Abstract;

namespace Soenneker.Node.Util;

/// <summary>Locates npm CLI scripts in bundled and separate npm installations.</summary>
public sealed class NpmCliResolver(IFileUtil fileUtil)
{
    private static readonly string _cli = Path.Combine("bin", "npm-cli.js");
    private static readonly string _bundled = Path.Combine("node_modules", "npm", _cli);
    private static readonly string _libModules = Path.Combine("..", "lib", "node_modules");
    private static readonly string _lib64Modules = Path.Combine("..", "lib64", "node_modules");
    private static readonly string _lib = Path.Combine(_libModules, "npm", _cli);
    private static readonly string _lib64 = Path.Combine(_lib64Modules, "npm", _cli);
    private static readonly string _shared = Path.Combine("..", "share", "nodejs", "npm", _cli);

    /// <summary>Finds npm-cli.js near the Node executable or its symlink target, returning null when absent.</summary>
    public async ValueTask<string?> FindBundled(string nodePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? result = await FindNear(nodePath, cancellationToken).NoSync();
        if (result is not null)
            return result;

        string? target = ResolveLink(nodePath);
        return target is null ? null : await FindNear(target, cancellationToken).NoSync();
    }

    /// <summary>Finds npm-cli.js from an absolute npm executable path, returning null when absent.</summary>
    public async ValueTask<string?> FindSeparate(string npmPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A bare command means GetNpmPath did not find an installation.
        if (!Path.IsPathFullyQualified(npmPath) || !await fileUtil.Exists(npmPath, cancellationToken).NoSync())
            return null;

        string? target = ResolveLink(npmPath);
        if (target is not null && Path.GetFileName(target.AsSpan()).SequenceEqual("npm-cli.js") && await fileUtil.Exists(target, cancellationToken).NoSync())
            return target;
        if (Path.GetFileName(npmPath.AsSpan()).SequenceEqual("npm-cli.js"))
            return npmPath;

        return await FindNear(npmPath, cancellationToken).NoSync() ??
               (target is null ? null : await FindNear(target, cancellationToken).NoSync());
    }

    private async ValueTask<string?> FindNear(string executable, CancellationToken cancellationToken)
    {
        string? directory = Path.GetDirectoryName(executable);
        if (string.IsNullOrEmpty(directory))
            return null;

        string candidate = Path.Combine(directory, _bundled);
        if (await fileUtil.Exists(candidate, cancellationToken).NoSync())
            return Path.GetFullPath(candidate);

        candidate = Path.Combine(directory, _lib);
        if (await fileUtil.Exists(candidate, cancellationToken).NoSync())
            return Path.GetFullPath(candidate);

        candidate = Path.Combine(directory, _lib64);
        if (await fileUtil.Exists(candidate, cancellationToken).NoSync())
            return Path.GetFullPath(candidate);

        // Only versioned executables add distinct npm package names.
        ReadOnlySpan<char> name = Path.GetFileNameWithoutExtension(executable.AsSpan());
        int suffixStart = name.Length;
        while (suffixStart > 0 && char.IsAsciiDigit(name[suffixStart - 1]))
            suffixStart--;

        if (suffixStart < name.Length)
        {
            string package = string.Concat("npm", name[suffixStart..]);
            candidate = Path.Combine(directory, _libModules, package, _cli);
            if (await fileUtil.Exists(candidate, cancellationToken).NoSync())
                return Path.GetFullPath(candidate);

            candidate = Path.Combine(directory, _lib64Modules, package, _cli);
            if (await fileUtil.Exists(candidate, cancellationToken).NoSync())
                return Path.GetFullPath(candidate);
        }

        candidate = Path.Combine(directory, _shared);
        return await fileUtil.Exists(candidate, cancellationToken).NoSync() ? Path.GetFullPath(candidate) : null;
    }

    private static string? ResolveLink(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
