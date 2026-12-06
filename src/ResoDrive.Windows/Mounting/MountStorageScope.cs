using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ResoDrive.Core.Domain;

namespace ResoDrive.Windows;

internal sealed record MountStorageScope(string Remote, string Path, string? Account, string? AccountPath)
{
    internal const int MaximumAliasDepth = 16;
    private static readonly HashSet<string> WebDavKeys = new(StringComparer.Ordinal)
        { "type", "url", "user", "pass", "vendor", "pacer_min_sleep", "description" };
    private static readonly HashSet<string> SftpKeys = new(StringComparer.Ordinal)
    {
        "type", "host", "port", "user", "pass", "key_file", "key_file_pass", "key_pem", "pubkey_file",
        "key_use_agent", "known_hosts_file", "disable_hashcheck", "shell_type", "ask_password", "idle_timeout",
        "chunk_size", "concurrency", "connections", "description"
    };
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> UnrecognizedConfig =
        new Dictionary<string, IReadOnlyDictionary<string, string>>();

    // rclone keys its physical cache by the terminal Fs name and root. A second
    // independently configured remote can also address the same server folder.
    internal string CachePath => JoinPath(Remote, Path);
    internal bool IsValid => !string.IsNullOrWhiteSpace(Remote) && Remote.Length <= 128 &&
        Remote.IndexOfAny(['[', ']', ':', ',', '/', '\\']) < 0 && !Remote.Any(char.IsControl) &&
        RemotePathUtility.IsWellFormed(Path) && (Account is null) == (AccountPath is null);

    internal static MountStorageScope? Resolve(string remote, string path,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> remotes)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var depth = 0; depth <= MaximumAliasDepth; depth++)
        {
            if (!visited.Add(remote)) throw new IOException("This rclone alias points back to itself.");
            if (!remotes.TryGetValue(remote, out var values)) return null;
            if (values.GetValueOrDefault("type") != "alias")
                return Create(remote, path, values);
            if (!TryAliasTarget(values, out remote, out var targetPath)) return null;
            path = JoinPath(targetPath, path);
            if (path.Length > RemotePathUtility.MaximumLength) return null;
        }
        return null;
    }

    internal static bool TryAliasTarget(IReadOnlyDictionary<string, string> values, out string name, out string path)
    {
        name = path = string.Empty;
        if (values.GetValueOrDefault("type") != "alias" || values.GetValueOrDefault("remote") is not { } target ||
            values.Keys.Any(key => key is not ("type" or "remote" or "description"))) return false;
        var separator = target.IndexOf(':');
        // An inline backend, a Windows drive and a local path are not named remotes.
        if (separator <= 0 || (separator == 1 && char.IsAsciiLetter(target[0])) || separator > 128) return false;
        name = target[..separator];
        path = target[(separator + 1)..];
        return name == name.Trim() && name.IndexOfAny(['[', ']', ',', '/', '\\']) < 0 && !name.Any(char.IsControl) &&
            RemotePathUtility.IsWellFormed(path);
    }

    internal bool Overlaps(MountStorageScope? other) => other is not null &&
        (CacheOverlaps(other) ||
            Account is not null && Account == other.Account && AccountPath is not null && other.AccountPath is not null &&
            PathsOverlap(AccountPath, other.AccountPath));

    internal bool CacheOverlaps(MountStorageScope? other) => other is not null && PathsOverlap(CachePath, other.CachePath);

    internal static bool PathsOverlap(string first, string second)
    {
        var left = first.Trim('/');
        var right = second.Trim('/');
        return left.Length == 0 || right.Length == 0 || left.Equals(right, StringComparison.OrdinalIgnoreCase) ||
            left.StartsWith(right + "/", StringComparison.OrdinalIgnoreCase) ||
            right.StartsWith(left + "/", StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ParsePlainConfig(string text)
    {
        var remotes = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        Dictionary<string, string>? values = null;
        foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                values = new(StringComparer.Ordinal);
                // Leave interpretation of ambiguous input to rclone itself.
                if (!remotes.TryAdd(line[1..^1].Trim(), values)) return UnrecognizedConfig;
                continue;
            }
            var separator = line.IndexOf('=');
            if (values is not null && separator > 0 && !values.TryAdd(line[..separator].Trim(), line[(separator + 1)..].Trim()))
                return UnrecognizedConfig;
        }
        return remotes;
    }

    private static MountStorageScope Create(string remote, string path, IReadOnlyDictionary<string, string> values)
    {
        var scope = new MountStorageScope(remote, path, null, null);
        return values.GetValueOrDefault("type") switch
        {
            "webdav" => WebDav(scope, values),
            "sftp" => Sftp(scope, values),
            _ => scope
        };
    }

    private static MountStorageScope WebDav(MountStorageScope scope, IReadOnlyDictionary<string, string> values)
    {
        if (!values.Keys.All(WebDavKeys.Contains) || values.GetValueOrDefault("vendor") is not (null or "" or "other" or "nextcloud" or "owncloud" or "rclone") ||
            !Uri.TryCreate(values.GetValueOrDefault("url"), UriKind.Absolute, out var url) ||
            url.Scheme is not ("http" or "https") || !url.IsWellFormedOriginalString() || url.HostNameType == UriHostNameType.Unknown ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0) return scope;
        var user = values.GetValueOrDefault("user", string.Empty);
        if (user.Length == 0 && !string.IsNullOrEmpty(values.GetValueOrDefault("pass"))) return scope;
        var prefix = url.AbsolutePath;
        if (prefix.Contains("%2f", StringComparison.OrdinalIgnoreCase) || prefix.Contains("%5c", StringComparison.OrdinalIgnoreCase))
            return scope;
        prefix = Uri.UnescapeDataString(prefix);
        if (!RemotePathUtility.IsWellFormed(prefix)) return scope;
        var path = FingerprintPath(JoinPath(prefix, scope.Path));
        return path is null ? scope : scope with { Account = AccountKey(url.Scheme, url.IdnHost.ToLowerInvariant(), url.Port, user),
            AccountPath = path };
    }

    private static MountStorageScope Sftp(MountStorageScope scope, IReadOnlyDictionary<string, string> values)
    {
        if (!values.Keys.All(SftpKeys.Contains) || values.GetValueOrDefault("host") is not { Length: > 0 } host ||
            Uri.CheckHostName(host) == UriHostNameType.Unknown || values.GetValueOrDefault("user") is not { Length: > 0 } user)
            return scope;
        var port = 22;
        var configuredPort = values.GetValueOrDefault("port");
        if (!string.IsNullOrEmpty(configuredPort) &&
            (!int.TryParse(configuredPort, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)) return scope;
        // Relative roots are under the account's home directory. The server can
        // choose that location, so only an absolute server root can cover both.
        var accountPath = scope.Path == "/" ? string.Empty : JoinPath(scope.Path.StartsWith('/') ? "absolute" : "home", scope.Path);
        var path = FingerprintPath(accountPath);
        return path is null ? scope : scope with { Account = AccountKey("sftp", host.Trim('[', ']').ToLowerInvariant(), port, user),
            AccountPath = path };
    }

    private static string AccountKey(string scheme, string host, int port, string user) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes((string[])
            [scheme, host, port.ToString(CultureInfo.InvariantCulture), user])));

    // Preserve subtree comparison without persisting parts of a protected URL.
    private static string? FingerprintPath(string path)
    {
        if (path.Length > RemotePathUtility.MaximumLength) return null;
        var segments = path.Split('/', 129, StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 128 ? null : string.Join('/', segments.Select(segment =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(segment.ToUpperInvariant())))));
    }

    private static string JoinPath(string root, string path)
    {
        if (root.Length == 0) return path == "/" ? path : path.TrimEnd('/');
        var suffix = path.Trim('/');
        return suffix.Length == 0 ? root : root.TrimEnd('/') + "/" + suffix;
    }
}
