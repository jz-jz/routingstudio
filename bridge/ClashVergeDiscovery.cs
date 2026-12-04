using System.Text;
using RoutingStudio;
using System.Text.Json.Nodes;

internal sealed record DetectedClashProfile(string Uid, Profile Profile, bool Generated, string SubscriptionName,
    IReadOnlyDictionary<string, string> PolicySelections);

internal static class ClashVergeDiscovery
{
    private const string DirectoryName = "io.github.clash-verge-rev.clash-verge-rev";

    internal static DetectedClashProfile Find(string workspaceId)
    {
        string roaming = Environment.GetEnvironmentVariable("APPDATA");
        if (string.IsNullOrEmpty(roaming) || !Path.IsPathFullyQualified(roaming))
            return null;

        try
        {
            string home = Path.Combine(roaming, DirectoryName);
            if (!OrdinaryDirectory(home))
                return null;
            string indexPath = Path.Combine(home, "profiles.yaml");
            if (!OrdinaryFile(indexPath) || new FileInfo(indexPath).Length > 1024 * 1024)
                return null;
            JsonObject root;
            using (var reader = new StreamReader(indexPath, new UTF8Encoding(false, true)))
                root = ClashYaml.Read(reader);
            if (Scalar(root, "current") is not { Length: > 0 } uid || root["items"] is not JsonArray profiles)
                return null;
            var selected = profiles.OfType<JsonObject>().FirstOrDefault(item =>
                Scalar(item, "uid") == uid && Scalar(item, "type") is "local" or "remote");
            if (selected == null)
                return null;

            string subscriptionName = Scalar(selected, "type") == "remote"
                ? Profile.DisplayName(Scalar(selected, "name"), "Clash Verge Rev 远程订阅")
                : null;

            if (ReadCandidate(Path.Combine(home, "clash-verge.yaml"), workspaceId) is { } merged)
                return new(uid, merged, true, subscriptionName, ReadSelections(selected, merged));

            string directory = Path.Combine(home, "profiles");
            string file = Scalar(selected, "file");
            if (string.IsNullOrEmpty(file) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Path.GetExtension(file).ToLowerInvariant() is not (".yaml" or ".yml") ||
                !OrdinaryDirectory(directory))
                return null;
            return ReadCandidate(Path.Combine(directory, file), workspaceId) is { } original
                ? new(uid, original, false, subscriptionName, ReadSelections(selected, original))
                : null;
        }
        catch (Exception error) when (Unreadable(error))
        {
            return null;
        }
    }

    private static Dictionary<string, string> ReadSelections(JsonObject item, Profile profile)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (item["selected"] is not JsonArray selected) return result;
        foreach (JsonNode entry in selected)
        {
            if (entry is not JsonObject pair || Scalar(pair, "name") is not { } group || !profile.HasPolicyGroup(group))
                continue;
            string option = NativeRoutingPlan.ValidatePolicyName(Scalar(pair, "now"));
            if (!result.TryAdd(group, option))
                throw new InvalidDataException("Clash 当前配置含有重复的策略组选择。");
        }
        return result;
    }

    private static Profile ReadCandidate(string path, string workspaceId)
    {
        if (!OrdinaryFile(path))
            return null;
        try
        {
            var profile = new Profile(path, workspaceId);
            return profile.RuleCount > 0 || profile.Policies.Length > 2 ? profile : null;
        }
        catch (Exception error) when (Unreadable(error))
        {
            return null;
        }
    }

    private static bool OrdinaryDirectory(string path) => Directory.Exists(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static bool OrdinaryFile(string path) => File.Exists(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static bool Unreadable(Exception error) =>
        error is IOException or UnauthorizedAccessException or DecoderFallbackException
            or InvalidDataException;

    private static string Scalar(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue(out string text) ? text : null;
}
