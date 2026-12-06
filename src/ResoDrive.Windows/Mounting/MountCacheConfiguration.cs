using System.Security.Cryptography;
using System.Text.Json;

namespace ResoDrive.Windows;

internal readonly record struct MountCacheConfiguration(string Exact, string? CredentialScope = null)
{
    internal string? ProtectedFileHash { get; init; }
    internal MountStorageScope? StorageScope { get; init; }

    internal static string FingerprintAlias(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> selection) =>
        "alias:" + Hash(selection.Select(entry => KeyValuePair.Create(entry.Key, Hash(entry.Value))));

    internal static MountCacheConfiguration FromProtectedRemote(
        IReadOnlyDictionary<string, string> values, bool hasEnvironmentOverrides)
    {
        var exact = "remote:" + Hash(values);
        // Keep the exact fingerprint for backends whose principal or destination
        // cannot be proven from this entry alone, including aliases and bearer tokens.
        if (hasEnvironmentOverrides || values.Count != 5 ||
            values.GetValueOrDefault("type") != "webdav" ||
            values.GetValueOrDefault("vendor") is not ("nextcloud" or "owncloud") ||
            string.IsNullOrWhiteSpace(values.GetValueOrDefault("user")) ||
            string.IsNullOrWhiteSpace(values.GetValueOrDefault("pass")) ||
            !Uri.TryCreate(values.GetValueOrDefault("url"), UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || !url.IsWellFormedOriginalString() ||
            url.HostNameType == UriHostNameType.Unknown || url.UserInfo.Length != 0 ||
            url.Query.Length != 0 || url.Fragment.Length != 0)
            return new(exact);

        return new(exact, "dav-user-v1:" + Hash(values.Where(pair => pair.Key != "pass")));
    }

    internal static bool HasEnvironmentOverrides() =>
        Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().Any(pair =>
            pair.Key is string name && !string.IsNullOrWhiteSpace(pair.Value?.ToString()) &&
            ((name.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase) &&
              !name.Equals("RCLONE_USER_AGENT", StringComparison.OrdinalIgnoreCase)) ||
             name.Equals("_RCLONE_CONFIG_KEY_FILE", StringComparison.OrdinalIgnoreCase) ||
             name.EndsWith("_PROXY", StringComparison.OrdinalIgnoreCase)));

    private static string Hash(IEnumerable<KeyValuePair<string, string>> values)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(values.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray());
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
